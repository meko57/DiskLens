using System.Diagnostics;
using System.Runtime.CompilerServices;
using DiskLens.Core.Memory;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.Bench;

/// <summary>Process memory counters sampled at one point of a scan.</summary>
internal readonly record struct ProcessMemory(long WorkingSet, long PeakWorkingSet, long PrivateBytes, long PeakPrivateBytes,
    long GcAllocated, long GcHeap, long GcCommitted, int Gen2Collections)
{
    public static ProcessMemory Sample()
    {
        using var p = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        // PeakPagedMemorySize64 is PROCESS_MEMORY_COUNTERS.PeakPagefileUsage: the peak private commit of the process.
        return new ProcessMemory(p.WorkingSet64, p.PeakWorkingSet64, p.PrivateMemorySize64, p.PeakPagedMemorySize64,
            GC.GetTotalAllocatedBytes(), gc.HeapSizeBytes, gc.TotalCommittedBytes, GC.CollectionCount(2));
    }

    public JsonLine Append(JsonLine j, string prefix) => j
        .Num(prefix + "WorkingSet", WorkingSet)
        .Num(prefix + "PeakWorkingSet", PeakWorkingSet)
        .Num(prefix + "PrivateBytes", PrivateBytes)
        .Num(prefix + "PeakPrivateBytes", PeakPrivateBytes)
        .Num(prefix + "GcAllocated", GcAllocated)
        .Num(prefix + "GcHeap", GcHeap)
        .Num(prefix + "GcCommitted", GcCommitted)
        .Num(prefix + "Gen2", Gen2Collections);
}

/// <summary>
/// <c>scan --memory</c>: per-structure breakdown of a finished store — committed bytes versus bytes actually used
/// (count × element size) for every <see cref="VirtualArray{T}"/>, name statistics, the managed side tables and the
/// managed heap. One JSON line per array (<c>kind:"memArray"</c>) followed by one <c>kind:"memSummary"</c> line.
/// </summary>
internal static class MemoryReport
{
    private sealed class Row
    {
        public required string Name;
        public required int Elem;
        public required long Count;
        public required long Committed;
        public long Used => Count * Elem;
    }

    public static void Print(NodeStore store, ProcessMemory beforeFinalize, ProcessMemory afterScan)
    {
        var rows = new List<Row>(40);
        long nodes = store.NodeCount;
        long dirs = store.Dirs.Count;

        void Arr<T>(string name, VirtualArray<T> a, long count) where T : unmanaged =>
            rows.Add(new Row { Name = name, Elem = Unsafe.SizeOf<T>(), Count = count, Committed = a.CommittedBytes });

        Arr("Node.Parent", store.Parent, nodes);
        Arr("Node.NameOff", store.NameOff, nodes);
        Arr("Node.NameLen", store.NameLen, nodes);
        Arr("Node.ExtId", store.ExtId, nodes);
        Arr("Node.Attr", store.Attr, nodes);
        Arr("Node.Flags", store.Flags, nodes);
        Arr("Node.DirIdOf", store.DirIdOf, nodes);
        Arr("Node.Size", store.Size, nodes);
        Arr("Node.Alloc", store.Alloc, nodes);
        Arr("Node.MTime", store.MTime, nodes);
        AppendLinkCount(rows, store, nodes);

        var d = store.Dirs;
        Arr("Dir.Node", d.Node, dirs);
        Arr("Dir.ParentDir", d.ParentDir, dirs);
        Arr("Dir.ChildStart", d.ChildStart, dirs);
        Arr("Dir.ChildCount", d.ChildCount, dirs);
        Arr("Dir.ChildCap", d.ChildCap, dirs);
        Arr("Dir.Frn", d.Frn, dirs);
        Arr("Dir.TotSize", d.TotSize, dirs);
        Arr("Dir.TotAlloc", d.TotAlloc, dirs);
        Arr("Dir.Files", d.Files, dirs);
        Arr("Dir.Dirs", d.Dirs, dirs);
        Arr("Dir.Errors", d.Errors, dirs);
        Arr("Dir.LatestMTime", d.LatestMTime, dirs);
        Arr("Dir.Pending", d.Pending, dirs);

        var pool = store.Children;
        Arr("ChildPool.Slots", pool.Slots, pool.Used);
        rows.Add(new Row { Name = "NameStore.Chars", Elem = 2, Count = store.Names.UsedChars, Committed = store.Names.CommittedBytes });

        long frnRecords = 0, frnMapped = 0, frnTouchedPages = 0;
        if (store.Frn is { } frn)
        {
            frnRecords = HighestRecord(frn.NodePlusOne) + 1;
            Arr("FrnMap.NodePlusOne", frn.NodePlusOne, frnRecords);
            Arr("FrnMap.Seq", frn.Seq, frnRecords);
            (frnMapped, frnTouchedPages) = TouchedPages(frn.NodePlusOne);
        }

        long committed = 0, used = 0;
        foreach (var r in rows)
        {
            committed += r.Committed;
            used += r.Used;
            new JsonLine().Str("kind", "memArray").Str("name", r.Name).Num("elem", r.Elem).Num("count", r.Count)
                .Num("used", r.Used).Num("committed", r.Committed).Num("slack", r.Committed - r.Used)
                .Dbl("usedPct", r.Committed == 0 ? double.NaN : 100.0 * r.Used / r.Committed, "0.0").Print();
        }

        // Process counters before any analysis allocates (the name analysis below builds strings).
        var now = ProcessMemory.Sample();
        var gcBefore = GC.GetGCMemoryInfo();
        long totalAfterCollect = GC.GetTotalMemory(forceFullCollection: true);
        var gcAfter = GC.GetGCMemoryInfo(GCKind.FullBlocking);

        var names = AnalyzeNames(store);
        var links = store.HardLinks.Snapshot();
        long linkMembers = 0;
        foreach (var g in links) linkMembers += g.Value.Length;

        var j = new JsonLine().Str("kind", "memSummary")
            .Num("nodes", nodes).Num("dirs", dirs)
            .Num("storeCommitted", committed).Num("storeUsed", used)
            .Dbl("committedPerNode", nodes == 0 ? 0 : (double)committed / nodes, "0.0")
            .Dbl("usedPerNode", nodes == 0 ? 0 : (double)used / nodes, "0.0")
            .Num("storeCommittedReported", store.CommittedBytes)
            .Num("nameRefChars", names.RefChars)
            .Num("namePoolChars", store.Names.UsedChars)
            .Dbl("avgNameLength", nodes == 0 ? 0 : (double)names.RefChars / nodes, "0.00")
            .Num("distinctNames", names.Distinct)
            .Num("distinctNameChars", names.DistinctChars)
            .Dbl("nameDedupPotentialPct", names.RefChars == 0 ? 0 : 100.0 * (names.RefChars - names.DistinctChars) / names.RefChars, "0.0")
            .Dbl("namePoolVsRefPct", names.RefChars == 0 ? 0 : 100.0 * store.Names.UsedChars / names.RefChars, "0.0")
            .Num("linkCountAbove1", names.MultiLink)
            .Num("linkPages256", names.LinkPages256).Num("linkPages1K", names.LinkPages1K).Num("linkPages4K", names.LinkPages4K)
            .Num("frnRecords", frnRecords).Num("frnMapped", frnMapped)
            .Num("frnPagesTouched", frnTouchedPages).Num("frnPagesCommitted", (store.Frn?.NodePlusOne.CommittedBytes ?? 0) / 4096)
            .Num("hardLinkGroups", links.Length).Num("hardLinkMembers", linkMembers).Num("hardLinkIndexBytes", store.HardLinks.AllocatedBytes)
            .Num("nameDedupHits", store.Names.DedupHits).Num("nameDedupChars", store.Names.DedupChars)
            .Num("reparseTags", store.ReparseTags.Count).Num("mountTargets", store.MountTargets.Count).Num("adsInfo", store.AdsInfo.Count)
            .Num("extensions", store.Extensions.Count)
            .Num("gcHeapSize", gcBefore.HeapSizeBytes).Num("gcCommitted", gcBefore.TotalCommittedBytes)
            .Num("gcFragmented", gcBefore.FragmentedBytes)
            .Num("gcTotalAfterFullCollect", totalAfterCollect)
            .Num("gcHeapAfterFullCollect", gcAfter.HeapSizeBytes).Num("gcCommittedAfterFullCollect", gcAfter.TotalCommittedBytes);
        var gens = gcAfter.GenerationInfo;
        string[] genNames = ["gen0", "gen1", "gen2", "loh", "poh"];
        for (int g = 0; g < gens.Length && g < genNames.Length; g++) j.Num("gcAfter_" + genNames[g], gens[g].SizeAfterBytes);
        beforeFinalize.Append(j, "preFinalize");
        afterScan.Append(j, "postScan");
        now.Append(j, "report");
        j.Print();
    }

    private static void AppendLinkCount(List<Row> rows, NodeStore store, long nodes) =>
        rows.Add(new Row { Name = "LinkCountTable", Elem = 8, Count = store.LinkCount.Count, Committed = store.LinkCount.AllocatedBytes });

    /// <summary>Mapped records and 4 KB pages of the record map holding at least one of them (only those are in the working set).</summary>
    private static (long Mapped, long Pages) TouchedPages(VirtualArray<uint> map)
    {
        const uint PerPage = 4096 / sizeof(uint);
        uint n = map.CommittedCount;
        long mapped = 0, pages = 0;
        for (uint p = 0; p < n; p += PerPage)
        {
            uint end = Math.Min(n, p + PerPage);
            long inPage = 0;
            for (uint i = p; i < end; i++)
                if (map[i] != 0) inPage++;
            mapped += inPage;
            if (inPage > 0) pages++;
        }
        return (mapped, pages);
    }

    private static long HighestRecord(VirtualArray<uint> map)
    {
        for (long i = (long)map.CommittedCount - 1; i >= 0; i--)
            if (map[(uint)i] != 0) return i;
        return -1;
    }

    private readonly record struct NameStats(long RefChars, long Distinct, long DistinctChars, long MultiLink,
        int LinkPages256, int LinkPages1K, int LinkPages4K);

    private static NameStats AnalyzeNames(NodeStore store)
    {
        uint n = store.ReadableNodeCount;
        long refChars = 0, distinctChars = 0, multi = 0;
        var set = new HashSet<string>(StringComparer.Ordinal);
        var lookup = set.GetAlternateLookup<ReadOnlySpan<char>>();
        HashSet<uint>[] pages = [new(), new(), new()];
        for (uint i = 0; i < n; i++)
        {
            ReadOnlySpan<char> name = store.GetName(i);
            refChars += name.Length;
            if (lookup.Add(name)) distinctChars += name.Length;
            if (LinkCountOf(store, i) > 1)
            {
                multi++;
                pages[0].Add(i >> 8);
                pages[1].Add(i >> 10);
                pages[2].Add(i >> 12);
            }
        }
        return new NameStats(refChars, set.Count, distinctChars, multi, pages[0].Count, pages[1].Count, pages[2].Count);
    }

    private static int LinkCountOf(NodeStore store, uint node) => store.LinkCount[node];
}

/// <summary>
/// Samples managed allocations during a scan (<c>scan --memory</c>) from the runtime's GCAllocationTick events
/// (one event per ~100 KB allocated, carrying the type of the object that crossed the threshold).
/// </summary>
internal sealed class AllocationSampler : System.Diagnostics.Tracing.EventListener
{
    private readonly Dictionary<string, long> _bytes = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private volatile bool _enabled;

    public void Start() => _enabled = true;

    public void Stop() => _enabled = false;

    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (string.Equals(source.Name, "Microsoft-Windows-DotNETRuntime", StringComparison.Ordinal))
            EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
    }

    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        if (!_enabled || e.EventName == null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.Payload == null) return;
        int iType = e.PayloadNames?.IndexOf("TypeName") ?? -1;
        int iAmount = e.PayloadNames?.IndexOf("AllocationAmount64") ?? -1;
        string type = iType >= 0 ? e.Payload[iType] as string ?? "?" : "?";
        long amount = iAmount >= 0 && e.Payload[iAmount] is ulong a ? (long)a : 100_000;
        lock (_lock) _bytes[type] = _bytes.GetValueOrDefault(type) + amount;
    }

    public void Print(int top = 12)
    {
        KeyValuePair<string, long>[] rows;
        lock (_lock) rows = _bytes.OrderByDescending(kv => kv.Value).Take(top).ToArray();
        foreach (var kv in rows) new JsonLine().Str("kind", "memAlloc").Str("type", kv.Key).Num("sampledBytes", kv.Value).Print();
    }
}

/// <summary><c>scan --memory</c>: samples the working set every 50 ms during a scan (where the peak happens).</summary>
internal sealed class MemoryTimeline : IDisposable
{
    private readonly List<(double Ms, string Phase, long Items, long WorkingSet, long Private, long GcHeap)> _samples = new(512);
    private readonly Lock _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Timer _timer;
    private ScanSession? _session;

    public MemoryTimeline() => _timer = new Timer(_ => Sample(), null, 0, 50);

    public void Attach(ScanSession session) => _session = session;

    private void Sample()
    {
        using var p = Process.GetCurrentProcess();
        var s = _session;
        lock (_lock)
            _samples.Add((_clock.Elapsed.TotalMilliseconds, s?.Phase.ToString() ?? "-", s?.ItemsProcessed ?? 0, p.WorkingSet64,
                p.PrivateMemorySize64, GC.GetGCMemoryInfo().HeapSizeBytes));
    }

    /// <summary>Stops sampling (takes one last sample first).</summary>
    public void Stop()
    {
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        Sample();
    }

    public void Dispose() => _timer.Dispose();

    public void Print()
    {
        lock (_lock)
        {
            if (_samples.Count == 0) return;
            int peak = 0;
            for (int i = 1; i < _samples.Count; i++)
                if (_samples[i].WorkingSet > _samples[peak].WorkingSet) peak = i;
            // Five evenly spaced samples, the peak, and every sample of the last 1.5 s.
            var picks = new SortedSet<int> { peak, _samples.Count - 1 };
            for (int k = 0; k < 5; k++) picks.Add(k * (_samples.Count - 1) / 5);
            double tail = _samples[^1].Ms - 1500;
            for (int i = 0; i < _samples.Count; i++)
                if (_samples[i].Ms >= tail) picks.Add(i);
            foreach (int i in picks)
            {
                var x = _samples[i];
                new JsonLine().Str("kind", "memTimeline").Bool("peak", i == peak).Dbl("ms", x.Ms, "0").Str("phase", x.Phase)
                    .Num("items", x.Items).Num("workingSet", x.WorkingSet).Num("privateBytes", x.Private).Num("gcHeap", x.GcHeap).Print();
            }
        }
    }
}
