using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using DiskLens.Treemap;
using Xunit.Abstractions;

namespace DiskLens.Treemap.Tests;

/// <summary>A source that overrides <see cref="ITreemapSource.DominantColorKey"/> (the App's NodeStore source does too).</summary>
internal readonly struct OverrideSource(ArrayTree tree, int key) : ITreemapSource
{
    public ReadOnlySpan<uint> GetChildren(uint node) => tree.Children.AsSpan(tree.ChildStart[node], tree.ChildCount[node]);
    public int ChildCount(uint node) => tree.ChildCount[node];
    public long Weight(uint node) => tree.Weight[node];
    public bool IsContainer(uint node) => tree.IsDir[node];
    public ushort ColorKey(uint node) => tree.Key[node];
    public bool IsSortedDescending => true;
    public int DominantColorKey(uint container) => key;
}

/// <summary>Folder tints: the dominant-key walk, collapsed containers, the source override and the legend weights.</summary>
public class DominantKeyTests
{
    private static bool Optimized =>
        typeof(TreemapLayoutBuilder).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled != true;

    private static TreemapLayout Build(ArrayTree t, int w, int h, TreemapOptions o, bool sortedHint = true)
    {
        var src = t.Source(sortedHint);
        return new TreemapLayoutBuilder().Build(ref src, 0, w, h, o);
    }

    private static int RectOf(TreemapLayout l, uint node) =>
        Enumerable.Range(0, l.Count).Single(i => l[i].Node == node && l[i].Kind is TmKind.Leaf or TmKind.Container);

    [Fact]
    public void Walk_FollowsLargestChildChain_SortedUnsortedAndZeroWeights()
    {
        // d: [f (txt) 10, s: [h (exe) 40, g (dll) 60]] in insertion order, i.e. not sorted.
        var b = new TreeBuilder();
        uint d = b.Dir(TreeBuilder.Root);
        b.File(d, 10, key: 2);
        uint s = b.Dir(d);
        b.File(s, 40, key: 8);
        b.File(s, 60, key: 7);
        var unsorted = b.Build();
        var src = unsorted.Source(sortedHint: false);
        Assert.Equal(7, TreemapLayoutBuilder.FindDominantColorKey(ref src, d));
        Assert.Equal(7, TreemapLayoutBuilder.FindDominantColorKey(ref src, s));
        Assert.Equal(7, TreemapLayoutBuilder.FindDominantColorKey(ref src, TreeBuilder.Root));

        var sorted = b.Build(sort: true);
        var ss = sorted.Source(sortedHint: true);
        Assert.Equal(7, TreemapLayoutBuilder.FindDominantColorKey(ref ss, d));

        // A sorted hint is trusted (O(depth)): the first positive child is taken without reading its siblings.
        var wrongHint = unsorted.Source(sortedHint: true);
        Assert.Equal(2, TreemapLayoutBuilder.FindDominantColorKey(ref wrongHint, d));

        // A first child that is not positive makes even a hinted level scan; no positive child at all: no key.
        var z = new TreeBuilder();
        uint zd = z.Dir(TreeBuilder.Root);
        z.File(zd, 0, key: 3);
        z.File(zd, 5, key: 4);
        uint empty = z.Dir(TreeBuilder.Root);
        uint zeros = z.Dir(TreeBuilder.Root);
        z.File(zeros, 0, key: 9);
        var zt = z.Build();
        var zs = zt.Source(sortedHint: true);
        Assert.Equal(4, TreemapLayoutBuilder.FindDominantColorKey(ref zs, zd));
        Assert.Equal(TreemapLayoutBuilder.NoColorKey, TreemapLayoutBuilder.FindDominantColorKey(ref zs, empty));
        Assert.Equal(TreemapLayoutBuilder.NoColorKey, TreemapLayoutBuilder.FindDominantColorKey(ref zs, zeros));
    }

    [Fact]
    public void Walk_IsBoundedByMaxDepth()
    {
        // A chain of k nested directories below the root, a file at the bottom: the walk from the top directory reads one
        // level per directory, so up to DominantKeyMaxDepth directories reach the file and one more does not.
        foreach (int dirs in new[] { 1, TreemapLayoutBuilder.DominantKeyMaxDepth, TreemapLayoutBuilder.DominantKeyMaxDepth + 1, 200 })
        {
            var b = new TreeBuilder();
            uint top = b.Dir(TreeBuilder.Root);
            uint cur = top;
            for (int i = 1; i < dirs; i++) cur = b.Dir(cur);
            b.File(cur, 1234, key: 11);
            var t = b.Build();
            var src = t.Source();
            int expected = dirs <= TreemapLayoutBuilder.DominantKeyMaxDepth ? 11 : TreemapLayoutBuilder.NoColorKey;
            Assert.Equal(expected, TreemapLayoutBuilder.FindDominantColorKey(ref src, top));
        }
    }

    [Fact]
    public void CollapsedContainers_AreTinted_InLayoutAndRaster_LegendWeightsUnchanged()
    {
        // A file next to a folder of mostly key-7 files that is a 160 x 300 column: narrower than the (raised) nesting
        // minimum, so it is drawn as one folder tile. An empty folder weighs nothing and gets no tile.
        var b = new TreeBuilder();
        b.File(TreeBuilder.Root, 6000, key: 1);
        uint small = b.Dir(TreeBuilder.Root);
        b.File(small, 1600, key: 8);
        b.File(small, 2400, key: 7);
        uint empty = b.Dir(TreeBuilder.Root);
        b.File(empty, 0, key: 9);
        var tree = b.Build(sort: true);
        var flat = TreemapOptions.Default with { Shading = TreemapShading.Flat, NestedMinWidthPx = 200 };
        foreach (bool hint in new[] { true, false })
        {
            using var l = Build(tree, 400, 300, flat, hint);
            int i = RectOf(l, small);
            ref readonly TmRect r = ref l[i];
            Assert.Equal(TmKind.Leaf, r.Kind);
            Assert.True(r.IsFolder);
            Assert.True(r.HasDominantKey);
            Assert.Equal(7, r.ColorKey);

            // Only real files count for the legend: the tinted folder's 4000 is not credited to key 7.
            var weights = KeyWeights.FromLayout(l);
            Assert.Equal(new[] { new KeyWeight(1, 6000) }, weights);

            var colors = ColorMap.Create([new KeyWeight(1, 10), new KeyWeight(7, 5)]);
            uint tint = colors.GetFolderTint(7);
            Assert.NotEqual(colors.GetKeyColor(7), tint); // distinguishable from a real key-7 file
            Assert.NotEqual(colors.FolderLeaf, tint);
            Assert.Equal(tint, colors.GetTileColor(in r));
            var img = new RendererTests.Image(400, 300, 400);
            img.Render(new TreemapRenderer(), l, colors, flat);
            var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(r, 400, 300);
            Assert.Equal(tint, img.Pixel((x0 + x1) / 2, (y0 + y1) / 2));
        }

        // Tints off: the plain folder gray, no key.
        using var off = Build(tree, 400, 300, flat with { TintCollapsedFolders = false });
        ref readonly TmRect g = ref off[RectOf(off, small)];
        Assert.False(g.HasDominantKey);
        Assert.Equal(0, g.ColorKey);
        var c2 = ColorMap.Create([new KeyWeight(1, 1)]);
        Assert.Equal(c2.FolderLeaf, c2.GetTileColor(in g));
        Assert.NotEqual(flat.LayoutHash, (flat with { TintCollapsedFolders = false }).LayoutHash);
    }

    [Fact]
    public void LeavesOnly_AllChildrenCulled_FolderIsTinted()
    {
        var b = new TreeBuilder();
        uint d = b.Dir(TreeBuilder.Root);
        for (int i = 0; i < 1000; i++) b.File(d, 1, key: (ushort)(i < 700 ? 5 : 6));
        b.File(TreeBuilder.Root, 100_000, key: 1);
        var tree = b.Build(sort: true);
        using var l = Build(tree, 200, 100, new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly, MinTilePx = 3 });
        ref readonly TmRect r = ref l[RectOf(l, d)];
        Assert.True((r.Flags & TmRectFlags.CollapsedContainer) != 0);
        Assert.True(r.HasDominantKey);
        Assert.True(r.ColorKey is 5 or 6); // all children weigh 1: the walk takes the first one
    }

    [Fact]
    public void SourceOverride_IsUsed_NoColorKeyMeansGray()
    {
        var tree = ArrayTree.Generate(20_000, seed: 3);
        var o = TreemapOptions.Default;
        var over = new OverrideSource(tree, 4242);
        using var a = new TreemapLayoutBuilder().Build(ref over, 0, 800, 600, o);
        int collapsed = 0;
        foreach (ref readonly TmRect r in a.Rects)
        {
            if ((r.Flags & TmRectFlags.CollapsedContainer) == 0) continue;
            collapsed++;
            Assert.True(r.HasDominantKey);
            Assert.Equal(4242, r.ColorKey);
        }
        Assert.True(collapsed > 10, $"collapsed {collapsed}");

        var none = new OverrideSource(tree, TreemapLayoutBuilder.NoColorKey);
        using var n = new TreemapLayoutBuilder().Build(ref none, 0, 800, 600, o);
        foreach (ref readonly TmRect r in n.Rects)
            if ((r.Flags & TmRectFlags.CollapsedContainer) != 0) Assert.False(r.HasDominantKey);
    }

    [Fact]
    public void DefaultDominantKey_DoesNotAllocatePerContainer()
    {
        // The default interface member is a constant: the JIT inlines it and drops the struct receiver's box. A box per
        // collapsed container would show up here as tens of kilobytes per build.
        var tree = ArrayTree.Generate(100_000, seed: 8);
        var o = TreemapOptions.Default;
        var src = tree.Source();
        var builder = new TreemapLayoutBuilder { MaxDegreeOfParallelism = 1 };
        int collapsed = 0;
        for (int i = 0; i < 3; i++)
        {
            using var warm = builder.Build(ref src, 0, 1600, 1000, o);
            collapsed = 0;
            foreach (ref readonly TmRect r in warm.Rects)
                if ((r.Flags & TmRectFlags.DominantKey) != 0) collapsed++;
        }
        Assert.True(collapsed > 200, $"tinted {collapsed}"); // a 24-32 byte box each would be > 6 KB per build
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++) builder.Build(ref src, 0, 1600, 1000, o).Release();
        long perBuild = (GC.GetAllocatedBytesForCurrentThread() - before) / 10;
        if (!Optimized) return; // Debug: no inlining, so the box stays (tests still check behavior)
        Assert.True(perBuild < 4096, $"{perBuild} bytes per build for {collapsed} tinted folders");
    }
}

/// <summary>Header chains: merged headers, frames, hit targets and determinism.</summary>
public class HeaderChainTests(ITestOutputHelper output)
{
    private static readonly TreemapOptions Opt = new() { HeaderHeightPx = 16, PaddingPx = 3, MinTilePx = 3 };

    private static TreemapLayout Build(ArrayTree t, int w, int h, TreemapOptions o)
    {
        var src = t.Source();
        return new TreemapLayoutBuilder().Build(ref src, 0, w, h, o);
    }

    private static int RectOf(TreemapLayout l, uint node) =>
        Enumerable.Range(0, l.Count).Single(i => l[i].Node == node && l[i].Kind is TmKind.Leaf or TmKind.Container);

    /// <summary>root: [x 100, a: [b: [c: [5000, 3000]]]]: a â†’ b â†’ c is a strict single-child chain.</summary>
    private static (ArrayTree Tree, uint A, uint B, uint C) Chain()
    {
        var b = new TreeBuilder();
        b.File(TreeBuilder.Root, 100, key: 1);
        uint a = b.Dir(TreeBuilder.Root);
        uint bb = b.Dir(a);
        uint c = b.Dir(bb);
        b.File(c, 5000, key: 2);
        b.File(c, 3000, key: 3);
        return (b.Build(sort: true), a, bb, c);
    }

    [Fact]
    public void SingleChildChain_OneHeader_NoExtraFrames_HitTargetIsDeepest()
    {
        var (tree, a, b, c) = Chain();
        using var l = Build(tree, 1000, 800, Opt);
        LayoutTests.AssertTiling(l);
        int ia = RectOf(l, a), ib = RectOf(l, b), ic = RectOf(l, c);
        ref readonly TmRect ra = ref l[ia];
        ref readonly TmRect rb = ref l[ib];
        ref readonly TmRect rc = ref l[ic];
        Assert.Equal(16, ra.HeaderPx);
        Assert.False(ra.IsChained);
        foreach (var r in new[] { rb, rc })
        {
            Assert.Equal(TmKind.Container, r.Kind);
            Assert.True(r.IsChained);
            Assert.Equal(0, r.HeaderPx);
            Assert.Equal(0, r.PadPx); // an only child needs no frame of its own
        }
        ra.GetContent(out float x0, out float y0, out float x1, out float y1);
        Assert.Equal((x0, y0, x1, y1), (rb.X, rb.Y, rb.Right, rb.Bottom));
        Assert.Equal((x0, y0, x1, y1), (rc.X, rc.Y, rc.Right, rc.Bottom));
        Assert.Equal(ic, HitTester.ChainTail(l, ia));
        Assert.Equal(ic, HitTester.ChainTail(l, ib));
        Assert.Equal(ic, HitTester.ChainTail(l, ic));
        Assert.Equal(0, HitTester.ChainTail(l, 0)); // the root never chains (it has no header)

        // Rendered: the header strip and the frame are a's pixels; the header means c, the frame means a.
        using var pool = new TreemapFramePool(1);
        using var frame = pool.Rent(1000, 800);
        frame.SetLayout(l.Retain());
        new TreemapRenderer().Render(l, RendererTests.Colors(l), Opt, frame.Target);
        var (px0, py0, px1, py1) = TreemapRenderer.GetPixelBounds(ra, 1000, 800);
        int midX = (px0 + px1) / 2;
        Assert.Equal(ia, frame.HitTest(midX, py0 + 8));
        Assert.Equal(ic, HitTester.HitTestTarget(frame, midX, py0 + 8));
        Assert.Equal(ia, HitTester.HitTestTarget(frame, px0 + 1, (py0 + py1) / 2)); // left padding
        Assert.Equal(c, l[HitTester.HitTestTarget(frame, midX, py0 + 8)].Node);
        int fileHit = HitTester.HitTestTarget(frame, midX, (py0 + py1) / 2);
        Assert.Equal(ic, l[fileHit].Parent);

        // Merging off: three stacked headers, as before.
        using var plain = Build(tree, 1000, 800, Opt with { MergeHeaderChains = false });
        foreach (uint n in new[] { a, b, c })
        {
            ref readonly TmRect r = ref plain[RectOf(plain, n)];
            Assert.Equal(16, r.HeaderPx);
            Assert.False(r.IsChained);
        }
        Assert.NotEqual(Opt.LayoutHash, (Opt with { MergeHeaderChains = false }).LayoutHash);
    }

    [Theory]
    [InlineData(9950, 50, true)]   // the rest is a strip of ~4 px: merged, the sibling stays as a thin tile
    [InlineData(9000, 1000, false)] // the rest is ~60 px wide: a real sibling, both keep their headers
    public void NearlyOnlyChild_ChainsWhenTheRestIsThinnerThanAHeader(long dirWeight, long siblingWeight, bool chained)
    {
        var b = new TreeBuilder();
        b.File(TreeBuilder.Root, 30_000, key: 1);
        uint a = b.Dir(TreeBuilder.Root);
        uint d = b.Dir(a);
        b.File(d, dirWeight * 6 / 10, key: 2);
        b.File(d, dirWeight * 4 / 10, key: 3);
        uint sib = b.File(a, siblingWeight, key: 4);
        var tree = b.Build(sort: true);
        using var l = Build(tree, 1200, 600, Opt);
        LayoutTests.AssertTiling(l);
        ref readonly TmRect ra = ref l[RectOf(l, a)];
        ref readonly TmRect rd = ref l[RectOf(l, d)];
        Assert.Equal(16, ra.HeaderPx);
        Assert.Equal(chained, rd.IsChained);
        Assert.Equal(chained ? 0 : 16, rd.HeaderPx);
        Assert.True(rd.PadPx > 0); // a sibling shares the content: the chained child keeps its frame
        Assert.Contains(l.Rects.ToArray(), r => r.Node == sib); // and the sibling is still laid out
        Assert.Equal(chained ? RectOf(l, d) : RectOf(l, a), HitTester.ChainTail(l, RectOf(l, a)));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"a={ra.W:F1}x{ra.H:F1} d={rd.W:F1}x{rd.H:F1} chained={rd.IsChained}"));
    }

    [Fact]
    public void ChainMemberTooSmallToNest_IsAPlainTintedFolderLeaf()
    {
        // a is a 50 x 300 column: it nests (>= 48 wide) and has a header, but its content is only 44 px wide, so its only
        // child b (which would chain) is too narrow to nest and becomes a folder leaf.
        var b = new TreeBuilder();
        b.File(TreeBuilder.Root, 15_000, key: 1);
        uint a = b.Dir(TreeBuilder.Root);
        uint bb = b.Dir(a);
        b.File(bb, 700, key: 2);
        b.File(bb, 300, key: 3);
        var tree = b.Build(sort: true);
        using var l = Build(tree, 800, 300, Opt with { NestedMinWidthPx = 48 });
        ref readonly TmRect ra = ref l[RectOf(l, a)];
        ref readonly TmRect rb = ref l[RectOf(l, bb)];
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"a={ra.W:F1}x{ra.H:F1} b={rb.W:F1}x{rb.H:F1}"));
        Assert.Equal(TmKind.Container, ra.Kind);
        Assert.True(ra.HeaderPx > 0);
        Assert.Equal(TmKind.Leaf, rb.Kind);
        Assert.Equal(0, (int)(rb.Flags & TmRectFlags.ChainedHeader)); // cleared on collapse
        Assert.True(rb.HasDominantKey);
        Assert.Equal(2, rb.ColorKey);
        Assert.Equal(RectOf(l, a), HitTester.ChainTail(l, RectOf(l, a)));
    }

    [Fact]
    public void Chains_ParallelBuildEqualsSerial()
    {
        // 300 top-level folders, each a chain of 1-4 single-child folders over a few files, plus a generated tree.
        var b = new TreeBuilder();
        var rng = new Random(5);
        for (int i = 0; i < 300; i++)
        {
            uint d = b.Dir(TreeBuilder.Root);
            int depth = 1 + rng.Next(4);
            for (int k = 0; k < depth; k++) d = b.Dir(d);
            for (int f = 0; f < 3 + rng.Next(20); f++) b.File(d, 1 + rng.Next(100_000), (ushort)(1 + rng.Next(30)));
            if (rng.Next(3) == 0) b.File(b.Dir(TreeBuilder.Root), 1 + rng.Next(50), 9);
        }
        var trees = new[] { b.Build(sort: true), ArrayTree.Generate(150_000, seed: 23, sortChildren: false) };
        foreach (var tree in trees)
        {
            var src = tree.Source(sortedHint: false);
            var serial = new TreemapLayoutBuilder { MaxDegreeOfParallelism = 1 };
            // Parallel level expansion and parallel tint pass (normally from 1024 folder leaves on).
            var parallel = new TreemapLayoutBuilder { ParallelThreshold = 1, ParallelTintThreshold = 1 };
            using var s = serial.Build(ref src, 0, 2400, 1400, Opt);
            using var p = parallel.Build(ref src, 0, 2400, 1400, Opt);
            Assert.True(s.Rects.SequenceEqual(p.Rects), "parallel layout differs");
            LayoutTests.AssertTiling(p);
            int chained = s.Rects.ToArray().Count(r => r.IsChained);
            int tinted = s.Rects.ToArray().Count(r => r.Kind == TmKind.Leaf && r.HasDominantKey);
            output.WriteLine($"rects={s.Count} chained={chained} tinted={tinted}");
            Assert.True(tinted > 0, "no tinted folder leaves");
            if (tree == trees[0]) Assert.True(chained > 50, $"chained {chained}");
        }
    }
}

/// <summary>Large SmallItems tiles: textured, tinted, labeled with count and size by the UI.</summary>
public class SmallItemsTextureTests(ITestOutputHelper output)
{
    /// <summary>A big file and 22,000 tiny ones (20,000 of key 5 weighing 2, 2,000 of key 6 weighing 1).</summary>
    private static (ArrayTree Tree, uint[] Tiny) Scene()
    {
        var b = new TreeBuilder();
        b.File(TreeBuilder.Root, 200_000, key: 1);
        var tiny = new List<uint>();
        for (int i = 0; i < 2_000; i++) tiny.Add(b.File(TreeBuilder.Root, 1, key: 6));
        for (int i = 0; i < 20_000; i++) tiny.Add(b.File(TreeBuilder.Root, 2, key: 5));
        return (b.Build(), [.. tiny]);
    }

    private static TreemapLayout Build(ArrayTree t, int w, int h, TreemapOptions o, bool hint)
    {
        var src = t.Source(hint);
        return new TreemapLayoutBuilder().Build(ref src, 0, w, h, o);
    }

    private static int SmallRect(TreemapLayout l) => Enumerable.Range(0, l.Count).Single(i => l[i].Kind == TmKind.SmallItems);

    [Fact]
    public void LargeSmallItemsTile_IsTextured_AndTintedByItsLargestItems()
    {
        var (unsorted, _) = Scene();
        var sorted = Scene().Tree;
        sorted.SortChildren();
        foreach (var (tree, hint) in new[] { (sorted, true), (unsorted, false) })
        {
            using var l = Build(tree, 600, 400, TreemapOptions.Default, hint);
            ref readonly TmRect s = ref l[SmallRect(l)];
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"small items {s.W:F1}x{s.H:F1} count={s.ItemCount}"));
            Assert.Equal(22_000, s.ItemCount);
            Assert.True((s.Flags & TmRectFlags.Textured) != 0);
            Assert.True(s.HasDominantKey);
            Assert.Equal(5, s.ColorKey); // the 16 largest merged items are all key 5
            var colors = ColorMap.Create([new KeyWeight(1, 9), new KeyWeight(5, 4)]);
            Assert.Equal(colors.GetFolderTint(5), colors.GetTileColor(in s));
            Assert.Equal(new[] { new KeyWeight(1, 200_000) }, KeyWeights.FromLayout(l)); // not credited to key 5
        }

        // Without tints: textured but neutral. Without textures: the hatch, no key.
        using var neutral = Build(sorted, 600, 400, TreemapOptions.Default with { TintCollapsedFolders = false }, true);
        ref readonly TmRect n = ref neutral[SmallRect(neutral)];
        Assert.True((n.Flags & TmRectFlags.Textured) != 0);
        Assert.False(n.HasDominantKey);
        Assert.Equal(ColorMap.Create([]).SmallItemsTexture, ColorMap.Create([]).GetTileColor(in n));
        using var hatched = Build(sorted, 600, 400, TreemapOptions.Default with { TextureSmallItems = false }, true);
        Assert.Equal(TmRectFlags.None, hatched[SmallRect(hatched)].Flags);
    }

    [Fact]
    public void SmallOrThinSmallItemsTiles_KeepTheHatch()
    {
        // 400 tiny files beside a big one in 300x200: the SmallItems tile is ~15x15, well under 64x64 and 2 % of the view.
        var b = new TreeBuilder();
        b.File(TreeBuilder.Root, 1_000_000, key: 1);
        for (int i = 0; i < 400; i++) b.File(TreeBuilder.Root, 10, key: 2);
        var tree = b.Build(sort: true);
        using var l = Build(tree, 300, 200, TreemapOptions.Default, true);
        ref readonly TmRect s = ref l[SmallRect(l)];
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"small items {s.W:F1}x{s.H:F1}"));
        Assert.Equal(TmRectFlags.None, s.Flags & (TmRectFlags.Textured | TmRectFlags.DominantKey));
    }

    [Theory]
    [InlineData(TreemapShading.Cushion, 600, 400, 600)]
    [InlineData(TreemapShading.Cushion, 613, 401, 621)]
    [InlineData(TreemapShading.Flat, 613, 401, 613)]
    public void Texture_VectorEqualsScalar_IdsCoverTile_CellPattern(TreemapShading shading, int w, int h, int stride)
    {
        var tree = Scene().Tree;
        tree.SortChildren();
        var o = TreemapOptions.Default with { Shading = shading };
        using var l = Build(tree, w, h, o, true);
        var colors = ColorMap.Create([new KeyWeight(1, 9), new KeyWeight(5, 4)]);
        var scalar = new RendererTests.Image(w, h, stride);
        var vector = new RendererTests.Image(w, h, stride);
        scalar.Render(new TreemapRenderer { ForceScalar = true }, l, colors, o);
        vector.Render(new TreemapRenderer(), l, colors, o);
        Assert.Equal(scalar.Hash(), vector.Hash());

        int si = SmallRect(l);
        var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(l[si], w, h);
        var seen = new HashSet<uint>();
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                Assert.Equal((uint)si, vector.Id(x, y));
                seen.Add(vector.Pixel(x, y));
            }
        uint tint = colors.GetFolderTint(5);
        if (shading == TreemapShading.Flat)
        {
            // Every 8 px cell ends with one darker row and column.
            uint edge = ColorMap.Darken(tint, 0.78f);
            Assert.Equal(tint, vector.Pixel(x0 + 3, y0 + 3));
            Assert.Equal(edge, vector.Pixel(x0 + 7, y0 + 3));
            Assert.Equal(edge, vector.Pixel(x0 + 3, y0 + 15));
            Assert.Equal(tint, vector.Pixel(x0 + 8, y0 + 8));
        }
        else
        {
            // Cushioned cells: near the tile's middle (where its own surface is about flat) every cell is lit at its
            // top-left and in shade at its bottom-right. Toward the tile's lit edges the sum of normals can invert that.
            static int Lum(uint c) => (int)(((c >> 16) & 0xFF) + ((c >> 8) & 0xFF) + (c & 0xFF));
            int mx = x0 + ((x1 - x0) / 2 & ~7), my = y0 + ((y1 - y0) / 2 & ~7);
            for (int cy = my - 8; cy <= my + 8; cy += 8)
                for (int cx = mx - 8; cx <= mx + 8; cx += 8)
                    Assert.True(Lum(vector.Pixel(cx + 1, cy + 1)) > Lum(vector.Pixel(cx + 6, cy + 6)), $"cell at {cx},{cy}");
            Assert.True(seen.Count > 50, $"{seen.Count} distinct colors");
        }
    }
}
