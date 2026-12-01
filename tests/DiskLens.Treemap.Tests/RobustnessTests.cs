using System.Globalization;
using DiskLens.Treemap;
using Xunit.Abstractions;

namespace DiskLens.Treemap.Tests;

/// <summary>Edge cases and independent oracles added by the review.</summary>
public class RobustnessTests(ITestOutputHelper output)
{
    private static TreemapLayout Layout(ArrayTree t, int w, int h, TreemapOptions o)
    {
        var src = t.Source();
        return new TreemapLayoutBuilder().Build(ref src, 0, w, h, o);
    }

    /// <summary>
    /// Regression: a pooled frame keeps the previous frame's pixels and ids. Rendering a smaller layout
    /// into it used to leave stale rect ids outside the layout, so hit tests there returned an
    /// unrelated rect of the new layout.
    /// </summary>
    [Fact]
    public unsafe void Render_LayoutSmallerThanReusedFrame_ClearsOutsideArea()
    {
        var tree = ArrayTree.Generate(5_000, seed: 78);
        var o = TreemapOptions.Default;
        using var pool = new TreemapFramePool(1);
        using (var big = pool.Rent(300, 200))
        {
            var lb = Layout(tree, 300, 200, o);
            big.SetLayout(lb);
            new TreemapRenderer().Render(lb, RendererTests.Colors(lb), o, big.Target);
        }
        using var frame = pool.Rent(300, 200); // same native buffer, old contents
        var ls = Layout(tree, 150, 100, o);
        frame.SetLayout(ls);
        var colors = RendererTests.Colors(ls);
        new TreemapRenderer().Render(ls, colors, o, frame.Target);
        for (int y = 0; y < 200; y++)
            for (int x = 0; x < 300; x++)
            {
                bool inside = x < 150 && y < 100;
                int hit = frame.HitTest(x, y);
                if (inside)
                {
                    Assert.True(hit >= 0);
                }
                else
                {
                    Assert.Equal(HitTester.None, hit);
                    Assert.Equal(colors.Background, frame.GetPixelRow(y)[x]);
                }
            }

        // An empty layout clears the whole target.
        using var empty = Layout(tree, 0, 0, o);
        new TreemapRenderer().Render(empty, colors, o, frame.Target);
        Assert.Equal(HitTester.None, frame.HitTest(10, 10));
        Assert.Equal(colors.Background, frame.GetPixelRow(10)[10]);
    }

    /// <summary>Overrun stores near the row end: tiny and odd sizes, stride == width.</summary>
    [Fact]
    public void TinySizes_VectorEqualsScalar_AndIdsCoverEveryPixel()
    {
        var tree = ArrayTree.Generate(5_000, seed: 77);
        foreach (var mode in new[] { TreemapLayoutMode.Nested, TreemapLayoutMode.LeavesOnly })
            foreach (var shade in new[] { TreemapShading.Cushion, TreemapShading.Flat })
                for (int w = 1; w <= 20; w++)
                    foreach (int h in new[] { 1, 24, 67 })
                    {
                        var o = new TreemapOptions { Layout = mode, Shading = shade, MinTilePx = 1 };
                        using var l = Layout(tree, w, h, o);
                        var colors = RendererTests.Colors(l);
                        var a = new RendererTests.Image(w, h, w);
                        var b = new RendererTests.Image(w, h, w);
                        Array.Fill(a.Ids, TreemapRenderer.NoRect);
                        Array.Fill(b.Ids, TreemapRenderer.NoRect);
                        a.Render(new TreemapRenderer { ForceScalar = true }, l, colors, o);
                        b.Render(new TreemapRenderer(), l, colors, o);
                        Assert.Equal(a.Pixels, b.Pixels);
                        Assert.Equal(a.Ids, b.Ids);
                        Assert.DoesNotContain(TreemapRenderer.NoRect, b.Ids);
                    }
    }

    /// <summary>
    /// Independent oracle for the cushion math: recompute every ancestor ridge in double precision
    /// (s1 += 4h(x2+x1)/(x2-x1), s2 -= 4h/(x2-x1), h = H*F^depth) and the van Wijk intensity per sampled
    /// pixel, and compare with the float pipeline (stored coefficients, vector kernel).
    /// </summary>
    [Fact]
    public void Cushion_MatchesDoublePrecisionReference()
    {
        var deep = new TreeBuilder();
        uint d = TreeBuilder.Root;
        var rng = new Random(3);
        for (int depth = 0; depth < 40; depth++)
        {
            for (int k = 0; k < 6; k++) deep.File(d, 1000 + rng.Next(5000), (ushort)(1 + k));
            d = deep.Dir(d);
        }
        for (int k = 0; k < 6; k++) deep.File(d, 100_000_000, (ushort)(1 + k));
        Check(deep.Build(sort: true), 1920, 1080);
        Check(ArrayTree.Generate(150_000, seed: 9), 3840, 2160);

        void Check(ArrayTree tree, int w, int h)
        {
            var o = new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly };
            using var l = Layout(tree, w, h, o);
            var colors = RendererTests.Colors(l);
            var img = new RendererTests.Image(w, h, w);
            img.Render(new TreemapRenderer(), l, colors, o);
            double lx = -1, ly = -1, lz = 10, len = Math.Sqrt(lx * lx + ly * ly + lz * lz);
            lx /= len;
            ly /= len;
            lz /= len;
            int maxDiff = 0, maxDepth = 0;
            long samples = 0;
            for (int i = 0; i < l.Count; i++)
            {
                ref readonly TmRect r = ref l[i];
                if (r.Kind != TmKind.Leaf) continue;
                var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(r, w, h);
                if (x0 >= x1 || y0 >= y1) continue;
                double s1x = 0, s2x = 0, s1y = 0, s2y = 0;
                for (int j = i; j >= 0; j = l[j].Parent)
                {
                    ref readonly TmRect a = ref l[j];
                    double hh = 0.38 * Math.Pow(0.91, a.Depth);
                    double dx = (double)a.Right - a.X, dy = (double)a.Bottom - a.Y;
                    s1x += 4 * hh * ((double)a.Right + a.X) / dx;
                    s2x -= 4 * hh / dx;
                    s1y += 4 * hh * ((double)a.Bottom + a.Y) / dy;
                    s2y -= 4 * hh / dy;
                }
                maxDepth = Math.Max(maxDepth, r.Depth);
                uint c = colors.GetTileColor(r);
                for (int y = y0; y < y1; y += Math.Max(1, (y1 - y0) / 4))
                    for (int x = x0; x < x1; x += Math.Max(1, (x1 - x0) / 4))
                    {
                        double nx = -(2 * s2x * (x + 0.5) + s1x), ny = -(2 * s2y * (y + 0.5) + s1y);
                        double cos = (nx * lx + ny * ly + lz) / Math.Sqrt(nx * nx + ny * ny + 1);
                        double inten = Math.Min(1, 0.15 + 0.85 * Math.Max(0, cos));
                        uint p = img.Pixel(x, y);
                        for (int s = 0; s < 24; s += 8)
                        {
                            int expected = (int)(inten * ((c >> s) & 0xFF));
                            maxDiff = Math.Max(maxDiff, Math.Abs(expected - (int)((p >> s) & 0xFF)));
                        }
                        samples++;
                    }
            }
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{w}x{h} rects={l.Count} maxDepth={maxDepth} samples={samples} maxDiff={maxDiff}"));
            Assert.True(samples > 100);
            Assert.True(maxDiff <= 2, $"cushion differs from the double reference by {maxDiff}");
        }
    }

    [Fact]
    public async Task Runner_ManyRapidSubmits_AllComplete_LastOneRenders_WaitForIdle()
    {
        var tree = ArrayTree.Generate(50_000, seed: 5);
        using var cache = new LayoutCache();
        var colors = ColorMap.Create([new KeyWeight(1, 1)]);
        using var pool = new TreemapFramePool(2);
        using var runner = new RenderJobRunner(pool);
        var tasks = new List<Task<TreemapFrame?>>();
        var rng = new Random(1);
        for (int i = 0; i < 150; i++)
        {
            tasks.Add(runner.Submit(new RenderRequest
            {
                Width = 200 + rng.Next(400),
                Height = 100 + rng.Next(300),
                Options = TreemapOptions.Default,
                Colors = colors,
                Layout = LayoutFactories.FromSource(tree.Source(), 0, i % 3 == 0 ? cache : null, sourceVersion: i % 5),
            }));
            if (i % 17 == 0) await Task.Delay(1);
        }
        var all = Task.WhenAll(tasks);
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(30_000)));
        TreemapFrame? last = null;
        foreach (var t in tasks)
        {
            var f = await t;
            if (f == null) continue;
            if (t == tasks[^1]) last = f;
            else f.Dispose();
        }
        Assert.NotNull(last); // the newest request is never superseded
        last.Dispose();
        await runner.WaitForIdleAsync();
        Assert.False(runner.IsBusy);

        // WaitForIdleAsync waits for a cancelled job that has not reached a cancellation check yet.
        using var entered = new ManualResetEventSlim();
        bool finished = false;
        var slow = runner.Submit(new RenderRequest
        {
            Width = 100,
            Height = 100,
            Options = TreemapOptions.Default,
            Colors = colors,
            Layout = (builder, r, ct) =>
            {
                entered.Set();
                Thread.Sleep(200); // ignores the token on purpose
                Volatile.Write(ref finished, true);
                var src = tree.Source();
                return builder.Build(ref src, 0, r.Width, r.Height, r.Options, CancellationToken.None);
            },
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        runner.Cancel();
        var idle = runner.WaitForIdleAsync();
        Assert.False(idle.IsCompleted);
        await idle;
        Assert.True(Volatile.Read(ref finished));
        Assert.Null(await slow);
    }
}
