using System.Globalization;
using DiskLens.Treemap;
using Xunit.Abstractions;

namespace DiskLens.Treemap.Tests;

/// <summary>
/// Randomized invariants of the polish features (folder tints, header chains, textured SmallItems) over trees with many
/// single-child and near-only-child chains, tiny files, empty and zero-weight folders, wrong sort hints, truncation and
/// depth caps: flags only where they belong, chain geometry, parallel == serial, pixel tiling and hit targets.
/// </summary>
public class PolishInvariantTests(ITestOutputHelper output)
{
    /// <summary>A tree with chains of 1-6 single-child folders, near-only children, tiny-file folders and empty ones.</summary>
    private static ArrayTree ChainyTree(Random rng, int tops)
    {
        var b = new TreeBuilder();
        for (int t = 0; t < tops; t++)
        {
            uint d = b.Dir(TreeBuilder.Root);
            int chain = rng.Next(0, 7);
            for (int k = 0; k < chain; k++)
            {
                // Sometimes a small sibling next to the chain's next folder: a near-only child (or a real sibling).
                if (rng.Next(3) == 0) b.File(d, 1 + rng.Next(rng.Next(2) == 0 ? 50 : 50_000), (ushort)(1 + rng.Next(12)));
                d = b.Dir(d);
            }
            switch (rng.Next(5))
            {
                case 0: // many tiny files: a SmallItems tile, large enough to be textured in big views
                    for (int f = 0; f < 200 + rng.Next(3000); f++) b.File(d, 1 + rng.Next(3), (ushort)(20 + rng.Next(4)));
                    b.File(d, 10_000 + rng.Next(100_000), 5);
                    break;
                case 1: // an empty folder and a zero-weight file beside real ones
                    b.Dir(d);
                    b.File(d, 0, 9);
                    goto default;
                case 2: // a subfolder of tiny folders (merged folders in SmallItems tint by their own dominant key)
                    for (int f = 0; f < 300; f++)
                    {
                        uint sub = b.Dir(d);
                        b.File(sub, 1 + rng.Next(2), (ushort)(30 + rng.Next(3)));
                    }
                    goto default;
                default:
                    for (int f = 0; f < 1 + rng.Next(40); f++) b.File(d, 1 + rng.Next(1_000_000), (ushort)(1 + rng.Next(40)));
                    break;
            }
        }
        b.File(TreeBuilder.Root, 1 + rng.Next(2_000_000), 1);
        return b.Build(sort: rng.Next(4) != 0);
    }

    private static TreemapOptions RandomOptions(Random rng) => new()
    {
        Layout = rng.Next(5) == 0 ? TreemapLayoutMode.LeavesOnly : TreemapLayoutMode.Nested,
        Shading = rng.Next(3) == 0 ? TreemapShading.Flat : TreemapShading.Cushion,
        ShowHeaders = rng.Next(6) != 0,
        HeaderHeightPx = 8 + rng.Next(14),
        PaddingPx = rng.Next(5),
        MinTilePx = 1 + rng.Next(4),
        NestedMinWidthPx = 16 + rng.Next(50),
        NestedMinHeightPx = 12 + rng.Next(30),
        MaxDepth = rng.Next(4) == 0 ? 1 + rng.Next(6) : 255,
        MaxRects = rng.Next(5) == 0 ? 50 + rng.Next(2000) : 1 << 20,
        FreeSpaceWeight = rng.Next(4) == 0 ? rng.Next(1, 5_000_000) : 0,
        TextureMinPx = 8 + rng.Next(80),
    };

    [Fact]
    public void RandomScenes_FlagsChainsTilingParallelAndHitTargets()
    {
        var rng = new Random(20261119);
        int scenes = 0, chained = 0, tinted = 0, textured = 0, truncated = 0;
        for (int iter = 0; iter < 96; iter++)
        {
            var tree = iter % 8 == 7 ? ArrayTree.Generate(40_000, seed: iter, sortChildren: iter % 16 != 15) : ChainyTree(rng, 1 + rng.Next(30));
            bool hint = rng.Next(3) != 0; // sometimes a wrong hint on an unsorted tree
            var o = RandomOptions(rng);
            int w = 40 + rng.Next(1000), h = 30 + rng.Next(700);
            var src = tree.Source(hint);
            using var s = new TreemapLayoutBuilder { MaxDegreeOfParallelism = 1 }.Build(ref src, 0, w, h, o);
            using var p = new TreemapLayoutBuilder { ParallelThreshold = 1, ParallelTintThreshold = 1 }.Build(ref src, 0, w, h, o);
            string ctx = string.Create(CultureInfo.InvariantCulture, $"iter {iter} {w}x{h} hint={hint} {o}");
            Assert.True(s.Rects.SequenceEqual(p.Rects), "parallel layout differs: " + ctx);
            LayoutTests.AssertTiling(s);
            if (s.IsTruncated) truncated++;

            bool merge = o.MergeHeaderChains && o.Layout == TreemapLayoutMode.Nested && o.ShowHeaders && o.HeaderHeightPx > 0;
            for (int i = 0; i < s.Count; i++)
            {
                ref readonly TmRect r = ref s[i];
                string at = string.Create(CultureInfo.InvariantCulture, $"rect {i} ({r.Kind}, flags {r.Flags}) in {ctx}");
                if ((r.Flags & TmRectFlags.ChainedHeader) != 0)
                {
                    chained++;
                    Assert.True(merge, at);
                    Assert.Equal(TmKind.Container, r.Kind); // cleared when the member collapses
                    Assert.Equal(0, r.HeaderPx);
                    ref readonly TmRect parent = ref s[r.Parent];
                    Assert.Equal(i, parent.FirstChild);
                    Assert.True(parent.HeaderPx > 0 || parent.IsChained, at);
                    parent.GetContent(out float cx0, out float cy0, out float cx1, out float cy1);
                    if (parent.ItemCount == 1)
                    {
                        Assert.Equal(0, r.PadPx);
                        Assert.Equal((cx0, cy0, cx1, cy1), (r.X, r.Y, r.Right, r.Bottom));
                    }
                    else
                    {
                        float rest = r.X == cx0 && r.Right == cx1 ? (cy1 - cy0) - (r.Bottom - r.Y) : (cx1 - cx0) - (r.Right - r.X);
                        Assert.True(rest < o.HeaderHeightPx, at);
                    }
                }
                if ((r.Flags & TmRectFlags.Textured) != 0)
                {
                    textured++;
                    Assert.Equal(TmKind.SmallItems, r.Kind);
                }
                if (r.HasDominantKey)
                {
                    bool folderLeaf = r.Kind == TmKind.Leaf && (r.Flags & TmRectFlags.CollapsedContainer) != 0;
                    bool texturedTile = r.Kind == TmKind.SmallItems && (r.Flags & TmRectFlags.Textured) != 0;
                    Assert.True(folderLeaf || texturedTile, at);
                    if (folderLeaf)
                    {
                        tinted++;
                        Assert.Equal(TreemapLayoutBuilder.FindDominantColorKey(ref src, r.Node), r.ColorKey);
                    }
                }
                else if ((r.Flags & TmRectFlags.CollapsedContainer) != 0)
                {
                    Assert.Equal(TreemapLayoutBuilder.NoColorKey, TreemapLayoutBuilder.FindDominantColorKey(ref src, r.Node));
                }
            }
            CheckPixels(s, o, w, h, ctx);
            scenes++;
        }
        output.WriteLine($"scenes={scenes} chained={chained} tinted={tinted} textured={textured} truncated={truncated}");
        Assert.True(chained > 100 && tinted > 100 && textured > 5, "the random scenes do not exercise the features");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(50)]
    [InlineData(63)]
    public void TinyMaxRects_BuildsTruncated_DoesNotThrow(int maxRects)
    {
        // The capacity estimate clamped to [64, MaxRects], which threw ArgumentException for MaxRects < 64.
        var tree = ArrayTree.Generate(5_000, seed: 4);
        var src = tree.Source();
        using var l = new TreemapLayoutBuilder().Build(ref src, 0, 800, 600, TreemapOptions.Default with { MaxRects = maxRects });
        Assert.InRange(l.Count, 1, maxRects);
        Assert.True(l.IsTruncated);
    }

    /// <summary>Vector == scalar, every pixel owned by a valid rect, frames own exactly bounds minus content, hit targets.</summary>
    private static void CheckPixels(TreemapLayout l, TreemapOptions o, int w, int h, string ctx)
    {
        var colors = ColorMap.Create(KeyWeights.FromLayout(l), k => (ColorCategory)(k % 9));
        int stride = w + 3;
        var scalar = new RendererTests.Image(w, h, stride);
        var vector = new RendererTests.Image(w, h, stride);
        Array.Fill(vector.Ids, TreemapRenderer.NoRect);
        scalar.Render(new TreemapRenderer { ForceScalar = true }, l, colors, o);
        vector.Render(new TreemapRenderer(), l, colors, o);
        Assert.True(scalar.Hash() == vector.Hash(), "vector raster differs: " + ctx);
        var counts = new long[l.Count];
        using var pool = new TreemapFramePool(1);
        using var frame = pool.Rent(w, h);
        frame.SetLayout(l.Retain());
        new TreemapRenderer().Render(l, colors, o, frame.Target);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                uint id = vector.Id(x, y);
                Assert.True(id < (uint)l.Count, $"pixel {x},{y} has no rect: {ctx}");
                counts[id]++;
                int target = HitTester.HitTestTarget(frame, x, y);
                ref readonly TmRect r = ref l[(int)id];
                bool header = r.Kind == TmKind.Container && r.HeaderPx != 0 && y < TreemapRenderer.PixelEdge(r.Y + r.HeaderPx, h);
                Assert.Equal(header ? HitTester.ChainTail(l, (int)id) : (int)id, target);
            }
        for (int i = 0; i < l.Count; i++)
        {
            ref readonly TmRect r = ref l[i];
            var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(r, w, h);
            long bounds = (long)Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0);
            if (r.Kind != TmKind.Container)
            {
                Assert.Equal(bounds, counts[i]);
                continue;
            }
            r.GetContent(out float fx0, out float fy0, out float fx1, out float fy1);
            int cx0 = TreemapRenderer.PixelEdge(fx0, w), cx1 = TreemapRenderer.PixelEdge(fx1, w);
            int cy0 = TreemapRenderer.PixelEdge(fy0, h), cy1 = TreemapRenderer.PixelEdge(fy1, h);
            long content = (long)Math.Max(0, cx1 - cx0) * Math.Max(0, cy1 - cy0);
            Assert.Equal(bounds - content, counts[i]);
        }
    }
}
