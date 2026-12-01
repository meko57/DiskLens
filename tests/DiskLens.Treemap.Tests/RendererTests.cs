using System.Globalization;
using DiskLens.Treemap;
using Xunit.Abstractions;

namespace DiskLens.Treemap.Tests;

public class RendererTests(ITestOutputHelper output)
{
    internal static ColorMap Colors(TreemapLayout l, TreemapTheme theme = TreemapTheme.Light) =>
        ColorMap.Create(KeyWeights.FromLayout(l), k => (ColorCategory)(k % 9), theme);

    internal sealed class Image(int width, int height, int stride)
    {
        public readonly int Width = width, Height = height, Stride = stride;
        public readonly uint[] Pixels = new uint[stride * height];
        public readonly uint[] Ids = new uint[stride * height];

        public void Render(TreemapRenderer r, TreemapLayout l, ColorMap c, TreemapOptions o) =>
            r.Render(l, c, o, Pixels, Ids, Width, Height, Stride);

        public uint Pixel(int x, int y) => Pixels[y * Stride + x];
        public uint Id(int x, int y) => Ids[y * Stride + x];

        public ulong Hash()
        {
            ulong h = 14695981039346656037UL;
            for (int y = 0; y < Height; y++)
            {
                h = Fnv.Hash(Pixels.AsSpan(y * Stride, Width), h);
                h = Fnv.Hash(Ids.AsSpan(y * Stride, Width), h);
            }
            return h;
        }
    }

    private static TreemapLayout Layout(ArrayTree t, int w, int h, TreemapOptions o)
    {
        var src = t.Source();
        return new TreemapLayoutBuilder().Build(ref src, 0, w, h, o);
    }

    public static TheoryData<int, int, int, bool, bool> Scenes => new()
    {
        { 1, 317, 211, true, true },
        { 2, 640, 480, true, false },
        { 3, 1000, 37, false, true },
        { 4, 333, 333, false, false },
        { 5, 1920, 300, true, true },
    };

    [Theory]
    [MemberData(nameof(Scenes))]
    public void VectorPath_EqualsScalarPath_WithinOnePerChannel(int seed, int w, int h, bool cushion, bool nested)
    {
        var tree = ArrayTree.Generate(30_000, seed);
        var o = new TreemapOptions
        {
            Shading = cushion ? TreemapShading.Cushion : TreemapShading.Flat,
            Layout = nested ? TreemapLayoutMode.Nested : TreemapLayoutMode.LeavesOnly,
        };
        using var l = Layout(tree, w, h, o);
        var colors = Colors(l);
        int stride = w + (seed % 3) * 5; // exercise row padding and stride == width
        var scalar = new Image(w, h, stride);
        var vector = new Image(w, h, stride);
        scalar.Render(new TreemapRenderer { ForceScalar = true }, l, colors, o);
        var vr = new TreemapRenderer();
        vector.Render(vr, l, colors, o);
        int maxDiff = 0, differing = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                Assert.Equal(scalar.Id(x, y), vector.Id(x, y));
                uint a = scalar.Pixel(x, y), b = vector.Pixel(x, y);
                if (a == b) continue;
                differing++;
                for (int s = 0; s < 32; s += 8)
                    maxDiff = Math.Max(maxDiff, Math.Abs((int)((a >> s) & 0xFF) - (int)((b >> s) & 0xFF)));
            }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"vector={vr.UsesVectorPath} rects={l.Count} draws={vr.LastDrawCount} differing={differing} maxDiff={maxDiff}"));
        Assert.True(maxDiff <= 1, $"max channel difference {maxDiff}");
    }

    [Theory]
    [InlineData(TreemapShading.Cushion, TreemapLayoutMode.Nested)]
    [InlineData(TreemapShading.Flat, TreemapLayoutMode.LeavesOnly)]
    public void IdBuffer_TilesImageExactly(TreemapShading shading, TreemapLayoutMode mode)
    {
        var tree = ArrayTree.Generate(30_000, seed: 21);
        var o = new TreemapOptions { Shading = shading, Layout = mode };
        const int W = 701, H = 433;
        using var l = Layout(tree, W, H, o);
        var img = new Image(W, H, W);
        Array.Fill(img.Ids, TreemapRenderer.NoRect);
        img.Render(new TreemapRenderer(), l, Colors(l), o);
        var counts = new long[l.Count];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                uint id = img.Id(x, y);
                Assert.True(id < (uint)l.Count, $"pixel {x},{y} has no rect");
                counts[id]++;
                Assert.Equal(0xFF000000u, img.Pixel(x, y) & 0xFF000000u);
            }
        long leafPixels = 0;
        for (int i = 0; i < l.Count; i++)
        {
            ref readonly TmRect r = ref l[i];
            var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(r, W, H);
            long bounds = (long)Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0);
            if (r.Kind != TmKind.Container)
            {
                Assert.Equal(bounds, counts[i]);
                leafPixels += counts[i];
                if (bounds > 0)
                {
                    int cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
                    Assert.Equal((uint)i, img.Id(cx, cy));
                }
            }
            else
            {
                r.GetContent(out float fx0, out float fy0, out float fx1, out float fy1);
                int cx0 = TreemapRenderer.PixelEdge(fx0, W), cx1 = TreemapRenderer.PixelEdge(fx1, W);
                int cy0 = TreemapRenderer.PixelEdge(fy0, H), cy1 = TreemapRenderer.PixelEdge(fy1, H);
                long content = (long)Math.Max(0, cx1 - cx0) * Math.Max(0, cy1 - cy0);
                Assert.Equal(bounds - content, counts[i]);
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rects={l.Count} leafPixels={leafPixels}"));
    }

    private static (ArrayTree Tree, TreemapOptions Options) GoldenScene()
    {
        var b = new TreeBuilder();
        uint docs = b.Dir(TreeBuilder.Root);
        uint media = b.Dir(TreeBuilder.Root);
        uint deep = b.Dir(media);
        for (int i = 0; i < 12; i++) b.File(docs, 1000 + i * 357, (ushort)(1 + i % 4));
        for (int i = 0; i < 9; i++) b.File(media, 4000 + i * 911, (ushort)(5 + i % 3));
        for (int i = 0; i < 30; i++) b.File(deep, 100 + i * 13, (ushort)(8 + i % 5));
        for (int i = 0; i < 400; i++) b.File(deep, 3, 2);
        b.File(TreeBuilder.Root, 9000, 3);
        var o = new TreemapOptions { HeaderHeightPx = 14, PaddingPx = 3, MinTilePx = 3, FreeSpaceWeight = 6000 };
        return (b.Build(sort: true), o);
    }

    [Fact]
    public void GoldenHash_Fixed256Scene()
    {
        var (tree, o) = GoldenScene();
        using var l = Layout(tree, 256, 256, o);
        var colors = ColorMap.Create(KeyWeights.FromLayout(l), k => (ColorCategory)(k % 9));
        var scalar = new Image(256, 256, 256);
        scalar.Render(new TreemapRenderer { ForceScalar = true }, l, colors, o);
        var vector = new Image(256, 256, 256);
        vector.Render(new TreemapRenderer(), l, colors, o);
        var flat = new Image(256, 256, 256);
        flat.Render(new TreemapRenderer(), l, colors, o with { Shading = TreemapShading.Flat });
        ulong hs = scalar.Hash(), hv = vector.Hash(), hf = flat.Hash();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rects={l.Count} scalar=0x{hs:X16} vector=0x{hv:X16} flat=0x{hf:X16}"));
        Assert.Contains(l.Rects.ToArray(), r => r.Kind == TmKind.SmallItems);
        Assert.Contains(l.Rects.ToArray(), r => r.Kind == TmKind.FreeSpace);
        Assert.Contains(l.Rects.ToArray(), r => r.HeaderPx > 0);
        Assert.Equal(GoldenCushion, hs);
        Assert.Equal(GoldenFlat, hf);
        Assert.Equal(hs, hv); // identical operation order: the vector path is bit-exact
    }

    // Regression constants: update deliberately (and review the image) when the raster changes.
    private const ulong GoldenCushion = 0xFC6AE4788DAE90E7;
    private const ulong GoldenFlat = 0xDF686C889AC994BE;

    [Fact]
    public void Cushion_IsBrightestNearTopLeftOfCenter_AndFlatHasDarkEdge()
    {
        var tree = TreeBuilder.Flat(1);
        var o = new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly };
        using var l = Layout(tree, 101, 101, o);
        var colors = ColorMap.Create([new KeyWeight(tree.Key[1], 1)]);
        var img = new Image(101, 101, 104);
        img.Render(new TreemapRenderer(), l, colors, o);
        static int Lum(uint c) => (int)(((c >> 16) & 0xFF) + ((c >> 8) & 0xFF) + (c & 0xFF));
        int center = Lum(img.Pixel(50, 50)), corner = Lum(img.Pixel(1, 1)), farCorner = Lum(img.Pixel(99, 99));
        Assert.True(center > farCorner && corner > farCorner, $"{center} {corner} {farCorner}");
        uint baseColor = colors.GetKeyColor(tree.Key[1]);
        int brightest = 0;
        for (int y = 0; y < 101; y++)
            for (int x = 0; x < 101; x++) brightest = Math.Max(brightest, Lum(img.Pixel(x, y)));
        Assert.True(brightest <= Lum(baseColor));

        var flatOptions = o with { Shading = TreemapShading.Flat };
        img.Render(new TreemapRenderer(), l, colors, flatOptions);
        Assert.Equal(baseColor, img.Pixel(50, 50));
        Assert.Equal(ColorMap.Darken(baseColor, 0.7f), img.Pixel(0, 50));
        Assert.Equal(ColorMap.Darken(baseColor, 0.7f), img.Pixel(100, 100));
    }

    [Fact]
    public void Render_ObservesCancellation_AndClipsToTarget()
    {
        var tree = ArrayTree.Generate(10_000, seed: 8);
        using var l = Layout(tree, 400, 300, TreemapOptions.Default);
        var colors = Colors(l);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var img = new Image(400, 300, 400);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            new TreemapRenderer().Render(l, colors, TreemapOptions.Default, img.Pixels, img.Ids, 400, 300, 400, cts.Token));

        // A smaller target renders only the overlapping part (no writes outside it).
        var small = new Image(100, 50, 100);
        Array.Fill(small.Pixels, 0xDEADBEEFu);
        new TreemapRenderer().Render(l, colors, TreemapOptions.Default, small.Pixels, small.Ids, 100, 50, 100);
        Assert.DoesNotContain(0xDEADBEEFu, small.Pixels);
    }

    [Fact]
    public void Highlight_DimsOnlyNonMatchingTiles()
    {
        var tree = ArrayTree.Generate(10_000, seed: 12);
        var o = TreemapOptions.Default;
        using var l = Layout(tree, 300, 200, o);
        var colors = Colors(l);
        var img = new Image(300, 200, 304);
        img.Render(new TreemapRenderer(), l, colors, o);
        ushort key = colors.TopKeys[0];
        byte[] mask = TreemapOverlay.BuildKeyMask(l, [key]);
        var dst = new uint[img.Pixels.Length];
        unsafe
        {
            fixed (uint* sp = img.Pixels)
            fixed (uint* si = img.Ids)
            fixed (uint* dp = dst)
            {
                var src = new PixelTarget(sp, img.Stride, si, img.Stride, 300, 200);
                var d = new PixelTarget(dp, img.Stride, null, 0, 300, 200);
                TreemapOverlay.Highlight(src, d, mask, 0.5f, 0xFF000000);
            }
        }
        int kept = 0, dimmed = 0;
        for (int y = 0; y < 200; y++)
            for (int x = 0; x < 300; x++)
            {
                int i = y * img.Stride + x;
                ref readonly TmRect r = ref l[(int)img.Ids[i]];
                bool match = r.Kind == TmKind.Leaf && !r.IsFolder && r.ColorKey == key;
                if (match)
                {
                    Assert.Equal(img.Pixels[i], dst[i]);
                    kept++;
                }
                else
                {
                    uint s = img.Pixels[i], v = dst[i];
                    Assert.Equal(((s >> 16) & 0xFF) / 2, (v >> 16) & 0xFF);
                    dimmed++;
                }
            }
        Assert.True(kept > 0 && dimmed > 0);
    }
}
