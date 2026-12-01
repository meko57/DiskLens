using DiskLens.Treemap;

namespace DiskLens.Treemap.Tests;

public class LayoutTests
{
    private static readonly TreemapOptions LeavesNoCull = new() { Layout = TreemapLayoutMode.LeavesOnly, MinTilePx = 0 };

    private static TreemapLayout Build(ArrayTree t, int w, int h, TreemapOptions o, bool sortedHint = true, uint root = 0)
    {
        var src = t.Source(sortedHint);
        return new TreemapLayoutBuilder().Build(ref src, root, w, h, o);
    }

    private static int[] ChildrenOf(TreemapLayout l, int i)
    {
        TmRect r = l[i];
        return r.Kind != TmKind.Container ? [] : Enumerable.Range(r.FirstChild, r.ItemCount).ToArray();
    }

    private static void AssertRel(double expected, double actual, double rel = 1e-4) =>
        Assert.True(Math.Abs(actual - expected) <= rel * Math.Abs(expected), $"expected {expected}, got {actual}");

    /// <summary>Children inside the parent's content, no sibling overlaps, siblings tile the content.</summary>
    internal static void AssertTiling(TreemapLayout l, double eps = 1e-3)
    {
        for (int i = 0; i < l.Count; i++)
        {
            ref readonly TmRect p = ref l[i];
            if (p.Kind != TmKind.Container) continue;
            Assert.True(p.ItemCount > 0, "expanded container without children");
            p.GetContent(out float cx0, out float cy0, out float cx1, out float cy1);
            double contentArea = ((double)cx1 - cx0) * ((double)cy1 - cy0);
            double sum = 0;
            var kids = ChildrenOf(l, i).ToArray();
            foreach (int c in kids)
            {
                ref readonly TmRect r = ref l[c];
                Assert.Equal(i, r.Parent);
                Assert.Equal(p.Depth + 1, r.Depth);
                Assert.True(r.X >= cx0 - eps && r.Right <= cx1 + eps && r.Y >= cy0 - eps && r.Bottom <= cy1 + eps,
                    $"rect {c} outside parent {i} content");
                Assert.True(r.Right >= r.X && r.Bottom >= r.Y);
                sum += (double)r.W * r.H;
            }
            Assert.True(Math.Abs(sum - contentArea) <= 1e-4 * contentArea + 1e-3, $"children of {i} do not tile the content ({sum} vs {contentArea})");
            if (kids.Length <= 400)
            {
                for (int a = 0; a < kids.Length; a++)
                    for (int b = a + 1; b < kids.Length; b++)
                    {
                        ref readonly TmRect ra = ref l[kids[a]];
                        ref readonly TmRect rb = ref l[kids[b]];
                        double ox = Math.Min(ra.Right, rb.Right) - Math.Max(ra.X, rb.X);
                        double oy = Math.Min(ra.Bottom, rb.Bottom) - Math.Max(ra.Y, rb.Y);
                        Assert.False(ox > eps && oy > eps, $"rects {kids[a]} and {kids[b]} overlap");
                    }
            }
        }
    }

    [Fact]
    public void Squarified_AreasProportional_NoOverlap_BoundedAspect()
    {
        var rng = new Random(7);
        long[] weights = Enumerable.Range(0, 300).Select(_ => (long)rng.Next(1, 1001)).ToArray();
        var tree = TreeBuilder.Flat(weights);
        tree.SortChildren();
        using var l = Build(tree, 1200, 800, LeavesNoCull);
        Assert.Equal(301, l.Count);
        AssertTiling(l);
        double total = weights.Sum(), area = 1200.0 * 800.0;
        double worst = 0, aspectSum = 0;
        for (int i = 1; i < l.Count; i++)
        {
            ref readonly TmRect r = ref l[i];
            Assert.Equal(TmKind.Leaf, r.Kind);
            double expected = tree.Weight[r.Node] / total * area;
            double actual = (double)r.W * r.H;
            Assert.True(Math.Abs(actual - expected) <= 1e-3 * expected, $"area of node {r.Node}: {actual} vs {expected}");
            Assert.Equal(tree.Weight[r.Node], r.Weight);
            double ar = Math.Max(r.W / r.H, r.H / r.W);
            worst = Math.Max(worst, ar);
            aspectSum += ar;
        }
        Assert.True(worst <= 8, $"worst aspect ratio {worst}");
        Assert.True(aspectSum / 300 <= 2, $"mean aspect ratio {aspectSum / 300}");
        // Descending order is preserved in emission order.
        for (int i = 2; i < l.Count; i++) Assert.True(l[i - 1].Weight >= l[i].Weight);
    }

    [Fact]
    public void UnsortedSource_GivesSameLayoutAsSorted_WithAndWithoutHint()
    {
        var rng = new Random(11);
        long[] distinct = Enumerable.Range(1, 200).Select(i => (long)i * 37 + rng.Next(0, 30)).Distinct().ToArray();
        long[] shuffled = distinct.OrderBy(_ => rng.Next()).ToArray();
        var sortedTree = TreeBuilder.Flat(shuffled);
        sortedTree.SortChildren();
        var unsortedTree = TreeBuilder.Flat(shuffled);
        var o = new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly, MinTilePx = 3 };
        using var a = Build(sortedTree, 640, 480, o, sortedHint: true);
        using var b = Build(unsortedTree, 640, 480, o, sortedHint: false);
        using var c = Build(unsortedTree, 640, 480, o, sortedHint: true); // wrong hint: verified and sorted
        Assert.Equal(a.Count, b.Count);
        Assert.Equal(a.Count, c.Count);
        for (int i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].Node, b[i].Node);
            Assert.Equal(a[i].Node, c[i].Node);
            Assert.Equal(a[i].X, b[i].X);
            Assert.Equal(a[i].Bottom, b[i].Bottom);
            Assert.Equal(a[i].Right, c[i].Right);
            Assert.Equal(a[i].Kind, b[i].Kind);
        }
    }

    [Fact]
    public void ZeroAndNegativeWeights_AreIgnored()
    {
        var tree = TreeBuilder.Flat(5, 0, -3, 10, 0, 2);
        using var l = Build(tree, 170, 100, LeavesNoCull, sortedHint: false);
        Assert.Equal(4, l.Count);
        var nodes = Enumerable.Range(1, 3).Select(i => l[i].Node).ToArray();
        Assert.Equal(new uint[] { 4, 1, 6 }, nodes); // weights 10, 5, 2
        AssertTiling(l);
        double area = 170.0 * 100.0;
        AssertRel(10.0 / 17 * area, (double)l[1].W * l[1].H);
        AssertRel(2.0 / 17 * area, (double)l[3].W * l[3].H);
        Assert.Equal(17, l.TotalWeight);
    }

    [Fact]
    public void SingleChild_FillsContentExactly()
    {
        var b = new TreeBuilder();
        uint d = b.Dir(TreeBuilder.Root);
        b.File(d, 42);
        var tree = b.Build();
        using var l = Build(tree, 300, 200, new TreemapOptions { HeaderHeightPx = 16, PaddingPx = 3 });
        Assert.Equal(3, l.Count);
        Assert.Equal(TmKind.Container, l[0].Kind);
        Assert.Equal(0, l[1].X);
        Assert.Equal(300, l[1].Right);
        Assert.Equal(200, l[1].Bottom);
        Assert.Equal(TmKind.Container, l[1].Kind);
        l[1].GetContent(out float x0, out float y0, out float x1, out float y1);
        Assert.Equal((3f, 16f, 297f, 197f), (x0, y0, x1, y1));
        Assert.Equal((x0, y0, x1, y1), (l[2].X, l[2].Y, l[2].Right, l[2].Bottom));
    }

    [Fact]
    public void SmallChildren_MergeIntoOneSmallItemsTile_PlacedLast()
    {
        // 100x100 = 10000 pxÂ², total 1755 -> weight 1 is 5.7 pxÂ² < 3Â² = 9 -> culled.
        long[] weights = [1, 1000, 1, 500, 1, 250, 1, 1];
        foreach (bool sorted in new[] { true, false })
        {
            var tree = TreeBuilder.Flat(weights);
            if (sorted) tree.SortChildren();
            using var l = Build(tree, 100, 100, new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly, MinTilePx = 3 }, sorted);
            Assert.Equal(5, l.Count);
            Assert.Equal(4, l[0].ItemCount);
            Assert.Equal(new long[] { 1000, 500, 250 }, new[] { l[1].Weight, l[2].Weight, l[3].Weight });
            ref readonly TmRect s = ref l[4];
            Assert.Equal(TmKind.SmallItems, s.Kind);
            Assert.Equal(0u, s.Node); // the parent
            Assert.Equal(5, s.ItemCount);
            Assert.Equal(5, s.Weight);
            AssertRel(5.0 / 1755 * 10000, (double)s.W * s.H);
            for (int i = 1; i <= 3; i++) Assert.True(l[i].W * l[i].H >= 9);
            AssertTiling(l);
        }
    }

    [Fact]
    public void AllChildrenCulled_ContainerBecomesFolderLeaf()
    {
        var b = new TreeBuilder();
        uint d = b.Dir(TreeBuilder.Root);
        for (int i = 0; i < 1000; i++) b.File(d, 1);
        b.File(TreeBuilder.Root, 100_000);
        var tree = b.Build(sort: true);
        using var l = Build(tree, 200, 100, new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly, MinTilePx = 3 });
        int dirRect = Enumerable.Range(0, l.Count).Single(i => l[i].Node == d);
        Assert.Equal(TmKind.Leaf, l[dirRect].Kind);
        Assert.True(l[dirRect].IsFolder);
        Assert.Equal(TmRectFlags.CollapsedContainer, l[dirRect].Flags & TmRectFlags.CollapsedContainer);
    }

    [Fact]
    public void Nested_HeaderAndPaddingGeometry_PerDepth()
    {
        var b = new TreeBuilder();
        uint a = b.Dir(TreeBuilder.Root);
        uint a1 = b.Dir(a);
        uint a2 = b.Dir(a1);
        uint a3 = b.Dir(a2);
        b.File(a3, 5000);
        b.File(a3, 3000);
        b.File(a2, 2000);
        b.File(a1, 1000);
        b.File(TreeBuilder.Root, 100);
        var tree = b.Build(sort: true);
        // a1 is a's only child: a header chain. Chain merging has its own tests (HeaderChainTests); this one checks the
        // plain per-depth frame of every level, so it turns merging off.
        var o = new TreemapOptions { HeaderHeightPx = 16, PaddingPx = 3, MinTilePx = 3, MergeHeaderChains = false };
        using var l = Build(tree, 1000, 800, o);
        AssertTiling(l);
        var byNode = Enumerable.Range(0, l.Count).Where(i => l[i].Kind != TmKind.SmallItems).ToDictionary(i => l[i].Node);
        Assert.Equal((0, 0), ((int)l[0].PadPx, (int)l[0].HeaderPx)); // root: no frame
        int[] expectedPad = [0, 3, 2, 2, 1];
        foreach (uint dn in new[] { a, a1, a2, a3 })
        {
            ref readonly TmRect r = ref l[byNode[dn]];
            Assert.Equal(TmKind.Container, r.Kind);
            Assert.Equal(expectedPad[r.Depth], r.PadPx);
            Assert.Equal(16, r.HeaderPx);
            r.GetContent(out float x0, out float y0, out float x1, out float y1);
            Assert.Equal(r.X + r.PadPx, x0);
            Assert.Equal(r.Y + 16, y0);
            Assert.Equal(r.Right - r.PadPx, x1);
            Assert.Equal(r.Bottom - r.PadPx, y1);
        }
        // Children of a3 share its content area in proportion 5:3.
        ref readonly TmRect c3 = ref l[byNode[a3]];
        c3.GetContent(out float q0, out float q1, out float q2, out float q3);
        double content = ((double)q2 - q0) * ((double)q3 - q1);
        ref readonly TmRect big = ref l[c3.FirstChild];
        Assert.Equal(5000, big.Weight);
        AssertRel(content * 5 / 8, (double)big.W * big.H);
    }

    [Fact]
    public void Nested_NoHeaderWhenContainerTooShort_PaddingOnly()
    {
        var b = new TreeBuilder();
        uint a = b.Dir(TreeBuilder.Root);
        b.File(a, 10);
        b.File(a, 10);
        var tree = b.Build(sort: true);
        // 40 px tall < 3 * 16: padding but no header.
        using var l = Build(tree, 300, 40, new TreemapOptions { HeaderHeightPx = 16, PaddingPx = 3, MinTilePx = 3 });
        Assert.Equal(TmKind.Container, l[1].Kind);
        Assert.Equal(0, l[1].HeaderPx);
        Assert.Equal(3, l[1].PadPx);
        l[1].GetContent(out _, out float y0, out _, out float y1);
        Assert.Equal((3f, 37f), (y0, y1));
        AssertTiling(l);
    }

    [Fact]
    public void Nested_LazyDepth_SmallContainersDrawnAsFolderLeaves()
    {
        var tree = ArrayTree.Generate(20_000, seed: 3);
        var o = new TreemapOptions { NestedMinWidthPx = 40, NestedMinHeightPx = 24 };
        using var l = Build(tree, 800, 600, o);
        AssertTiling(l);
        int collapsedSmall = 0;
        for (int i = 1; i < l.Count; i++)
        {
            ref readonly TmRect r = ref l[i];
            if (r.Kind == TmKind.Container)
            {
                Assert.True(r.W >= 40 && r.H >= 24, $"nested container {i} is {r.W}x{r.H}");
                Assert.True(r.PadPx >= 1);
            }
            if ((r.Flags & TmRectFlags.CollapsedContainer) != 0)
            {
                Assert.Equal(TmKind.Leaf, r.Kind);
                Assert.Equal(-1, r.FirstChild);
                if (r.W < 40 || r.H < 24) collapsedSmall++;
            }
            if (r.Kind == TmKind.Leaf && tree.IsDir[r.Node]) Assert.True(r.IsFolder);
        }
        Assert.True(collapsedSmall > 0);

        // A viewport smaller than the nesting threshold never nests below the root.
        using var tiny = Build(tree, 39, 300, o);
        for (int i = 1; i < tiny.Count; i++) Assert.NotEqual(TmKind.Container, tiny[i].Kind);
    }

    [Fact]
    public void LeavesOnly_NoFrames_ChildrenTileContainers()
    {
        var tree = ArrayTree.Generate(20_000, seed: 5);
        using var l = Build(tree, 800, 600, new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly });
        AssertTiling(l);
        int maxDepth = 0;
        for (int i = 0; i < l.Count; i++)
        {
            Assert.Equal(0, l[i].PadPx);
            Assert.Equal(0, l[i].HeaderPx);
            maxDepth = Math.Max(maxDepth, l[i].Depth);
        }
        Assert.True(maxDepth >= 4, $"depth {maxDepth}");
    }

    [Fact]
    public void MaxDepth_CapsNesting()
    {
        var tree = ArrayTree.Generate(20_000, seed: 9);
        using var l = Build(tree, 1000, 800, new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly, MaxDepth = 2 });
        AssertTiling(l);
        for (int i = 0; i < l.Count; i++)
        {
            ref readonly TmRect r = ref l[i];
            Assert.True(r.Depth <= 2);
            if (r.Depth == 2) Assert.NotEqual(TmKind.Container, r.Kind);
        }
        Assert.Contains(l.Rects.ToArray(), r => r.Depth == 2 && (r.Flags & TmRectFlags.CollapsedContainer) != 0);
    }

    [Theory]
    [InlineData(TreemapLayoutMode.LeavesOnly, 1 << 20)]
    [InlineData(TreemapLayoutMode.Nested, 1 << 20)]
    [InlineData(TreemapLayoutMode.LeavesOnly, 3000)] // truncation decided in the same BFS order
    public void ParallelBuild_IsIdenticalToSerialBuild(TreemapLayoutMode mode, int maxRects)
    {
        var tree = ArrayTree.Generate(200_000, seed: 17, sortChildren: false);
        var o = new TreemapOptions { Layout = mode, MaxRects = maxRects };
        var src = tree.Source(sortedHint: false);
        var serial = new TreemapLayoutBuilder { MaxDegreeOfParallelism = 1 };
        var parallel = new TreemapLayoutBuilder { ParallelThreshold = 1 };
        using var a = serial.Build(ref src, 0, 1600, 1000, o);
        using var b = parallel.Build(ref src, 0, 1600, 1000, o);
        Assert.Equal(a.Count, b.Count);
        Assert.Equal(a.IsTruncated, b.IsTruncated);
        Assert.Equal(serial.LastVisitedChildren, parallel.LastVisitedChildren);
        Assert.True(a.Rects.SequenceEqual(b.Rects), "parallel layout differs");
        AssertTiling(b);
        // Builders are reusable: a second parallel build gives the same result again.
        using var c = parallel.Build(ref src, 0, 1600, 1000, o);
        Assert.True(a.Rects.SequenceEqual(c.Rects));
    }

    [Fact]
    public void MaxRects_BoundsTheRectCount()
    {
        var tree = ArrayTree.Generate(20_000, seed: 2);
        using var l = Build(tree, 1000, 800, new TreemapOptions { MaxRects = 200 });
        Assert.True(l.Count <= 200);
        Assert.True(l.IsTruncated);
        AssertTiling(l);
    }

    [Fact]
    public void FreeSpace_PseudoTileAtRootLevel()
    {
        var tree = TreeBuilder.Flat(600, 300);
        tree.SortChildren();
        var o = new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly, FreeSpaceWeight = 100 };
        using var l = Build(tree, 400, 250, o);
        Assert.Equal(1000, l.TotalWeight);
        Assert.Equal(4, l.Count);
        ref readonly TmRect f = ref l[3];
        Assert.Equal(TmKind.FreeSpace, f.Kind);
        Assert.Equal(TmRect.NoNode, f.Node);
        Assert.Equal(100, f.Weight);
        AssertRel(0.1 * 400 * 250, (double)f.W * f.H);
        AssertTiling(l);
        Assert.False(l.TryGetRect(TmRect.NoNode, out _));

        // Free space larger than every child sorts first.
        using var l2 = Build(tree, 400, 250, o with { FreeSpaceWeight = 5000 });
        Assert.Equal(TmKind.FreeSpace, l2[1].Kind);
    }

    [Fact]
    public void FileRoot_IsSingleLeaf_And_EmptyDir_IsFolderLeaf()
    {
        var tree = TreeBuilder.Flat(10, 20);
        using var file = Build(tree, 100, 100, TreemapOptions.Default, root: 1);
        Assert.Equal(1, file.Count);
        Assert.Equal(TmKind.Leaf, file[0].Kind);
        Assert.Equal(tree.Key[1], file[0].ColorKey);

        var b = new TreeBuilder();
        b.Dir(TreeBuilder.Root);
        using var empty = Build(b.Build(), 100, 100, TreemapOptions.Default, root: 1);
        Assert.Equal(1, empty.Count);
        Assert.True(empty[0].IsFolder);
        Assert.Equal(TmKind.Leaf, empty[0].Kind);
    }

    [Fact]
    public void CushionCoefficients_AccumulatePerLevel()
    {
        var b = new TreeBuilder();
        uint d = b.Dir(TreeBuilder.Root);
        b.File(d, 1);
        var tree = b.Build();
        var o = new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly, CushionHeight = 0.5f, CushionFalloff = 0.5f };
        using var l = Build(tree, 100, 50, o);
        // Three nested rects with identical geometry [0,100) x [0,50): h = 0.5, 0.25, 0.125.
        double hs = 0.5 + 0.25 + 0.125;
        Assert.Equal(4 * hs * 100 / 100, l[2].S1x, 4);
        Assert.Equal(-4 * hs / 100, l[2].S2x, 6);
        Assert.Equal(4 * hs * 50 / 50, l[2].S1y, 4);
        Assert.Equal(-4 * hs / 50, l[2].S2y, 6);
        // The surface peaks in the middle: dz/dx = 2*S2x*x + S1x = 0 at x = 50.
        Assert.Equal(0, 2 * l[2].S2x * 50 + l[2].S1x, 4);
    }

    [Fact]
    public void Build_ObservesCancellation()
    {
        var tree = ArrayTree.Generate(20_000, seed: 4);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var src = tree.Source();
        Assert.ThrowsAny<OperationCanceledException>(() => new TreemapLayoutBuilder().Build(ref src, 0, 800, 600, TreemapOptions.Default, cts.Token));
    }

    [Fact]
    public void NodeToRect_And_FindRect_UseNearestAncestorOrSmallItems()
    {
        var b = new TreeBuilder();
        uint big = b.Dir(TreeBuilder.Root);
        uint deep = b.Dir(big);
        uint deepFile = b.File(deep, 1);
        for (int i = 0; i < 50; i++) b.File(big, 10_000);
        uint culled = b.File(big, 1);
        var tree = b.Build(sort: true);
        using var l = Build(tree, 400, 300, new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly, MinTilePx = 3 });
        Assert.True(l.TryGetRect(big, out int bigRect));
        Assert.Equal(TmKind.Container, l[bigRect].Kind);
        Assert.False(l.TryGetRect(culled, out _));
        int found = HitTester.FindRect(l, culled, tree.ParentOf);
        Assert.Equal(TmKind.SmallItems, l[found].Kind);
        Assert.Equal(bigRect, l[found].Parent);
        Assert.Equal(found, HitTester.FindRect(l, deepFile, tree.ParentOf));
        Assert.Equal(0, HitTester.FindRect(l, 0, tree.ParentOf));
        Assert.Equal(HitTester.None, HitTester.FindRect(l, 9999, _ => TmRect.NoNode));
    }
}
