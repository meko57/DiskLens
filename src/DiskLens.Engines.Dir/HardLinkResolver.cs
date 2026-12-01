using System.Diagnostics;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.Engines.Dir;

/// <summary>
/// End-of-scan hard-link pass. During the scan the first link to claim a FileId is counted (thread order
/// decides). Here the deterministic primary rule is applied to every group in <see cref="NodeStore.HardLinks"/>:
/// the primary is the link with the minimum <c>(parent directory record number, ordinal name)</c>; every
/// other link becomes <see cref="NodeFlags.HardLinkSecondary"/>, with totals fixed by delta propagation.
/// Groups whose links report different sizes (stale directory entries) are re-queried once first.
/// </summary>
/// <remarks>
/// Everything that only reads (snapshot, re-query I/O, choosing primaries) runs outside the lock. Under the
/// write lock only the flips are applied: flag + size/count deltas along the ancestor chain, then one
/// de-duplicated bottom-up LatestMTime recomputation. (<see cref="StoreMutator.SetHardLinkSecondary"/> recomputes
/// LatestMTime per flip, which rescans huge parents such as WinSxS's 30k children for every one of ~10k flips:
/// 61 ms under the lock instead of ~2 ms.)
/// </remarks>
internal static class HardLinkResolver
{
    public readonly record struct Result(int Groups, int Requeried, int Flips, double LockMs);

    /// <summary>One group: its live file links are <c>Flat[Start .. Start + Length)</c>.</summary>
    private struct GroupPlan
    {
        public int Start;
        public int Length;
        public uint Primary;
        public ushort LinkCount;
        public int FreshIndex; // -1: no re-query result
    }

    /// <summary>Visitor state: flat link buffer + plans (no per-group arrays; ~100k groups on a system volume).</summary>
    private struct Collector
    {
        public NodeStore Store;
        public uint[] Flat;
        public int FlatCount;
        public GroupPlan[] Plans;
        public int PlanCount;
        public int Groups;
    }

    public static Result Apply(NodeStore store, bool countOnce, VolumeInfo volume, CompressedSizeQuery compressedQuery, bool requery = true)
    {
        var index = store.HardLinks;
        int groupCount = index.Count;
        if (groupCount == 0) return default;

        // 1) Outside the lock: live links, fresh sizes for disagreeing groups, primaries.
        var c = new Collector { Store = store, Flat = new uint[index.MemberCount], Plans = new GroupPlan[groupCount] };
        index.ForEachGroup(ref c, static (ref Collector c, ulong _, ReadOnlySpan<uint> nodes) =>
        {
            c.Groups++;
            int start = c.FlatCount;
            foreach (uint n in nodes)
            {
                if (!c.Store.IsLive(n) || c.Store.IsDir(n)) continue;
                if (c.FlatCount == c.Flat.Length) Array.Resize(ref c.Flat, Math.Max(16, c.Flat.Length * 2));
                c.Flat[c.FlatCount++] = n;
            }
            int len = c.FlatCount - start;
            if (len == 0) return;
            if (c.PlanCount == c.Plans.Length) Array.Resize(ref c.Plans, Math.Max(16, c.Plans.Length * 2));
            c.Plans[c.PlanCount++] = new GroupPlan { Start = start, Length = len, Primary = c.Flat[start], FreshIndex = -1 };
        });
        uint[] flat = c.Flat;
        var plans = c.Plans.AsSpan(0, c.PlanCount);
        var fresh = new List<Fresh>();
        int requeried = 0;
        foreach (ref GroupPlan plan in plans)
        {
            ReadOnlySpan<uint> links = flat.AsSpan(plan.Start, plan.Length);
            uint linkCount = (uint)links.Length;
            if (requery && Disagree(store, links, out uint probe) && TryRequery(store, probe, volume, compressedQuery, out Fresh f))
            {
                plan.FreshIndex = fresh.Count;
                fresh.Add(f);
                linkCount = Math.Max(linkCount, f.Links);
                requeried++;
            }
            plan.LinkCount = (ushort)Math.Min(linkCount, ushort.MaxValue);
            for (int i = 1; i < links.Length; i++)
                if (Compare(store, links[i], plan.Primary) < 0) plan.Primary = links[i];
        }

        // 2) Link counts (a side table with its own lock: no need to hold the store lock for ~200k writes).
        store.LinkCount.EnsureCapacity(store.LinkCount.Count + c.FlatCount);
        foreach (ref GroupPlan plan in plans)
            foreach (uint node in flat.AsSpan(plan.Start, plan.Length)) store.LinkCount[node] = plan.LinkCount;

        // 3) Under the write lock: apply fixes and flips; then fix LatestMTime once.
        // The scan runner thread is BelowNormal: run at Normal while holding the lock so a busy machine
        // does not stretch the time the UI sees a missed TryEnterReadLock.
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        if (priority < ThreadPriority.Normal) thread.Priority = ThreadPriority.Normal;
        var dirty = new HashSet<uint>();
        var lockTimer = Stopwatch.StartNew();
        int flips = 0;
        store.Lock.EnterWriteLock();
        try
        {
            foreach (ref GroupPlan plan in plans)
            {
                ReadOnlySpan<uint> links = flat.AsSpan(plan.Start, plan.Length);
                if (plan.FreshIndex >= 0)
                {
                    Fresh f = fresh[plan.FreshIndex];
                    foreach (uint node in links)
                        StoreMutator.UpdateFile(store, node, f.Size, f.Alloc, f.MTime, store.Attr[node]);
                }
                if (!countOnce)
                {
                    // Every link counts. Secondaries can still exist when de-duplication ran during the scan and the
                    // enumeration later fell back to a class without file ids (dedup then is incomplete): undo them.
                    foreach (uint node in links)
                        if (Promote(store, node)) flips++;
                    continue;
                }
                if (links.Length < 2) continue;
                foreach (uint node in links)
                    if (node != plan.Primary && Demote(store, node, dirty)) flips++;
                if (Promote(store, plan.Primary)) flips++;
            }
            RecomputeLatestMTime(store, dirty);
            store.BumpVersion();
        }
        finally
        {
            store.Lock.ExitWriteLock();
            lockTimer.Stop();
            if (thread.Priority != priority) thread.Priority = priority;
        }
        return new Result(c.Groups, requeried, flips, lockTimer.Elapsed.TotalMilliseconds);
    }

    /// <summary>Counted → secondary: subtract from the ancestors; LatestMTime is fixed later in one pass.</summary>
    private static bool Demote(NodeStore store, uint node, HashSet<uint> dirty)
    {
        if (store.GetFlags(node).Has(NodeFlags.HardLinkSecondary)) return false;
        uint parentDir = store.DirIdOf[store.Parent[node]];
        Aggregator.PropagateUp(store.Dirs, parentDir, -store.Size[node], -store.Alloc[node], -1, 0, 0);
        store.SetFlags(node, NodeFlags.HardLinkSecondary);
        if (store.MTime[node] >= store.Dirs.LatestMTime[parentDir]) dirty.Add(parentDir);
        return true;
    }

    /// <summary>Secondary → counted.</summary>
    private static bool Promote(NodeStore store, uint node)
    {
        if (!store.GetFlags(node).Has(NodeFlags.HardLinkSecondary)) return false;
        uint parentDir = store.DirIdOf[store.Parent[node]];
        store.SetFlags(node, NodeFlags.None, NodeFlags.HardLinkSecondary);
        Aggregator.PropagateUp(store.Dirs, parentDir, store.Size[node], store.Alloc[node], 1, 0, 0);
        Aggregator.PropagateMaxMTime(store.Dirs, parentDir, store.MTime[node]);
        return true;
    }

    /// <summary>Recomputes LatestMTime of the dirty directories deepest-first, walking up only while values change.</summary>
    private static void RecomputeLatestMTime(NodeStore store, HashSet<uint> dirty)
    {
        if (dirty.Count == 0) return;
        var dirs = store.Dirs;
        var queue = new PriorityQueue<uint, int>(dirty.Count);
        foreach (uint d in dirty) queue.Enqueue(d, -PathBuilder.GetDepth(store, dirs.Node[d]));
        while (queue.TryDequeue(out uint d, out int negDepth))
        {
            long max = 0;
            foreach (uint c in store.GetChildren(d))
            {
                ushort f = store.Flags[c];
                if ((f & (ushort)NodeFlags.Valid) == 0 || (f & (ushort)NodeFlags.Deleted) != 0) continue;
                long m;
                if ((f & (ushort)NodeFlags.IsDir) != 0)
                {
                    uint cd = store.DirIdOf[c];
                    m = cd == NodeStore.None ? 0 : dirs.LatestMTime[cd];
                }
                else if ((f & (ushort)NodeFlags.HardLinkSecondary) != 0) continue;
                else m = store.MTime[c];
                if (m > max) max = m;
            }
            if (dirs.LatestMTime[d] == max) continue;
            dirs.LatestMTime[d] = max;
            uint parent = dirs.ParentDir[d];
            if (parent != NodeStore.None && dirty.Add(parent)) queue.Enqueue(parent, negDepth + 1);
        }
    }

    /// <summary>Primary-link order: Core <see cref="DiskLens.Core.Model.HardLinkOrder"/> (parent record number, then ordinal name), then NodeId.</summary>
    public static int Compare(NodeStore store, uint a, uint b)
    {
        int c = DiskLens.Core.Model.HardLinkOrder.Compare(ParentRecord(store, a), store.GetName(a), ParentRecord(store, b), store.GetName(b));
        return c != 0 ? c : a.CompareTo(b);
    }

    private static ulong ParentRecord(NodeStore store, uint node)
    {
        uint parentDir = store.DirIdOf[store.Parent[node]];
        return parentDir == NodeStore.None ? ulong.MaxValue : store.Dirs.Frn[parentDir] & FrnMap.RecordMask;
    }

    private readonly record struct Fresh(long Size, long Alloc, long MTime, uint Links);

    private static bool Disagree(NodeStore store, ReadOnlySpan<uint> nodes, out uint probe)
    {
        probe = NodeStore.None;
        long size = 0, alloc = 0;
        bool any = false, differ = false;
        foreach (uint node in nodes)
        {
            if (!store.IsLive(node) || store.IsDir(node)) continue;
            NodeFlags f = store.GetFlags(node);
            if ((f & (NodeFlags.CloudPlaceholder | NodeFlags.Offline)) != 0) return false; // never opened
            if (!any)
            {
                any = true;
                probe = node;
                size = store.Size[node];
                alloc = store.Alloc[node];
            }
            else if (store.Size[node] != size || store.Alloc[node] != alloc)
            {
                differ = true;
            }
        }
        return differ;
    }

    private static unsafe bool TryRequery(NodeStore store, uint node, VolumeInfo volume, CompressedSizeQuery query, out Fresh fresh)
    {
        fresh = default;
        NodeFlags f = store.GetFlags(node);
        bool wof = (f & NodeFlags.Wof) != 0;
        string path = PathNormalizer.ToExtended(PathBuilder.GetFullPath(store, node));
        uint flags = NtAccess.FlagBackupSemantics | (wof ? 0u : NtAccess.FlagOpenReparsePoint);
        nint h = DirInterop.CreateFile(path, NtAccess.ReadAttributes | NtAccess.Synchronize, NtAccess.ShareAll, NtAccess.OpenExisting, flags);
        if (h == -1 || h == 0) return false;
        try
        {
            if (!FileQueries.TryGetStandard(h, out long alloc, out long eof, out uint links)) return false;
            if (!FileQueries.TryGetBasic(h, out long mtime, out _)) mtime = store.MTime[node];
            long cluster = Math.Max(1, volume.ClusterSize);
            // The handle is open anyway: class 28 is the truth for WOF, compressed and sparse files on every file system.
            bool needsCompressed = query != CompressedSizeQuery.Never && (wof || (query != CompressedSizeQuery.WofOnly &&
                (((f & NodeFlags.Compressed) != 0 && volume.SupportsCompression) || ((f & NodeFlags.Sparse) != 0 && volume.SupportsSparse))));
            if (needsCompressed && FileQueries.TryGetCompressedSize(h, out long compressed))
                alloc = (compressed + cluster - 1) / cluster * cluster;
            else if (volume.IsNtfs && alloc > 0 && alloc < cluster)
                alloc = 0; // resident
            fresh = new Fresh(eof, alloc, mtime, links);
            return true;
        }
        finally
        {
            Kernel32.CloseHandle(h);
        }
    }
}
