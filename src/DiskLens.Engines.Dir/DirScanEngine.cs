using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.Engines.Dir;

/// <summary>
/// Parallel directory engine (default; works without admin on NTFS, ReFS, exFAT, FAT and SMB).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Root opened with <c>CreateFileW(\\?\path, FILE_LIST_DIRECTORY|SYNCHRONIZE, BACKUP_SEMANTICS)</c>; every
/// child directory is opened with <c>NtOpenFile</c> relative to its parent's handle (no path building, no MAX_PATH).</item>
/// <item>Enumeration with <c>NtQueryDirectoryFileEx</c> class 60 (FileIdExtdDirectoryInformation), 64 KB per-thread
/// buffers and <c>SL_RETURN_ON_DISK_ENTRIES_ONLY</c>; per-volume fallback chain 60 → 37 → 2 → FindFirstFileExW.</item>
/// <item>Junctions, symlinks and mount points are never followed; RECALL_ON_OPEN folders are skipped (option);
/// cloud placeholders and offline files are never opened.</item>
/// <item>NTFS hard links are claimed by FRN during the scan and resolved with the deterministic primary rule
/// before <see cref="RunAsync"/> returns; ADS are not enumerated (documented gap; the MFT engine counts them).</item>
/// </list>
/// </remarks>
public sealed class DirScanEngine : IScanEngine
{
    private DirScanStats? _lastStats;

    public DirScanEngine() : this(new DirEngineSettings()) { }

    public DirScanEngine(DirEngineSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = settings;
    }

    public string Name => "Dir";

    public DirEngineSettings Settings { get; }

    /// <summary>Diagnostics of the most recently finished run of this instance (null before the first).</summary>
    public DirScanStats? LastStats => Volatile.Read(ref _lastStats);

    /// <summary>Forgets the per-volume enumeration modes learned so far.</summary>
    public static void ClearVolumeModeCache() => VolumeModeCache.Clear();

    public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(request);
        reason = null;
        if (Directory.Exists(request.RootPath)) return true;
        reason = "Directory not found.";
        return false;
    }

    public Task RunAsync(ScanSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ct.ThrowIfCancellationRequested();
        var request = session.Request;
        var volume = session.Volume;
        var options = request.Options;

        NtDll.TryExposePlaceholders();
        if (Privileges.IsElevated) Privileges.TryEnable(Privileges.Backup);

        nint root = DirInterop.CreateFile(PathNormalizer.ToExtended(request.RootPath),
            NtAccess.ListDirectory | NtAccess.Synchronize, NtAccess.ShareAll, NtAccess.OpenExisting, NtAccess.FlagBackupSemantics);
        if (root == -1 || root == 0) throw OpenError(Marshal.GetLastPInvokeError(), request.RootPath);

        bool rootOwned = true;
        try
        {
            if (!FileQueries.TryGetBasic(root, out long mtime, out uint attr)) attr = FileAttr.Directory;
            FileQueries.TryGetFileId(root, out ulong idLow, out ulong idHigh);
            bool ntfsIds = volume.IsNtfs && volume.SupportsHardLinks && idHigh == 0 && idLow != 0;

            var store = new NodeStore(request.RootPath, request.EffectiveNodeCapacity) { Volume = volume, EngineName = Name };
            try
            {
                if (ntfsIds) store.Frn = new FrnMap();
                store.CountHardLinksOnce = ntfsIds && options.CountHardLinksOnce;
                var rootFlags = (attr & FileAttr.ReparsePoint) != 0 ? NodeFlags.Reparse : NodeFlags.None;
                store.CreateRoot(attr | FileAttr.Directory, mtime, rootFlags, idLow);
                // Every other directory is claimed when its parent is published; the root needs it too, or FileId
                // lookups (live updates resolving a parent FRN) fail for entries directly under the root.
                store.Frn?.TryClaim(idLow, NodeStore.RootNode, out _);
            }
            catch
            {
                store.Dispose();
                throw;
            }
            session.PublishStore(store);
            session.SetPhase(ScanPhase.Enumerating);

            StorageInfo storage = StorageProbe.Probe(volume);
            int threads = options.ThreadCount > 0
                ? options.ThreadCount
                : StorageProbe.RecommendThreads(storage.Kind, Environment.ProcessorCount);

            DirEnumMode startMode = DirEnumMode.IdExtd;
            bool onDisk = Settings.ReturnOnDiskEntriesOnly;
            if (Settings.StartMode is { } forced) startMode = forced;
            else if (Settings.UseVolumeModeCache && VolumeModeCache.TryGet(volume, out var cached, out bool noFlag))
            {
                startMode = cached;
                if (noFlag) onDisk = false;
            }

            var sw = Stopwatch.StartNew();
            using var scan = new DirScan(session, store, Settings, threads, root, startMode, onDisk, ct);
            rootOwned = false;
            scan.Run();
            double enumerateMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            bool countOnce = ntfsIds && options.CountHardLinksOnce && scan.FinalMode <= DirEnumMode.IdBoth;
            // No path-based re-query opens after a cancel: they run on this thread, which CancelSynchronousIo does not cover.
            var links = HardLinkResolver.Apply(store, countOnce, volume, Settings.CompressedSize,
                Settings.RequeryStaleHardLinks && !ct.IsCancellationRequested);
            store.CountHardLinksOnce = countOnce;
            double linkMs = sw.Elapsed.TotalMilliseconds;

            if (Settings.UseVolumeModeCache && Settings.StartMode == null && (scan.FinalMode != startMode || onDisk != scan.OnDiskFlag))
                VolumeModeCache.Set(volume, scan.FinalMode, Settings.ReturnOnDiskEntriesOnly && !scan.OnDiskFlag);

            Volatile.Write(ref _lastStats, new DirScanStats
            {
                Threads = scan.ThreadCount,
                Storage = storage,
                Mode = scan.FinalMode,
                OnDiskEntriesOnly = scan.OnDiskFlag,
                HardLinkIds = ntfsIds,
                Directories = scan.Directories,
                Entries = scan.Entries,
                OpenFailures = scan.OpenFailures,
                CompressedQueries = scan.CompressedQueries,
                MountPointReads = scan.MountPointReads,
                HandlesOpened = scan.HandlesOpened,
                PeakOpenHandles = scan.PeakOpenHandles,
                PeakHandleTickets = scan.PeakHandleTickets,
                HandlesLeaked = scan.HandlesLeaked,
                HardLinkGroups = links.Groups,
                StaleLinkRequeries = links.Requeried,
                HardLinkFlips = links.Flips,
                HardLinkLockMs = links.LockMs,
                EnumerateMs = enumerateMs,
                HardLinkFixMs = linkMs,
                Cancelled = ct.IsCancellationRequested,
                OutOfMemory = scan.OutOfMemory,
            });

            if (scan.Fault is { } fault) throw new InvalidOperationException("Directory engine worker failed: " + fault.Message, fault);
            if (scan.OutOfMemory) session.Notice = "Out of memory: the scan stopped early (partial results).";
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        finally
        {
            if (rootOwned) Kernel32.CloseHandle(root);
        }
    }

    private static Exception OpenError(int error, string path) => error switch
    {
        Win32Error.AccessDenied => new UnauthorizedAccessException($"Access denied: {path}"),
        Win32Error.FileNotFound or Win32Error.PathNotFound => new DirectoryNotFoundException($"Directory not found: {path}"),
        _ => new IOException($"Cannot open {path}: {new Win32Exception(error).Message}", new Win32Exception(error)),
    };
}
