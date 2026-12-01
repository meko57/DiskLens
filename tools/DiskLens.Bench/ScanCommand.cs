using System.Diagnostics;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;

namespace DiskLens.Bench;

/// <summary>A finished scan plus the time each phase was first entered.</summary>
internal sealed class TimedScan
{
    private readonly Dictionary<ScanPhase, long> _phaseTicks = [];
    private readonly Lock _lock = new();

    private TimedScan(ScanSession session, IReadOnlyList<IScanEngine> engines)
    {
        Session = session;
        Engines = engines;
    }

    public ScanSession Session { get; }
    public IReadOnlyList<IScanEngine> Engines { get; }
    public NodeStore? Store => Session.Store;

    /// <summary>Runs a scan to completion (finalized store). <paramref name="configure"/> runs before the scan thread starts.</summary>
    public static TimedScan Run(ScanRequest request, VolumeInfo volume, IReadOnlyList<IScanEngine> engines, Action<ScanSession>? configure = null)
    {
        TimedScan? result = null;
        var session = ScanRunner.Start(request, volume, engines, s =>
        {
            result = new TimedScan(s, engines);
            var r = result;
            s.PhaseChanged += (_, phase) =>
            {
                long now = Stopwatch.GetTimestamp();
                lock (r._lock) r._phaseTicks.TryAdd(phase, now);
            };
            configure?.Invoke(s);
        });
        session.Completion.GetAwaiter().GetResult();
        return result!;
    }

    /// <summary>Milliseconds from entering <paramref name="from"/> to entering <paramref name="to"/> (NaN if either is missing).</summary>
    public double PhaseMs(ScanPhase from, ScanPhase to)
    {
        lock (_lock)
        {
            if (!_phaseTicks.TryGetValue(from, out long a) || !_phaseTicks.TryGetValue(to, out long b)) return double.NaN;
            return Stopwatch.GetElapsedTime(a, b).TotalMilliseconds;
        }
    }

    /// <summary>First phase among <paramref name="candidates"/> that was entered (for "end of the engine run").</summary>
    public ScanPhase FirstSeen(params ScanPhase[] candidates)
    {
        lock (_lock)
        {
            foreach (var p in candidates)
                if (_phaseTicks.ContainsKey(p)) return p;
        }
        return candidates[^1];
    }

    public DirScanEngine? DirEngine => Engines.OfType<DirScanEngine>().FirstOrDefault(e => string.Equals(e.Name, Session.EngineName, StringComparison.Ordinal));
}

/// <summary><c>scan &lt;path&gt;</c>: one JSON line per run.</summary>
internal static class ScanCommand
{
    public static int Run(string path, BenchOptions o, Action<JsonLine>? onResult = null)
    {
        var volume = VolumeInspector.Inspect(path);
        if (o.Engine == EngineChoice.Mft && !Privileges.IsElevated)
            return JsonLine.Error("not elevated", 3, "the MFT engine needs an elevated (administrator) process");
        if (o.Engine == EngineChoice.Mft && !EngineFactory.MftUsable(volume))
            return JsonLine.Error("mft unavailable", 3, $"volume {volume.RootPath} is {volume.FileSystem} ({volume.DriveType}); the MFT engine needs local NTFS");

        var proc = Process.GetCurrentProcess();
        int exit = 0;
        for (int run = 1; run <= o.Repeat; run++)
        {
            var engines = EngineFactory.Create(o.Engine, volume, o.DirSettings);
            var request = new ScanRequest
            {
                RootPath = path,
                Engine = EngineFactory.Kind(o.Engine),
                Options = o.ScanOptions(countLinksOnce: !o.NoDedup),
            };
            ProcessMemory preFinalize = default;
            using var sampler = o.Alloc ? new AllocationSampler() : null;
            using var timeline = o.Memory ? new MemoryTimeline() : null;
            sampler?.Start();
            var scan = TimedScan.Run(request, volume, engines, o.Memory
                ? s =>
                {
                    timeline!.Attach(s);
                    s.PhaseChanged += (_, phase) => { if (phase == ScanPhase.Finalizing) preFinalize = ProcessMemory.Sample(); };
                }
                : null);
            sampler?.Stop();
            timeline?.Stop();
            var session = scan.Session;
            var store = session.Store;
            proc.Refresh();

            var j = new JsonLine()
                .Str("engine", session.EngineName)
                .Str("requested", EngineFactory.Name(o.Engine))
                .Num("run", run)
                .Str("phase", session.Phase.ToString())
                .Num("ms", session.Elapsed.ElapsedMilliseconds)
                .Bool("elevated", Privileges.IsElevated)
                .Str("fileSystem", volume.FileSystem);
            if (store != null) AppendTotals(j, store, session, volume);
            j.Num("errors", session.ErrorCount)
                .Num("peakWorkingSet", proc.PeakWorkingSet64)
                .Num("privateBytes", proc.PrivateMemorySize64)
                .Num("peakPrivateBytes", proc.PeakPagedMemorySize64)
                .Num("handles", proc.HandleCount)
                .Dbl("finalizeMs", scan.PhaseMs(ScanPhase.Finalizing, scan.FirstSeen(ScanPhase.Complete, ScanPhase.Cancelled, ScanPhase.Failed)), "0.0")
                .Dbl("finalizeLockMs", session.FinalizeStats.TotalLockTime.TotalMilliseconds, "0.00")
                .Dbl("finalizeMaxLockMs", session.FinalizeStats.MaxLockTime.TotalMilliseconds, "0.00")
                .Num("finalizeSlices", session.FinalizeStats.Slices)
                .Num("finalizeReleased", session.FinalizeStats.ReleasedBytes)
                .Dbl("releaseMemoryMs", session.ReleaseMemoryMs, "0.0");

            if (string.Equals(session.EngineName, "MFT", StringComparison.Ordinal)) AppendMft(j, scan);
            else if (scan.DirEngine?.LastStats is { } st) AppendDir(j, st);
            if (session.Notice != null) j.Str("notice", session.Notice);
            if (session.Fault != null)
            {
                j.Str("fault", session.Fault.Message);
                exit = 1;
            }
            j.Print();
            onResult?.Invoke(j);
            if (o.Memory && store != null)
            {
                timeline?.Print();
                MemoryReport.Print(store, preFinalize, ProcessMemory.Sample());
                sampler?.Print();
            }
            store?.Dispose();
            GC.Collect();
        }
        return exit;
    }

    private static void AppendTotals(JsonLine j, NodeStore store, ScanSession session, VolumeInfo volume)
    {
        uint root = store.ScanRoot;
        uint d = store.DirIdOf[root];
        uint nodes = store.NodeCount;
        double secs = Math.Max(1e-6, session.Elapsed.Elapsed.TotalSeconds);
        j.Num("nodes", nodes)
            .Num("entriesPerSec", (long)(nodes / secs))
            .Num("size", store.Dirs.TotSize[d])
            .Num("alloc", store.Dirs.TotAlloc[d])
            .Num("files", store.Dirs.Files[d])
            .Num("dirs", store.Dirs.Dirs[d])
            .Num("storeCommitted", store.CommittedBytes)
            .Num("bytesPerNode", nodes == 0 ? 0 : store.CommittedBytes / nodes)
            .Num("hardLinkGroups", store.HardLinks.Count)
            .Bool("countHardLinksOnce", store.CountHardLinksOnce);
        if (root != NodeStore.RootNode)
        {
            j.Bool("volumeWide", true).Num("scanRootNode", root);
        }
        else if (string.Equals(store.RootPath.TrimEnd('\\'), volume.RootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && volume.UsedBytes > 0)
        {
            // Plan M3: root Allocated (+ metadata) vs the volume's used space.
            j.Num("volumeUsed", volume.UsedBytes)
                .Dbl("allocPctOfUsed", 100.0 * store.Dirs.TotAlloc[d] / volume.UsedBytes, "0.00");
        }
    }

    private static void AppendMft(JsonLine j, TimedScan scan)
    {
        var s = scan.Session;
        double readMs = scan.PhaseMs(ScanPhase.ReadingMft, ScanPhase.Building);
        j.Num("records", s.TotalHint)
            .Num("recordsParsed", s.ItemsProcessed)
            .Num("bytesRead", s.BytesRead)
            .Dbl("readMs", readMs, "0.0")
            .Dbl("readMBps", readMs > 0 ? s.BytesRead / 1048576.0 / (readMs / 1000.0) : double.NaN, "0.0")
            .Dbl("buildMs", scan.PhaseMs(ScanPhase.Building, ScanPhase.Finalizing), "0.0")
            .Num("usnJournalId", s.UsnJournalId)
            .Num("startUsn", s.StartUsn)
            .Bool("usnCaptured", s.UsnJournalId != 0);
    }

    private static void AppendDir(JsonLine j, DirScanStats st)
    {
        j.Num("threads", st.Threads)
            .Str("storage", st.Storage.Kind.ToString())
            .Str("mode", st.Mode.ToString())
            .Bool("onDiskOnly", st.OnDiskEntriesOnly)
            .Num("enumMs", (long)st.EnumerateMs)
            .Num("linkFixMs", (long)st.HardLinkFixMs)
            .Num("compressedQueries", st.CompressedQueries)
            .Num("mountReads", st.MountPointReads)
            .Num("handlesOpened", st.HandlesOpened)
            .Num("peakOpenHandles", st.PeakOpenHandles)
            .Num("peakHandleTickets", st.PeakHandleTickets)
            .Num("handlesLeaked", st.HandlesLeaked)
            .Num("staleLinkRequeries", st.StaleLinkRequeries)
            .Num("linkFlips", st.HardLinkFlips)
            .Dbl("linkLockMs", st.HardLinkLockMs, "0.00");
    }
}
