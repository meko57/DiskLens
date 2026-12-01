using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Metadata;
using DiskLens.Live.Notify;
using DiskLens.Live.Usn;

namespace DiskLens.Live;

public sealed partial class LiveUpdateApplier
{
    private static int s_prewarmed;

    /// <summary>
    /// Runs the whole apply path once per process on a tiny in-memory store (no disk access), so the first real
    /// batch does not JIT-compile methods, generic instantiations and types while holding the write lock
    /// (measured: single cold operations of 8–11 ms in a non-ReadyToRun build; ≤ 2 ms warm). Watchers call it on
    /// their own thread before the first batch; it costs a few milliseconds once and is safe to call repeatedly.
    /// </summary>
    public static void Prewarm()
    {
        if (Interlocked.Exchange(ref s_prewarmed, 1) != 0) return;
        const ulong RootFrn = 5 | (1UL << 48), DirFrn = 8 | (1UL << 48), FileFrn = 9 | (1UL << 48);
        using var store = new NodeStore(@"W:\", 1u << 10)
        {
            Volume = new VolumeInfo { RootPath = @"W:\", FileSystem = "NTFS", ClusterSize = 4096, DriveType = VolumeDriveType.Fixed },
            EngineName = "Warmup",
        };
        store.CreateRoot(frn: RootFrn);
        store.Frn = new FrnMap(1u << 10);
        store.Phase = StorePhase.Complete;
        var meta = new WarmupMetadata();
        var applier = new LiveUpdateApplier(store, meta, new SubtreeRescanner(_ => new WarmupEngine()), new LiveOptions());
        applier.RegisterDirectoryFrns();

        // Directory notifications: add (with rescan + merge), rename, modify, remove.
        var paths = new PathChangeBatch();
        paths.Add(FileAction.Added, "d");
        paths.Add(FileAction.Added, @"d\f.txt");
        paths.Add(FileAction.RenamedOldName, @"d\f.txt");
        paths.Add(FileAction.RenamedNewName, @"d\g.txt");
        paths.Add(FileAction.Modified, @"d\g.txt");
        paths.Add(FileAction.Removed, @"d\gone.txt");
        paths.Complete();
        applier.Apply(paths, replay: true);
        // A coalesced (born and removed) entry the store already has (validated against the disk), and a file whose
        // FileId another node claims (the owner-location probe; the owner still exists, so a second link is added).
        paths.Clear();
        paths.Add(FileAction.Added, @"d\h.txt");
        paths.Add(FileAction.Removed, @"d\h.txt");
        paths.Add(FileAction.Added, @"d\sub\j.txt");
        paths.Complete();
        applier.Apply(paths);

        // USN: create, data change without close (open-hot), rename, link change, delete.
        var hot = new HashSet<ulong>();
        var usn = new UsnChangeBatch();
        long u = 1;
        void Rec(ulong frn, ulong parent, uint reason, string name, uint attr = FileAttr.Archive) =>
            usn.Add(new UsnRecord { MajorVersion = 2, Frn = frn, ParentFrn = parent, Usn = u++, Reason = reason, FileAttributes = attr }, name);
        Rec(DirFrn, RootFrn, UsnReason.FileCreate | UsnReason.Close, "u", FileAttr.Directory);
        Rec(FileFrn, DirFrn, UsnReason.FileCreate | UsnReason.DataExtend, "a.bin");
        Rec(FileFrn, DirFrn, UsnReason.RenameOldName, "a.bin");
        Rec(FileFrn, DirFrn, UsnReason.RenameNewName | UsnReason.HardLinkChange, "b.bin");
        applier.Apply(usn, hot);
        applier.PollOpenHot(hot);
        usn.Clear();
        Rec(FileFrn, DirFrn, UsnReason.FileDelete | UsnReason.Close, "b.bin");
        Rec(DirFrn, RootFrn, UsnReason.FileDelete | UsnReason.Close, "u", FileAttr.Directory);
        applier.Apply(usn, hot);

        // Remove + compaction paths.
        applier._scope.Enter();
        try
        {
            uint d = applier._ed.ResolveRelative("d");
            if (d != NodeStore.None) applier._ed.Remove(d);
            StoreMutator.CompactIfNeeded(store, 0.0);
        }
        finally
        {
            applier._scope.Exit();
        }
    }

    /// <summary>Fixed answers for the warm-up store.</summary>
    private sealed class WarmupMetadata : IFileMetadataSource
    {
        /// <summary>FileId of the path-based warm-up file (not used by the USN part).</summary>
        private const ulong PathFrn = 10 | (1UL << 48);

        public MetadataStatus TryQuery(ulong fileId, uint attributesHint, out FileMetadata meta)
        {
            bool dir = (fileId & FrnMap.RecordMask) == 8;
            meta = dir ? Dir() : File(fileId);
            return meta.Status;
        }

        public MetadataStatus TryQuery(string fullPath, out FileMetadata meta)
        {
            if (fullPath.TrimEnd('\\').Length == 2 || fullPath.EndsWith(@"\d", StringComparison.OrdinalIgnoreCase)) meta = Dir(); // root, d
            else if (fullPath.EndsWith(@"\g.txt", StringComparison.OrdinalIgnoreCase) ||
                     fullPath.EndsWith(@"\j.txt", StringComparison.OrdinalIgnoreCase)) meta = File(PathFrn);
            else meta = new FileMetadata { Status = MetadataStatus.NotFound };
            return meta.Status;
        }

        private static FileMetadata Dir() => new()
        {
            Status = MetadataStatus.Ok, IsDirectory = true, Attributes = FileAttr.Directory, Flags = NodeFlags.IsDir, LinkCount = 1, MTime = 1,
        };

        private static FileMetadata File(ulong id) => new()
        {
            Status = MetadataStatus.Ok, Attributes = FileAttr.Archive, Size = 10, Alloc = 4096, MTime = 2, LinkCount = 1, FileId = id,
        };
    }

    /// <summary>Builds a tiny temporary store for the rescan/merge path.</summary>
    private sealed class WarmupEngine : IScanEngine
    {
        public string Name => "Warmup";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public Task RunAsync(ScanSession session, CancellationToken ct)
        {
            var s = new NodeStore(session.Request.RootPath, 1u << 10) { EngineName = Name };
            s.CreateRoot();
            s.Lock.EnterWriteLock();
            try
            {
                StoreMutator.AddFile(s, NodeStore.RootDir, "g.txt", FileAttr.Archive, 10, 4096, 2);
                StoreMutator.AddFile(s, NodeStore.RootDir, "h.txt", FileAttr.Archive, 20, 4096, 3);
                uint sub = StoreMutator.AddDirectory(s, NodeStore.RootDir, "sub", FileAttr.Directory, 0);
                StoreMutator.AddFile(s, s.DirIdOf[sub], "i.txt", FileAttr.Archive, 30, 4096, 4);
            }
            finally
            {
                s.Lock.ExitWriteLock();
            }
            session.PublishStore(s);
            return Task.CompletedTask;
        }
    }
}
