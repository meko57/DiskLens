using DiskLens.Core.Model;

namespace DiskLens.Core.Stats;

/// <summary>Aggregate for one extension below a root.</summary>
public readonly record struct ExtensionStat(ushort ExtId, long Size, long Alloc, long Count);

/// <summary>Traversal helpers shared by the statistics passes.</summary>
internal static class Traversal
{
    /// <summary>
    /// Visits every live, counted file under <paramref name="root"/>. Uses a linear pass over the whole
    /// store when <paramref name="root"/> is node 0 (fast, parallel-friendly), otherwise a DFS.
    /// Caller holds the read lock.
    /// </summary>
    public static void ForEachFileDfs(NodeStore store, uint root, Action<uint> visit, CancellationToken ct)
    {
        var stack = new Stack<uint>();
        stack.Push(root);
        int tick = 0;
        while (stack.Count > 0)
        {
            uint n = stack.Pop();
            if ((++tick & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            ushort f = store.Flags[n];
            if ((f & (ushort)NodeFlags.Valid) == 0 || (f & (ushort)NodeFlags.Deleted) != 0) continue;
            if ((f & (ushort)NodeFlags.IsDir) != 0)
            {
                uint d = store.DirIdOf[n];
                if (d == NodeStore.None) continue;
                foreach (uint c in store.GetChildren(d)) stack.Push(c);
            }
            else if ((f & (ushort)NodeFlags.HardLinkSecondary) == 0)
            {
                visit(n);
            }
        }
    }

    public static bool IsCountedFile(ushort f) =>
        (f & (ushort)NodeFlags.Valid) != 0 &&
        (f & (ushort)(NodeFlags.IsDir | NodeFlags.Deleted | NodeFlags.HardLinkSecondary)) == 0;
}

/// <summary>Per-extension size/count distribution ("Dosya Türleri").</summary>
public static class ExtensionStats
{
    /// <summary>Accumulator per extension id.</summary>
    private struct Acc
    {
        public long Size;
        public long Alloc;
        public long Count;
    }

    /// <summary>Computes the distribution below <paramref name="root"/>, sorted by size descending. Hold the read lock.</summary>
    /// <remarks>Accumulators are sized by the extension ids in use (a few thousand), not by the 65536 possible ids: the
    /// parallel pass used to allocate 1.5 MB of large-object arrays per worker (~36 MB of garbage on a 24-thread machine).</remarks>
    public static ExtensionStat[] Compute(NodeStore store, uint root, CancellationToken ct = default)
    {
        int initial = Math.Min(65536, store.Extensions.Count + 16);
        Acc[] total = new Acc[initial];

        if (root == NodeStore.RootNode)
        {
            uint n = store.ReadableNodeCount;
            var lockObj = new Lock();
            Parallel.For(0, (int)((n + 65535) / 65536), new ParallelOptions { CancellationToken = ct },
                () => new Acc[initial],
                (chunk, _, local) =>
                {
                    uint start = (uint)chunk * 65536, end = Math.Min(n, start + 65536);
                    for (uint i = start; i < end; i++)
                    {
                        if (!Traversal.IsCountedFile(store.Flags[i])) continue;
                        ushort e = store.ExtId[i];
                        if (e >= local.Length) local = Grow(local, e);
                        ref Acc a = ref local[e];
                        a.Size += store.Size[i];
                        a.Alloc += store.Alloc[i];
                        a.Count++;
                    }
                    return local;
                },
                local =>
                {
                    lock (lockObj)
                    {
                        if (local.Length > total.Length) total = Grow(total, local.Length - 1);
                        for (int i = 0; i < local.Length; i++)
                        {
                            total[i].Size += local[i].Size;
                            total[i].Alloc += local[i].Alloc;
                            total[i].Count += local[i].Count;
                        }
                    }
                });
        }
        else
        {
            Traversal.ForEachFileDfs(store, root, i =>
            {
                ushort e = store.ExtId[i];
                if (e >= total.Length) total = Grow(total, e);
                ref Acc a = ref total[e];
                a.Size += store.Size[i];
                a.Alloc += store.Alloc[i];
                a.Count++;
            }, ct);
        }

        var list = new List<ExtensionStat>();
        for (int i = 0; i < total.Length; i++)
            if (total[i].Count > 0) list.Add(new ExtensionStat((ushort)i, total[i].Size, total[i].Alloc, total[i].Count));
        list.Sort((a, b) => b.Size.CompareTo(a.Size));
        return list.ToArray();
    }

    /// <summary>Grows <paramref name="a"/> so that index <paramref name="id"/> fits (ids appear while a scan runs; 0xFFFF = overflow).</summary>
    private static Acc[] Grow(Acc[] a, int id)
    {
        var g = new Acc[Math.Min(65536, Math.Max(id + 1, a.Length * 2))];
        a.CopyTo(g, 0);
        return g;
    }
}

/// <summary>Top-N largest files ("En Büyük Dosyalar").</summary>
public static class TopFiles
{
    /// <summary>Returns up to <paramref name="n"/> files below <paramref name="root"/>, largest first. Hold the read lock.</summary>
    public static uint[] Compute(NodeStore store, uint root, int n, bool byAllocated = false, CancellationToken ct = default)
    {
        if (n <= 0) return [];
        long Weight(uint i) => byAllocated ? store.Alloc[i] : store.Size[i];

        if (root == NodeStore.RootNode)
        {
            uint count = store.ReadableNodeCount;
            var partials = new System.Collections.Concurrent.ConcurrentBag<PriorityQueue<uint, long>>();
            Parallel.For(0, (int)((count + 65535) / 65536), new ParallelOptions { CancellationToken = ct },
                () => new PriorityQueue<uint, long>(n + 1),
                (chunk, _, heap) =>
                {
                    uint start = (uint)chunk * 65536, end = Math.Min(count, start + 65536);
                    for (uint i = start; i < end; i++)
                    {
                        if (!Traversal.IsCountedFile(store.Flags[i])) continue;
                        Offer(heap, i, Weight(i), n);
                    }
                    return heap;
                },
                heap => partials.Add(heap));
            var merged = new PriorityQueue<uint, long>(n + 1);
            foreach (var heap in partials)
                while (heap.TryDequeue(out uint node, out long w)) Offer(merged, node, w, n);
            return Drain(merged);
        }

        var h = new PriorityQueue<uint, long>(n + 1);
        Traversal.ForEachFileDfs(store, root, i => Offer(h, i, Weight(i), n), ct);
        return Drain(h);
    }

    private static void Offer(PriorityQueue<uint, long> heap, uint node, long weight, int n)
    {
        if (heap.Count < n) heap.Enqueue(node, weight);
        else if (heap.TryPeek(out _, out long min) && weight > min) heap.DequeueEnqueue(node, weight);
    }

    private static uint[] Drain(PriorityQueue<uint, long> heap)
    {
        var result = new uint[heap.Count];
        for (int i = result.Length - 1; i >= 0; i--) result[i] = heap.Dequeue();
        return result;
    }
}

/// <summary>Case-insensitive substring search over node names.</summary>
public static class NameSearch
{
    /// <summary>Returns matching live nodes (files and directories) below <paramref name="root"/>, in node order. Hold the read lock.</summary>
    public static uint[] Find(NodeStore store, uint root, string query, int maxResults = 100_000, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(query)) return [];
        uint count = store.ReadableNodeCount;
        var bag = new System.Collections.Concurrent.ConcurrentBag<List<uint>>();
        Parallel.For(0, (int)((count + 65535) / 65536), new ParallelOptions { CancellationToken = ct },
            () => new List<uint>(),
            (chunk, _, local) =>
            {
                uint start = (uint)chunk * 65536, end = Math.Min(count, start + 65536);
                for (uint i = start; i < end; i++)
                {
                    if (!store.IsLive(i) || i == NodeStore.RootNode) continue;
                    if (store.GetName(i).Contains(query.AsSpan(), StringComparison.OrdinalIgnoreCase))
                        local.Add(i);
                }
                return local;
            },
            local => bag.Add(local));
        var all = new List<uint>();
        foreach (var l in bag) all.AddRange(l);
        all.Sort();
        if (root != NodeStore.RootNode) all.RemoveAll(i => !PathBuilder.IsUnder(store, i, root));
        if (all.Count > maxResults) all.RemoveRange(maxResults, all.Count - maxResults);
        return all.ToArray();
    }
}
