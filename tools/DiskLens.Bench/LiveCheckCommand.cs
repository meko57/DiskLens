using System.Diagnostics;
using System.Globalization;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Live;

namespace DiskLens.Bench;

/// <summary>
/// <c>live-check &lt;dir&gt; [--files 10000] [--big-mb 1024] [--watcher auto|dir|usn]</c> (plan M8, UX critique #11):
/// builds a fresh fixture under &lt;dir&gt;, scans it with the directory engine, attaches DiskLens.Live (rescans with
/// the directory engine), runs a churn workload, waits for quiescence (no batch for 2 s), then compares the live
/// store per path with a fresh scan and checks <see cref="Aggregator.RecomputeAll"/> consistency. Exit 0 when the
/// diff count is 0. The fixture is deleted afterwards (unless --keep).
/// </summary>
internal static class LiveCheckCommand
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    internal readonly record struct Entry(bool IsDir, long Size, long Alloc, long Files, long Dirs, string Spelling);

    public static int Run(string parentDir, BenchOptions o, Action<JsonLine>? onSummary = null)
    {
        int files = o.Files ?? 10_000;
        int bigMb = o.BigMb ?? 1024;
        if (o.Watcher == WatcherChoice.Usn && !Privileges.IsElevated)
            return JsonLine.Error("not elevated", 3, "--watcher usn reads the USN change journal and needs an elevated process; use --watcher dir");

        Directory.CreateDirectory(parentDir);
        string name = string.Create(Inv, $"livecheck-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        string created = Path.Combine(parentDir, name);
        Directory.CreateDirectory(created);
        // %TEMP% is often an 8.3 path: normalize like the App does, so store paths and notifications agree.
        string root = PathNormalizer.ResolveFinalPath(created);
        bool deleted = false;
        try
        {
            var volume = VolumeInspector.Inspect(root);
            if (o.Watcher == WatcherChoice.Usn &&
                (!volume.IsNtfs || volume.DevicePath == null || !UsnJournalWatcher.TryQueryJournal(volume.DevicePath, out _, out _)))
                return JsonLine.Error("usn unavailable", 3, $"no active NTFS change journal on {volume.RootPath}");
            int exit = RunCore(root, volume, files, bigMb, o, onSummary);
            if (!o.Keep)
            {
                deleted = LiveFixture.TryDelete(created);
                if (!deleted) new JsonLine().Str("kind", "cleanup").Str("fixture", created).Bool("deleted", false).Print();
            }
            return exit;
        }
        finally
        {
            if (!o.Keep && !deleted) LiveFixture.TryDelete(created);
        }
    }

    private static int RunCore(string root, VolumeInfo volume, int files, int bigMb, BenchOptions o, Action<JsonLine>? onSummary)
    {
        var total = Stopwatch.StartNew();
        LiveUpdateApplier.Prewarm(); // first-use JIT outside the measured lock holds, as the App does at startup
        var fixture = new LiveFixture(root);
        var sw = Stopwatch.StartNew();
        fixture.Seed(files);
        double seedMs = sw.Elapsed.TotalMilliseconds;

        var liveOptions = new LiveOptions();
        Func<ScanRequest, IScanEngine> rescanEngine = _ => new DirScanEngine();
        ILiveWatcher watcher = o.Watcher switch
        {
            WatcherChoice.Dir => new DirectoryChangeWatcher(liveOptions, new SubtreeRescanner(rescanEngine)),
            WatcherChoice.Usn => new UsnJournalWatcher(liveOptions, new SubtreeRescanner(rescanEngine)),
            _ => new LiveUpdateService(liveOptions, rescanEngine),
        };
        NodeStore? store = null;
        try
        {
            var request = new ScanRequest { RootPath = root, Engine = ScanEngineKind.Dir };
            var scan = TimedScan.Run(request, volume, [new DirScanEngine()], s => watcher.StartEarly(s));
            store = scan.Store;
            if (store == null || scan.Session.Fault != null)
                return JsonLine.Error("scan failed: " + (scan.Session.Fault?.Message ?? "no store"), 1);
            if (watcher.State == LiveState.Off)
                return JsonLine.Error("watcher did not start: " + (watcher.Counters.LastError ?? "unknown"), 1);
            long scanMs = scan.Session.Elapsed.ElapsedMilliseconds;

            fixture.PreAttach();
            watcher.Attach(store);
            string kind = KindOf(watcher);

            sw.Restart();
            fixture.Churn(files, bigMb);
            double churnMs = sw.Elapsed.TotalMilliseconds;
            long churnEnd = Stopwatch.GetTimestamp();

            var timeout = TimeSpan.FromSeconds(o.TimeoutSec);
            var deadline = Stopwatch.StartNew();
            bool quiet = WaitQuiet(watcher, churnEnd, timeout);
            double quietMs = Stopwatch.GetElapsedTime(churnEnd).TotalMilliseconds;

            // Compare. A late notification (size/last-write after close) can still arrive: when the compare fails,
            // wait for quiet again and retry while the live store keeps changing (at least one retry), up to the timeout.
            List<JsonLine> diffs;
            int attempts = 0;
            long allocRounding, caseChecked, pathCount, freshNodes;
            while (true)
            {
                attempts++;
                long batchBefore = watcher.Counters.LastBatchTimestamp;
                var fresh = TimedScan.Run(new ScanRequest { RootPath = root, Engine = ScanEngineKind.Dir }, volume, [new DirScanEngine()]);
                using var freshStore = fresh.Store ?? throw new InvalidOperationException("fresh scan failed: " + fresh.Session.Fault?.Message);
                freshNodes = freshStore.NodeCount;
                var freshDuplicates = new List<string>();
                var liveDuplicates = new List<string>();
                var expected = Snapshot(freshStore, freshDuplicates);
                var actual = Snapshot(store, liveDuplicates);
                pathCount = expected.Count;
                diffs = Diff(expected, actual, Math.Max(1, volume.ClusterSize), out allocRounding, out caseChecked);
                // Two live nodes for one path (e.g. a stale node left by a case-only rename or a move, next to an
                // uncounted secondary link) leave the totals intact, so the path map alone would hide them.
                foreach (string p in liveDuplicates) diffs.Add(Line("duplicate", p, "two live nodes", "-"));
                foreach (string p in freshDuplicates) diffs.Add(Line("duplicate", p, "-", "two nodes"));
                if (diffs.Count == 0 || deadline.Elapsed >= timeout) break;
                Thread.Sleep(500);
                quiet = WaitQuiet(watcher, Stopwatch.GetTimestamp(), timeout - deadline.Elapsed) && quiet;
                bool changed = watcher.Counters.LastBatchTimestamp != batchBefore;
                if (!changed && attempts >= 2) break; // the live store is settled: the differences are real
            }
            long lastBatch = watcher.Counters.LastBatchTimestamp;
            double convergenceMs = lastBatch > churnEnd ? Stopwatch.GetElapsedTime(churnEnd, lastBatch).TotalMilliseconds : 0;

            var c = watcher.Counters;
            var state = watcher.State;
            bool extended = (watcher as DirectoryChangeWatcher ?? (watcher as LiveUpdateService)?.Current as DirectoryChangeWatcher)?.UsingExtendedNotifications ?? false;
            string? fallback = watcher is LiveUpdateService svc && svc.FallbackReason != LiveFallbackReason.None ? svc.FallbackReason.ToString() : null;
            watcher.Dispose(); // no writer from here on
            int consistency = ConsistencyDiffs(store);

            foreach (var d in diffs.Take(Math.Max(0, o.Limit))) d.Print();
            var j = new JsonLine()
                .Str("kind", "liveCheck")
                .Str("root", root)
                .Str("watcher", kind)
                .Bool("extendedNotifications", extended)
                .Str("state", state.ToString())
                .Str("storePhase", store.Phase.ToString())
                .Bool("elevated", Privileges.IsElevated)
                .Num("files", files)
                .Num("bigMb", bigMb)
                .Dbl("seedMs", seedMs, "0")
                .Num("scanMs", scanMs)
                .Dbl("churnMs", churnMs, "0")
                .Num("created", fixture.Created)
                .Num("appended", fixture.Appended)
                .Num("renamed", fixture.Renamed)
                .Num("moved", fixture.Moved)
                .Num("dirsMoved", fixture.DirsMoved)
                .Num("deleted", fixture.Deleted)
                .Num("subtreesDeleted", fixture.SubtreesDeleted)
                .Num("caseRenames", fixture.CaseRenames)
                .Num("bigBytes", fixture.BigBytes)
                .Num("events", c.Events)
                .Num("batches", c.Batches)
                .Num("operations", c.Operations)
                .Num("queries", c.Queries)
                .Num("rescans", c.Rescans)
                .Num("overflows", c.Overflows)
                .Num("watcherErrors", c.Errors)
                .Num("lockSlices", c.LockSlices)
                .Num("slowLockSlices", c.SlowLockSlices)
                .Dbl("maxLockHoldMs", c.MaxLockHold.TotalMilliseconds, "0.000")
                .Num("compactions", c.Compactions)
                .Dbl("maxCompactionMs", c.MaxCompaction.TotalMilliseconds, "0.000")
                .Dbl("convergenceMs", convergenceMs, "0")
                .Dbl("quiescentAfterMs", quietMs, "0")
                .Bool("timedOut", !quiet)
                .Num("compareAttempts", attempts)
                .Num("paths", pathCount)
                .Num("liveNodes", store.NodeCount)
                .Num("freshNodes", freshNodes)
                .Num("allocRoundingDiffs", allocRounding)
                .Num("namesChecked", caseChecked)
                .Num("consistencyDiffs", consistency)
                .Num("diffCount", diffs.Count)
                .Dbl("totalMs", total.Elapsed.TotalMilliseconds, "0");
            if (fallback != null) j.Str("fallback", fallback);
            if (c.LastError != null) j.Str("lastError", c.LastError);
            if (fixture.Notes.Count > 0) j.Str("notes", string.Join(" | ", fixture.Notes));
            j.Bool("ok", diffs.Count == 0 && consistency == 0);
            j.Print();
            onSummary?.Invoke(j);
            return diffs.Count == 0 && consistency == 0 ? 0 : 1;
        }
        finally
        {
            watcher.Dispose();
            store?.Dispose();
        }
    }

    private static string KindOf(ILiveWatcher w) => w switch
    {
        UsnJournalWatcher => "usn",
        DirectoryChangeWatcher => "dir",
        LiveUpdateService s => s.Kind switch
        {
            LiveWatcherKind.Usn => "usn",
            LiveWatcherKind.Directory => "dir",
            _ => "none",
        },
        _ => "unknown",
    };

    /// <summary>Waits until no batch was applied for 2 s (counting from <paramref name="since"/>); false on timeout.</summary>
    private static bool WaitQuiet(ILiveWatcher watcher, long since, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        long quietTicks = (long)(Quiet.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            long last = Math.Max(since, watcher.Counters.LastBatchTimestamp);
            if (Stopwatch.GetTimestamp() - last >= quietTicks) return true;
            if (sw.Elapsed >= timeout) return false;
            Thread.Sleep(50);
        }
    }

    /// <summary>Per-path view (relative to the store root) of every live node; paths seen twice go to <paramref name="duplicates"/>.</summary>
    internal static Dictionary<string, Entry> Snapshot(NodeStore s, List<string> duplicates)
    {
        s.Lock.EnterReadLock();
        try
        {
            var result = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<(uint Node, string Rel)>();
            stack.Push((s.ScanRoot, ""));
            while (stack.Count > 0)
            {
                var (n, rel) = stack.Pop();
                string spelled = rel.Length == 0 ? "" : rel;
                if (s.IsDir(n))
                {
                    uint d = s.DirIdOf[n];
                    if (!result.TryAdd(rel, new Entry(true, s.Dirs.TotSize[d], s.Dirs.TotAlloc[d], s.Dirs.Files[d], s.Dirs.Dirs[d], spelled)))
                        duplicates.Add(rel);
                    foreach (uint c in s.GetChildren(d))
                        if (s.IsLive(c)) stack.Push((c, rel.Length == 0 ? s.GetNameString(c) : rel + "\\" + s.GetNameString(c)));
                }
                else if (!result.TryAdd(rel, new Entry(false, s.Size[n], s.Alloc[n], s.IsCounted(n) ? 1 : 0, 0, spelled)))
                {
                    duplicates.Add(rel);
                }
            }
            return result;
        }
        finally
        {
            s.Lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Path diff: missing/extra entries, type, size, file/dir counts and the exact spelling (case-only renames) must
    /// match; a file's Allocated may differ by less than one cluster (rounding of a size re-queried while open).
    /// </summary>
    internal static List<JsonLine> Diff(Dictionary<string, Entry> expected, Dictionary<string, Entry> actual, long cluster,
        out long allocRounding, out long namesChecked)
    {
        var diffs = new List<JsonLine>();
        allocRounding = 0;
        namesChecked = 0;
        foreach (var (path, e) in expected)
        {
            if (!actual.TryGetValue(path, out var a))
            {
                diffs.Add(Line("missing", path, "-", Describe(e)));
                continue;
            }
            namesChecked++;
            if (!string.Equals(a.Spelling, e.Spelling, StringComparison.Ordinal))
                diffs.Add(Line("spelling", path, a.Spelling, e.Spelling));
            if (a.IsDir != e.IsDir || a.Size != e.Size || a.Files != e.Files || a.Dirs != e.Dirs)
            {
                diffs.Add(Line("differs", path, Describe(a), Describe(e)));
                continue;
            }
            if (!e.IsDir && a.Alloc != e.Alloc)
            {
                if (Math.Abs(a.Alloc - e.Alloc) < cluster) allocRounding++;
                else diffs.Add(Line("alloc", path, Describe(a), Describe(e)));
            }
        }
        foreach (var (path, a) in actual)
            if (!expected.ContainsKey(path)) diffs.Add(Line("extra", path, Describe(a), "-"));
        return diffs;
    }

    private static string Describe(Entry e) => e.IsDir
        ? string.Create(Inv, $"dir size={e.Size} alloc={e.Alloc} files={e.Files} dirs={e.Dirs}")
        : string.Create(Inv, $"file size={e.Size} alloc={e.Alloc} counted={e.Files}");

    private static JsonLine Line(string what, string path, string live, string fresh) =>
        new JsonLine().Str("kind", "liveDiff").Str("what", what).Str("path", path).Str("live", live).Str("fresh", fresh);

    /// <summary>Directories whose totals change when every aggregate is recomputed from scratch (expected 0).</summary>
    private static int ConsistencyDiffs(NodeStore s)
    {
        s.Lock.EnterWriteLock();
        try
        {
            var before = DirTotals(s);
            Aggregator.RecomputeAll(s);
            var after = DirTotals(s);
            int diffs = 0;
            foreach (var (d, t) in after)
                if (!before.TryGetValue(d, out var b) || b != t) diffs++;
            return diffs + Math.Max(0, before.Count - after.Count);
        }
        finally
        {
            s.Lock.ExitWriteLock();
        }
    }

    private static Dictionary<uint, (long Size, long Alloc, uint Files, uint Dirs, uint Errors, long MTime)> DirTotals(NodeStore s)
    {
        var map = new Dictionary<uint, (long, long, uint, uint, uint, long)>();
        uint n = s.Dirs.ReadableCount;
        for (uint d = 0; d < n; d++)
        {
            if (!s.IsLive(s.Dirs.Node[d])) continue;
            map[d] = (s.Dirs.TotSize[d], s.Dirs.TotAlloc[d], s.Dirs.Files[d], s.Dirs.Dirs[d], s.Dirs.Errors[d], s.Dirs.LatestMTime[d]);
        }
        return map;
    }
}
