using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace DiskLens.Treemap;

/// <summary>
/// Builds a squarified, optionally nested treemap layout, breadth-first. One builder per build
/// thread (it reuses scratch buffers); <see cref="RenderJobRunner"/> owns one.
/// </summary>
/// <remarks>
/// <para><b>Per container</b> (O(k) in its child count k, plus O(m log m) only when the source is not
/// sorted, m = number of placed children):</para>
/// <list type="number">
/// <item>Read every child weight once; weights &lt;= 0 are ignored; verify the descending order.</item>
/// <item><c>scale = contentArea / totalWeight</c>; a child is placed when <c>w * scale &gt;= MinTilePx^2</c>.
/// In descending order this is a prefix ("the first child below the minimum ends the loop"); the rest
/// is merged into one <see cref="TmKind.SmallItems"/> tile placed last. Unsorted sources: the placed
/// children are selected in O(k) and only they are sorted (weight desc, original index asc).</item>
/// <item>Squarify the placed areas (+ SmallItems) into the content rect.</item>
/// </list>
/// <para><b>Nesting:</b> Nested mode expands a container (depth &gt; 0) only when it is at least
/// NestedMinWidthPx x NestedMinHeightPx; it then gets padding <c>max(1, PaddingPx - depth/2)</c> and a
/// header strip when <c>ShowHeaders</c> and <c>H &gt;= 3 * HeaderHeightPx</c>. Smaller containers, empty
/// ones, ones whose every child is culled, ones at MaxDepth and ones that would exceed MaxRects are
/// drawn as folder leaves (<see cref="TmRectFlags.CollapsedContainer"/>). LeavesOnly mode expands every
/// container without frames. The root never has padding or a header.</para>
/// <para><b>Cushions:</b> each rect adds a ridge per axis on top of its parent's coefficients:
/// <c>s1 += 4h(x2+x1)/(x2-x1)</c>, <c>s2 -= 4h/(x2-x1)</c> with <c>h = H*F^depth</c>.</para>
/// <para><b>Folder tints</b> (<see cref="TreemapOptions.TintCollapsedFolders"/>): a container that collapses into a folder
/// leaf gets the key of its dominant content (<see cref="ITreemapSource.DominantColorKey"/>, by default
/// <see cref="FindDominantColorKey{TSrc}"/>: O(depth) on a sorted source) and <see cref="TmRectFlags.DominantKey"/>. The
/// walks run in one pass after the BFS, in parallel from <see cref="ParallelTintThreshold"/> folder leaves on.</para>
/// <para><b>Header chains</b> (<see cref="TreemapOptions.MergeHeaderChains"/>): when a container with a header (or one
/// already chained) has a container as its largest child and that child fills the content except for a strip thinner
/// than <see cref="TreemapOptions.HeaderHeightPx"/>, the child is marked <see cref="TmRectFlags.ChainedHeader"/>: it gets no
/// header of its own (and no padding when it is the only child), and the head's header labels the joined path.</para>
/// <para><b>Textured SmallItems</b> (<see cref="TreemapOptions.TextureSmallItems"/>): a SmallItems tile whose sides are at
/// least a third of TextureMinPx and whose area is at least <c>TextureMinPx²</c> or 2 % of the view gets
/// <see cref="TmRectFlags.Textured"/> and, with tints on, the key that dominates its 16 largest merged items.</para>
/// <para><b>Parallelism:</b> containers are expanded level by level. When a level has at least
/// <see cref="ParallelThreshold"/> children in total, its containers are expanded concurrently into
/// worker buffers, then accepted serially in BFS order (MaxRects check, append). The result is
/// identical to a serial build. The source struct is then copied per worker and read concurrently:
/// it must allow concurrent reads (a NodeStore under the read lock held by the build thread does).
/// Set <see cref="MaxDegreeOfParallelism"/> to 1 for a strictly single-threaded build.</para>
/// </remarks>
public sealed class TreemapLayoutBuilder
{
    /// <summary><see cref="ITreemapSource.DominantColorKey"/> result: no dominant content (plain folder color).</summary>
    public const int NoColorKey = -1;

    /// <summary><see cref="ITreemapSource.DominantColorKey"/> default: the builder walks the source itself.</summary>
    public const int AutoColorKey = -2;

    /// <summary>Levels a dominant-key walk descends at most (deeper chains give <see cref="NoColorKey"/>).</summary>
    public const int DominantKeyMaxDepth = 64;

    /// <summary>Children a dominant-key walk reads per level at most (unsorted sources; a sorted one reads one).</summary>
    public const int DominantKeyMaxScan = 4096;

    /// <summary>Merged items whose keys decide a textured SmallItems tile's tint (the largest ones).</summary>
    internal const int SmallItemsKeySamples = 16;

    private readonly Worker _main = new();
    private readonly Stack<Worker> _spare = new();
    private readonly List<Worker> _used = [];
    private readonly Lock _workerLock = new();
    private int[] _level = new int[256];
    private Result[] _results = new Result[256];
    private int[] _collapsed = new int[256];
    private int _collapsedCount;
    private int _lastCount = 1024;

    /// <summary>Parallelism of the level expansion and the tint pass (-1 = default, 1 = single-threaded).</summary>
    public int MaxDegreeOfParallelism { get; set; } = -1;

    /// <summary>Minimum number of children in a BFS level before it is expanded in parallel.</summary>
    public int ParallelThreshold { get; set; } = 32_768;

    /// <summary>Minimum number of folder leaves before their dominant-key walks run in parallel.</summary>
    public int ParallelTintThreshold { get; set; } = 1024;

    /// <summary>Diagnostics: children whose weight the last build read (the O(k) passes).</summary>
    public long LastVisitedChildren { get; private set; }

    private struct Item
    {
        public long Weight;
        public int Index;
    }

    private readonly struct ItemComparer : IComparer<Item>
    {
        public int Compare(Item a, Item b)
        {
            if (a.Weight != b.Weight) return a.Weight > b.Weight ? -1 : 1;
            return a.Index.CompareTo(b.Index);
        }
    }

    /// <summary>Scratch of one expanding thread; children are staged in <see cref="Buf"/>.</summary>
    private sealed class Worker
    {
        public long[] Wts = new long[1024];
        public Item[] Cands = new Item[256];
        public double[] Areas = new double[256];
        public RectF[] Out = new RectF[256];
        public TmRect[] Buf = new TmRect[256];
        public int BufCount;
        public long Visited;
        public long RootTotal;
    }

    private struct Result
    {
        public Worker? Worker;
        public int Offset;
        public int Count;
    }

    private readonly struct Params
    {
        public readonly double MinArea;
        public readonly double H;
        public readonly double F;
        public readonly long FreeSpace;
        public readonly int MaxDepth;
        public readonly int MaxRects;
        public readonly int Padding;
        public readonly int Header;
        public readonly float NestedMinW;
        public readonly float NestedMinH;
        public readonly bool Nested;
        public readonly bool ShowHeaders;
        public readonly bool Tint;
        public readonly bool MergeChains;
        public readonly bool Texture;
        public readonly double TextureMinArea;
        public readonly float TextureMinSide;
        public readonly double TextureViewArea;

        public Params(TreemapOptions o, int width, int height)
        {
            double t = Math.Max(0, (double)o.MinTilePx);
            MinArea = t * t;
            H = o.CushionHeight;
            F = o.CushionFalloff;
            FreeSpace = Math.Max(0, o.FreeSpaceWeight);
            MaxDepth = Math.Clamp(o.MaxDepth, 0, ushort.MaxValue - 1);
            MaxRects = Math.Max(1, o.MaxRects);
            Padding = Math.Clamp(o.PaddingPx, 0, 255);
            Header = Math.Clamp(o.HeaderHeightPx, 0, 255);
            NestedMinW = Math.Max(1, o.NestedMinWidthPx);
            NestedMinH = Math.Max(1, o.NestedMinHeightPx);
            Nested = o.Layout == TreemapLayoutMode.Nested;
            ShowHeaders = o.ShowHeaders;
            Tint = o.TintCollapsedFolders;
            MergeChains = o.MergeHeaderChains && Nested && ShowHeaders && Header > 0;
            Texture = o.TextureSmallItems;
            double tex = Math.Clamp(o.TextureMinPx, 8, 4096);
            TextureMinArea = tex * tex;
            TextureMinSide = (float)(tex / 3);
            TextureViewArea = 0.02 * width * height;
        }
    }

    /// <summary>
    /// Default <see cref="ITreemapSource.DominantColorKey"/>: follows the largest-weight child from
    /// <paramref name="container"/> down to a file and returns that file's color key, or <see cref="NoColorKey"/> when a
    /// level has no positive child or the chain is deeper than <see cref="DominantKeyMaxDepth"/>. On a sorted source
    /// (<see cref="ITreemapSource.IsSortedDescending"/>) the first child is taken when its weight is positive, so the walk
    /// is O(depth); otherwise each level picks the maximum of its first <see cref="DominantKeyMaxScan"/> children (ties:
    /// the earlier child). Allocation-free; never holds a span across a <c>GetChildren</c> call.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int FindDominantColorKey<TSrc>(ref TSrc source, uint container) where TSrc : struct, ITreemapSource
    {
        bool sorted = source.IsSortedDescending;
        uint node = container;
        for (int depth = 0; depth < DominantKeyMaxDepth; depth++)
        {
            ReadOnlySpan<uint> kids = source.GetChildren(node);
            int n = Math.Min(kids.Length, DominantKeyMaxScan);
            if (n == 0) return NoColorKey;
            uint best = kids[0];
            long bestWeight = source.Weight(best);
            // Sorted: the first child is the largest unless it is not positive (a wrong hint or zero weights): then scan.
            if (!sorted || bestWeight <= 0)
            {
                for (int i = 1; i < n; i++)
                {
                    long wt = source.Weight(kids[i]);
                    if (wt > bestWeight)
                    {
                        bestWeight = wt;
                        best = kids[i];
                    }
                }
            }
            if (bestWeight <= 0) return NoColorKey;
            if (!source.IsContainer(best)) return source.ColorKey(best);
            node = best;
        }
        return NoColorKey;
    }

    /// <summary>The source's dominant key of <paramref name="node"/>, falling back to the builder's walk.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DominantKeyOf<TSrc>(ref TSrc src, uint node) where TSrc : struct, ITreemapSource
    {
        int k = src.DominantColorKey(node);
        if (k == AutoColorKey) k = FindDominantColorKey(ref src, node);
        return (uint)k <= ushort.MaxValue ? k : NoColorKey;
    }

    /// <summary>Gives collapsed container <paramref name="q"/> its dominant content key (writes only rect q).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TintCollapsed<TSrc>(ref TSrc src, TreemapLayout layout, int q, in Params p) where TSrc : struct, ITreemapSource
    {
        if (!p.Tint) return;
        ref TmRect r = ref layout.At(q);
        int k = DominantKeyOf(ref src, r.Node);
        if (k < 0) return;
        r.ColorKey = (ushort)k;
        r.Flags |= TmRectFlags.DominantKey;
    }

    /// <summary>
    /// Builds the layout of <paramref name="root"/> for a <paramref name="width"/> x <paramref name="height"/>
    /// pixel viewport. The returned layout carries one reference owned by the caller.
    /// </summary>
    /// <exception cref="OperationCanceledException">When <paramref name="cancellationToken"/> fires (checked every 64 containers).</exception>
    public TreemapLayout Build<TSrc>(ref TSrc source, uint root, int width, int height, TreemapOptions options,
        CancellationToken cancellationToken = default) where TSrc : struct, ITreemapSource
    {
        ArgumentNullException.ThrowIfNull(options);
        long t0 = Stopwatch.GetTimestamp();
        width = Math.Max(0, width);
        height = Math.Max(0, height);
        var p = new Params(options, width, height);
        var layout = new TreemapLayout(EstimateCapacity(width, height, p), root, width, height, options);
        _main.Visited = 0;
        _main.BufCount = 0;
        _collapsedCount = 0;
        long visited = 0;
        try
        {
            BuildCore(ref source, layout, in p, cancellationToken, ref visited);
        }
        catch
        {
            layout.Release();
            throw;
        }
        finally
        {
            RecycleWorkers(ref visited);
            LastVisitedChildren = visited + _main.Visited;
        }
        _lastCount = layout.Count;
        layout.BuildTime = Stopwatch.GetElapsedTime(t0);
        return layout;
    }

    private int EstimateCapacity(int width, int height, in Params p)
    {
        double px = (double)width * height;
        double est = px / (Math.Max(p.MinArea, 1) * 32);
        int e = (int)Math.Min(Math.Max(est, 64), p.MaxRects); // not Clamp: it throws when MaxRects < 64
        int last = (int)Math.Min((long)_lastCount + _lastCount / 8, p.MaxRects);
        return Math.Max(e, last);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void BuildCore<TSrc>(ref TSrc src, TreemapLayout layout, in Params p, CancellationToken ct, ref long visited)
        where TSrc : struct, ITreemapSource
    {
        ref TmRect r0 = ref layout.AppendUnchecked();
        r0 = default;
        r0.Right = layout.Width;
        r0.Bottom = layout.Height;
        r0.Node = layout.Root;
        r0.Parent = -1;
        r0.FirstChild = -1;
        r0.Weight = src.Weight(layout.Root);
        bool rootIsContainer = src.IsContainer(layout.Root);
        r0.Kind = rootIsContainer ? TmKind.Container : TmKind.Leaf;
        r0.ColorKey = rootIsContainer ? (ushort)0 : src.ColorKey(layout.Root);
        AddRidges(ref r0, 0, 0, 0, 0, p.H);
        layout.TotalWeight = Math.Max(0, r0.Weight);
        _main.RootTotal = 0;

        bool allowParallel = MaxDegreeOfParallelism != 1 && Environment.ProcessorCount > 1;
        int levelStart = 0, levelEnd = 1;
        while (levelStart < levelEnd)
        {
            ct.ThrowIfCancellationRequested();
            int m = 0;
            long work = 0;
            for (int q = levelStart; q < levelEnd; q++)
            {
                ref TmRect r = ref layout.At(q);
                if (r.Kind != TmKind.Container) continue;
                if (m == _level.Length) Array.Resize(ref _level, m * 2);
                _level[m++] = q;
                if (allowParallel) work += src.ChildCount(r.Node);
            }
            if (m > 0)
            {
                if (allowParallel && m > 1 && work >= ParallelThreshold) ExpandLevelParallel(ref src, layout, m, in p, ct, ref visited);
                else ExpandLevelSerial(ref src, layout, m, in p, ct);
            }
            if (levelStart == 0 && _main.RootTotal > 0) layout.TotalWeight = _main.RootTotal;
            levelStart = levelEnd;
            levelEnd = layout.Count;
        }
        ct.ThrowIfCancellationRequested();
        if (p.Tint && _collapsedCount > 0) TintPass(ref src, layout, in p, ct, allowParallel);
    }

    /// <summary>
    /// Tints every container that collapsed into a folder leaf (recorded by <see cref="Accept"/>). The walks are pure
    /// reads and each writes only its own rect, so they run in parallel chunks once there are many (they are bound by
    /// memory latency: about 0.4 µs each on a real 3M-node store); the result does not depend on the order.
    /// <see cref="TintCollapsed{TSrc}"/> is fully optimized from its first call: at Tier0 the constant default of
    /// <see cref="ITreemapSource.DominantColorKey"/> would not be inlined and would box a struct source per folder.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void TintPass<TSrc>(ref TSrc src, TreemapLayout layout, in Params p, CancellationToken ct, bool allowParallel)
        where TSrc : struct, ITreemapSource
    {
        int n = _collapsedCount;
        int[] list = _collapsed;
        if (!allowParallel || n < ParallelTintThreshold)
        {
            for (int i = 0; i < n; i++)
            {
                if ((i & 255) == 255) ct.ThrowIfCancellationRequested();
                TintCollapsed(ref src, layout, list[i], in p);
            }
            return;
        }
        const int Chunk = 128;
        TSrc copy = src;
        Params pp = p;
        var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = MaxDegreeOfParallelism };
        try
        {
            Parallel.For(0, (n + Chunk - 1) / Chunk, po, c =>
            {
                TSrc s = copy;
                int end = Math.Min(n, (c + 1) * Chunk);
                for (int i = c * Chunk; i < end; i++)
                {
                    if (ct.IsCancellationRequested) return;
                    TintCollapsed(ref s, layout, list[i], in pp);
                }
            });
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Throw(ae.InnerExceptions[0]);
        }
        ct.ThrowIfCancellationRequested();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ExpandLevelSerial<TSrc>(ref TSrc src, TreemapLayout layout, int m, in Params p, CancellationToken ct)
        where TSrc : struct, ITreemapSource
    {
        Worker w = _main;
        for (int i = 0; i < m; i++)
        {
            if ((i & 63) == 63) ct.ThrowIfCancellationRequested();
            int q = _level[i];
            w.BufCount = 0;
            int c = ExpandCore(ref src, layout, q, in p, w);
            Accept(layout, q, w, 0, c, in p);
        }
        w.BufCount = 0;
    }

    private void ExpandLevelParallel<TSrc>(ref TSrc src, TreemapLayout layout, int m, in Params p, CancellationToken ct, ref long visited)
        where TSrc : struct, ITreemapSource
    {
        if (_results.Length < m) _results = new Result[Math.Max(m, _results.Length * 2)];
        Result[] results = _results;
        int[] level = _level;
        TSrc copy = src;
        Params pp = p;
        var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = MaxDegreeOfParallelism };
        try
        {
            Parallel.For(0, m, po, RentWorker, (i, state, w) =>
            {
                if (ct.IsCancellationRequested)
                {
                    state.Stop();
                    return w;
                }
                TSrc s = copy;
                int off = w.BufCount;
                int c = ExpandCore(ref s, layout, level[i], in pp, w);
                results[i].Worker = w;
                results[i].Offset = off;
                results[i].Count = c;
                return w;
            }, ParkWorker);
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Throw(ae.InnerExceptions[0]);
        }
        ct.ThrowIfCancellationRequested();

        for (int i = 0; i < m; i++)
        {
            ref Result res = ref results[i];
            Accept(layout, level[i], res.Worker!, res.Offset, res.Count, in p);
            res.Worker = null;
        }
        RecycleWorkers(ref visited);
    }

    private Worker RentWorker()
    {
        lock (_workerLock) return _spare.Count > 0 ? _spare.Pop() : new Worker();
    }

    private void ParkWorker(Worker w)
    {
        lock (_workerLock) _used.Add(w);
    }

    private void RecycleWorkers(ref long visited)
    {
        lock (_workerLock)
        {
            foreach (var w in _used)
            {
                visited += w.Visited;
                w.Visited = 0;
                w.BufCount = 0;
                _spare.Push(w);
            }
            _used.Clear();
        }
    }

    /// <summary>
    /// Appends the staged children of container <paramref name="q"/> or collapses it into a folder leaf, which is then
    /// recorded for the <see cref="TintPass{TSrc}"/> (serial, in BFS order).
    /// </summary>
    private void Accept(TreemapLayout layout, int q, Worker w, int offset, int count, in Params p)
    {
        bool truncated = false;
        if (count > 0 && layout.Count + count > p.MaxRects)
        {
            truncated = true;
            layout.IsTruncated = true;
            count = 0;
        }
        if (count <= 0)
        {
            ref TmRect r = ref layout.At(q);
            r.Kind = TmKind.Leaf;
            r.Flags = (r.Flags & ~TmRectFlags.ChainedHeader) | TmRectFlags.CollapsedContainer |
                      (truncated ? TmRectFlags.Truncated : TmRectFlags.None);
            r.PadPx = 0;
            r.HeaderPx = 0;
            r.FirstChild = -1;
            r.ItemCount = 0;
            if (p.Tint)
            {
                if (_collapsedCount == _collapsed.Length) Array.Resize(ref _collapsed, _collapsedCount * 2);
                _collapsed[_collapsedCount++] = q;
            }
            return;
        }
        int first = layout.Count;
        layout.AppendRange(new ReadOnlySpan<TmRect>(w.Buf, offset, count));
        ref TmRect rr = ref layout.At(q);
        rr.FirstChild = first;
        rr.ItemCount = count;
    }

    /// <summary>
    /// Lays out the children of container <paramref name="q"/> into <c>w.Buf[w.BufCount..]</c> and returns
    /// their count, or 0 when the container must be drawn as a folder leaf. Writes only rect q's
    /// PadPx/HeaderPx (thread-safe across distinct containers).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ExpandCore<TSrc>(ref TSrc src, TreemapLayout layout, int q, in Params p, Worker w)
        where TSrc : struct, ITreemapSource
    {
        ref TmRect r = ref layout.At(q);
        int depth = r.Depth;
        if (depth >= p.MaxDepth) return 0;
        float rw = r.Right - r.X, rh = r.Bottom - r.Y;
        if (!(rw > 0 && rh > 0)) return 0;

        bool chained = (r.Flags & TmRectFlags.ChainedHeader) != 0;
        int pad = 0, header = 0;
        if (p.Nested && depth > 0)
        {
            if (rw < p.NestedMinW || rh < p.NestedMinH) return 0;
            pad = p.Padding == 0 ? 0 : Math.Max(1, p.Padding - depth / 2);
            if (chained)
            {
                // The header is merged into the chain head's. An only child fills its parent's content exactly, so it
                // needs no frame either (its parent's frame already surrounds it). The parent was accepted a level ago.
                if (layout.At(r.Parent).ItemCount == 1) pad = 0;
            }
            else if (p.ShowHeaders && p.Header > 0 && rh >= 3f * p.Header)
            {
                header = p.Header;
            }
        }
        r.PadPx = (byte)pad;
        r.HeaderPx = (byte)header;
        r.GetContent(out float cx0, out float cy0, out float cx1, out float cy1);
        if (!(cx1 > cx0 && cy1 > cy0)) return 0;
        double area = ((double)cx1 - cx0) * ((double)cy1 - cy0);

        uint node = r.Node;
        long free = q == 0 ? p.FreeSpace : 0;
        if (free == 0 && src.ChildCount(node) == 0) return 0;
        ReadOnlySpan<uint> kids = src.GetChildren(node);
        int n = kids.Length;
        int nAll = n + (free > 0 ? 1 : 0);
        if (nAll == 0) return 0;
        w.Visited += n;

        // ---- 1) weights, total, order check ----------------------------------------------------
        if (w.Wts.Length < nAll) w.Wts = new long[Math.Max(nAll, w.Wts.Length * 2)];
        long[] wts = w.Wts;
        // Hinted sources are verified in this pass; unhinted ones go straight to select-and-sort.
        bool sorted = src.IsSortedDescending;
        long total = 0, prev = long.MaxValue;
        int positive = 0;
        for (int i = 0; i < n; i++)
        {
            long wt = src.Weight(kids[i]);
            wts[i] = wt;
            if (wt > prev) sorted = false;
            prev = wt;
            if (wt > 0)
            {
                total += wt;
                positive++;
            }
        }
        if (free > 0)
        {
            wts[n] = free;
            if (free > prev) sorted = false;
            total += free;
            positive++;
        }
        if (positive == 0 || total <= 0) return 0;
        if (q == 0) w.RootTotal = total;

        // ---- 2) culling: placed children (descending), rest -> SmallItems ------------------------
        double scale = area / total;
        double minArea = p.MinArea;
        int placed;
        long placedWeight = 0;
        Item[] cands = w.Cands;
        if (sorted)
        {
            int i = 0;
            while (i < nAll)
            {
                long wt = wts[i];
                if (wt <= 0 || wt * scale < minArea) break;
                placedWeight += wt;
                i++;
            }
            placed = i;
        }
        else
        {
            if (cands.Length < positive) w.Cands = cands = new Item[Math.Max(positive, cands.Length * 2)];
            int m = 0;
            for (int i = 0; i < nAll; i++)
            {
                long wt = wts[i];
                if (wt > 0 && wt * scale >= minArea)
                {
                    cands[m].Weight = wt;
                    cands[m].Index = i;
                    m++;
                    placedWeight += wt;
                }
            }
            placed = m;
            if (m > 1) cands.AsSpan(0, m).Sort(default(ItemComparer));
        }
        if (placed == 0) return 0;

        int smallCount = positive - placed;
        long smallWeight = total - placedWeight;
        bool hasSmall = smallCount > 0;
        int itemCount = placed + (hasSmall ? 1 : 0);

        // ---- 3) squarify ------------------------------------------------------------------------
        if (w.Areas.Length < itemCount)
        {
            int cap = Math.Max(itemCount, w.Areas.Length * 2);
            w.Areas = new double[cap];
            w.Out = new RectF[cap];
        }
        double[] areas = w.Areas;
        if (sorted)
        {
            for (int i = 0; i < placed; i++) areas[i] = wts[i] * scale;
        }
        else
        {
            for (int i = 0; i < placed; i++) areas[i] = cands[i].Weight * scale;
        }
        if (hasSmall) areas[placed] = smallWeight * scale;
        RectF[] outRects = w.Out;
        Squarifier.Layout(new ReadOnlySpan<double>(areas, 0, itemCount), cx0, cy0, cx1, cy1, outRects.AsSpan(0, itemCount));

        // ---- 3b) header chain: does the largest child (a container) take the whole content but a sub-header strip? --
        bool chainFirst = false;
        if (p.MergeChains && (header > 0 || chained))
        {
            int idx0 = sorted ? 0 : cands[0].Index;
            if (idx0 < n && src.IsContainer(kids[idx0]))
            {
                ref RectF e0 = ref outRects[0];
                float rest;
                if (itemCount == 1) rest = 0;
                else if (e0.X0 == cx0 && e0.X1 == cx1) rest = (cy1 - cy0) - (e0.Y1 - e0.Y0);
                else if (e0.Y0 == cy0 && e0.Y1 == cy1) rest = (cx1 - cx0) - (e0.X1 - e0.X0);
                else rest = float.PositiveInfinity;
                chainFirst = rest < p.Header;
            }
        }

        // ---- 4) stage child rects ---------------------------------------------------------------
        float ps1x = r.S1x, ps2x = r.S2x, ps1y = r.S1y, ps2y = r.S2y;
        double hc = p.H * Math.Pow(p.F, depth + 1);
        ushort cd = (ushort)(depth + 1);
        int start = w.BufCount;
        if (w.Buf.Length < start + itemCount) Array.Resize(ref w.Buf, Math.Max(start + itemCount, w.Buf.Length * 2));
        TmRect[] buf = w.Buf;
        int textured = -1;
        for (int i = 0; i < itemCount; i++)
        {
            ref RectF e = ref outRects[i];
            ref TmRect c = ref buf[start + i];
            c.X = e.X0;
            c.Y = e.Y0;
            c.Right = e.X1;
            c.Bottom = e.Y1;
            AddRidges(ref c, ps1x, ps2x, ps1y, ps2y, hc);
            c.Parent = q;
            c.Depth = cd;
            c.FirstChild = -1;
            c.Flags = i == 0 && chainFirst ? TmRectFlags.ChainedHeader : TmRectFlags.None;
            c.HeaderPx = 0;
            c.PadPx = 0;
            if (i < placed)
            {
                int idx = sorted ? i : cands[i].Index;
                c.Weight = wts[idx];
                c.ItemCount = 0;
                if (idx >= n)
                {
                    c.Node = TmRect.NoNode;
                    c.Kind = TmKind.FreeSpace;
                    c.ColorKey = 0;
                }
                else
                {
                    uint cn = kids[idx];
                    c.Node = cn;
                    if (src.IsContainer(cn))
                    {
                        c.Kind = TmKind.Container;
                        c.ColorKey = 0;
                    }
                    else
                    {
                        c.Kind = TmKind.Leaf;
                        c.ColorKey = src.ColorKey(cn);
                    }
                }
            }
            else
            {
                c.Kind = TmKind.SmallItems;
                c.Node = node;
                c.Weight = smallWeight;
                c.ItemCount = smallCount;
                c.ColorKey = 0;
                if (p.Texture && IsLargeTile(e.X1 - e.X0, e.Y1 - e.Y0, in p))
                {
                    c.Flags = TmRectFlags.Textured;
                    textured = start + i;
                }
            }
        }
        w.BufCount = start + itemCount;
        // Last: the walks below call GetChildren, which ends the validity of `kids`.
        if (textured >= 0 && p.Tint)
            TintSmallItems(ref src, kids, wts, n, nAll, placed, sorted, scale, minArea, ref buf[textured]);
        return itemCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLargeTile(float w, float h, in Params p)
    {
        if (!(w >= p.TextureMinSide && h >= p.TextureMinSide)) return false; // thin strips keep the hatch
        double a = (double)w * h;
        return a >= p.TextureMinArea || a >= p.TextureViewArea;
    }

    /// <summary>
    /// Tints a textured SmallItems tile by the key that carries most weight among its <see cref="SmallItemsKeySamples"/>
    /// largest merged children (a merged folder counts with its dominant key). Bounded: one O(k) selection pass plus at
    /// most 16 dominant-key walks, and only for the few tiles that are large enough to be textured.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TintSmallItems<TSrc>(ref TSrc src, ReadOnlySpan<uint> kids, long[] wts, int n, int nAll, int placed,
        bool sorted, double scale, double minArea, ref TmRect tile) where TSrc : struct, ITreemapSource
    {
        const int K = SmallItemsKeySamples;
        Span<uint> ids = stackalloc uint[K];
        Span<long> ws = stackalloc long[K];
        int m = 0;
        if (sorted)
        {
            // Descending: the merged children are the suffix after the placed prefix (index n is free space).
            for (int i = placed; i < nAll && m < K; i++)
            {
                long wt = wts[i];
                if (wt <= 0) break;
                if (i >= n) continue;
                ids[m] = kids[i];
                ws[m] = wt;
                m++;
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                long wt = wts[i];
                if (wt <= 0 || wt * scale >= minArea) continue; // ignored, or placed
                if (m == K && wt <= ws[K - 1]) continue;
                int j = m < K ? m++ : K - 1;
                while (j > 0 && ws[j - 1] < wt)
                {
                    ws[j] = ws[j - 1];
                    ids[j] = ids[j - 1];
                    j--;
                }
                ws[j] = wt;
                ids[j] = kids[i];
            }
        }
        // `kids` is not used below this point (DominantKeyOf may call GetChildren).
        Span<int> keys = stackalloc int[K];
        Span<long> sums = stackalloc long[K];
        int nk = 0;
        for (int i = 0; i < m; i++)
        {
            uint child = ids[i];
            int key = src.IsContainer(child) ? DominantKeyOf(ref src, child) : src.ColorKey(child);
            if (key < 0) continue;
            int j = 0;
            while (j < nk && keys[j] != key) j++;
            if (j == nk)
            {
                keys[nk] = key;
                sums[nk] = 0;
                nk++;
            }
            sums[j] += ws[i];
        }
        if (nk == 0) return;
        int best = 0;
        for (int j = 1; j < nk; j++)
            if (sums[j] > sums[best]) best = j; // ties: the key of the heavier item (seen first)
        tile.ColorKey = (ushort)keys[best];
        tile.Flags |= TmRectFlags.DominantKey;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRidges(ref TmRect c, float s1x, float s2x, float s1y, float s2y, double h)
    {
        double x0 = c.X, x1 = c.Right, y0 = c.Y, y1 = c.Bottom;
        double dx = x1 - x0, dy = y1 - y0;
        double h4 = 4 * h;
        if (dx > 0)
        {
            c.S1x = (float)(s1x + h4 * (x1 + x0) / dx);
            c.S2x = (float)(s2x - h4 / dx);
        }
        else
        {
            c.S1x = s1x;
            c.S2x = s2x;
        }
        if (dy > 0)
        {
            c.S1y = (float)(s1y + h4 * (y1 + y0) / dy);
            c.S2y = (float)(s2y - h4 / dy);
        }
        else
        {
            c.S1y = s1y;
            c.S2y = s2y;
        }
    }
}
