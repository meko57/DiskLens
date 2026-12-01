using DiskLens.Treemap;

namespace DiskLens.Treemap.Tests;

public class ColorMapTests
{
    private static ColorCategory Category(ushort key) => key switch
    {
        100 => ColorCategory.Video,
        101 => ColorCategory.Archive,
        _ => ColorCategory.Other,
    };

    [Fact]
    public void TopTwelve_GetDistinctPaletteHues_Deterministically()
    {
        var weights = Enumerable.Range(1, 30).Select(i => new KeyWeight((ushort)i, i * 1000L)).ToList();
        weights.Add(new KeyWeight(100, 1)); // video, small
        weights.Add(new KeyWeight(5, 29_500)); // duplicate key: summed -> 34_500
        var a = ColorMap.Create(weights.ToArray(), Category);
        var shuffled = weights.OrderBy(w => (w.Key * 7919) % 31).ToArray();
        var b = ColorMap.Create(shuffled, Category);

        Assert.Equal(12, a.TopKeys.Length);
        Assert.Equal(a.TopKeys.ToArray(), b.TopKeys.ToArray());
        Assert.Equal((ushort)5, a.TopKeys[0]);
        Assert.Equal(new ushort[] { 5, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20 }, a.TopKeys.ToArray());
        var colors = a.TopKeys.ToArray().Select(k => a.GetKeyColor(k)).ToArray();
        Assert.Equal(12, colors.Distinct().Count());
        for (int i = 0; i < 12; i++)
        {
            Assert.Equal(ColorMap.GetPaletteColor(i, TreemapTheme.Light), colors[i]);
            Assert.Equal(colors[i], b.GetKeyColor(a.TopKeys[i]));
            Assert.Equal(i, a.GetRank(a.TopKeys[i]));
        }

        // Outside the top 12: category color, else gray.
        Assert.Equal(a.GetCategoryColor(ColorCategory.Video), a.GetKeyColor(100));
        Assert.Equal(a.GetCategoryColor(ColorCategory.Archive), a.GetKeyColor(101));
        Assert.Equal(a.GetCategoryColor(ColorCategory.Other), a.GetKeyColor(3));
        Assert.DoesNotContain(a.GetKeyColor(100), colors);
        Assert.Equal(-1, a.GetRank(3));
    }

    [Fact]
    public void Ties_BreakByKey_And_ZeroWeightsIgnored()
    {
        var a = ColorMap.Create([new KeyWeight(9, 10), new KeyWeight(3, 10), new KeyWeight(7, 0), new KeyWeight(8, -5)]);
        Assert.Equal(new ushort[] { 3, 9 }, a.TopKeys.ToArray());
    }

    [Fact]
    public void DarkTheme_HasOwnVariants_AndSpecialColors()
    {
        var light = ColorMap.Create([new KeyWeight(1, 5)]);
        var dark = light.WithTheme(TreemapTheme.Dark);
        Assert.Equal(TreemapTheme.Dark, dark.Theme);
        Assert.Equal(light.TopKeys.ToArray(), dark.TopKeys.ToArray());
        Assert.NotEqual(light.GetKeyColor(1), dark.GetKeyColor(1));
        Assert.True(ColorMap.Luminance(dark.GetKeyColor(1)) < ColorMap.Luminance(light.GetKeyColor(1)));
        Assert.NotEqual(light.FolderLeaf, dark.FolderLeaf);
        Assert.NotEqual(light.SmallItems, light.SmallItemsHatch);
        Assert.NotEqual(light.FreeSpace, light.FreeSpaceHatch);
        Assert.True(ColorMap.Luminance(light.FreeSpace) > ColorMap.Luminance(light.SmallItems));
        Assert.Equal(light.DarkText, light.GetTextColor(0xFFFFFFFF));
        Assert.Equal(light.LightText, light.GetTextColor(0xFF202020));
        foreach (var c in new[] { light, dark })
            for (int i = 0; i < 65536; i += 97) Assert.Equal(0xFF000000u, c.GetKeyColor((ushort)i) & 0xFF000000u);
    }

    [Fact]
    public void KeyWeights_FromSourceAndLayout()
    {
        var b = new TreeBuilder();
        uint d = b.Dir(TreeBuilder.Root);
        b.File(d, 10, 4);
        b.File(d, 20, 4);
        b.File(TreeBuilder.Root, 5, 7);
        var tree = b.Build(sort: true);
        var src = tree.Source();
        var exact = KeyWeights.FromSource(ref src, 0);
        Assert.Equal(new[] { new KeyWeight(4, 30), new KeyWeight(7, 5) }, exact);
        using var l = new TreemapLayoutBuilder().Build(ref src, 0, 200, 200, new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly });
        Assert.Equal(exact, KeyWeights.FromLayout(l));
    }
}

public class LayoutCacheTests
{
    [Fact]
    public void GetOrBuild_HitsMissesAndLruEviction()
    {
        var tree = ArrayTree.Generate(5_000, seed: 1);
        var src = tree.Source();
        var builder = new TreemapLayoutBuilder();
        var o = TreemapOptions.Default;
        using var cache = new LayoutCache(8);
        var k1 = LayoutKey.Create(0, 0, 300, 200, o, sourceVersion: 1);

        var a = cache.GetOrBuild(k1, ref src, builder, o);
        var b = cache.GetOrBuild(k1, ref src, builder, o);
        Assert.Same(a, b);
        Assert.Equal(1, cache.Hits);
        Assert.Equal(1, cache.Misses);

        // Version, size, mode or layout-option changes miss.
        var c = cache.GetOrBuild(k1 with { SourceVersion = 2 }, ref src, builder, o);
        Assert.NotSame(a, c);
        var o2 = o with { MinTilePx = 6 };
        var d = cache.GetOrBuild(LayoutKey.Create(0, 0, 300, 200, o2, 1), ref src, builder, o2);
        Assert.NotSame(a, d);
        Assert.Equal(o.LayoutHash, (o with { Shading = TreemapShading.Flat, ShowLabels = false }).LayoutHash);
        Assert.NotEqual(o.LayoutHash, o2.LayoutHash);
        Assert.Equal(3, cache.Misses);

        // Fill to capacity (3 + 5), touch c and d, then one more insert evicts the LRU entry (k1).
        for (int i = 0; i < 5; i++)
        {
            var x = cache.GetOrBuild(k1 with { Width = 100 + i }, ref src, builder, o);
            x.Release();
        }
        Assert.True(cache.TryGet(k1 with { SourceVersion = 2 }, out var tc));
        tc.Release();
        Assert.True(cache.TryGet(LayoutKey.Create(0, 0, 300, 200, o2, 1), out var td));
        td.Release();
        cache.GetOrBuild(k1 with { Width = 200 }, ref src, builder, o).Release();        Assert.Equal(8, cache.Count);
        Assert.False(cache.TryGet(k1, out _));
        Assert.False(a.IsReleased); // still referenced by the test (a and b)
        a.Release();
        Assert.False(a.IsReleased);
        b.Release();
        Assert.True(a.IsReleased); // evicted and every reference dropped -> storage back to the pool

        Assert.True(cache.TryGet(k1 with { SourceVersion = 2 }, out var c2));
        Assert.Same(c, c2);
        c2.Release();
        Assert.Equal(7, cache.RemoveOlderThan(2));
        Assert.False(cache.TryGet(k1 with { Width = 100 }, out _));
        c.Release();
        d.Release();
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.True(c.IsReleased);
        Assert.Throws<InvalidOperationException>(() => c.Release());
    }
}

public class FrameAndRunnerTests
{
    private static ColorMap Colors => ColorMap.Create([new KeyWeight(1, 1)]);

    [Fact]
    public void FramePool_ReusesBuffers_AndHitTestUsesIds()
    {
        var tree = ArrayTree.Generate(5_000, seed: 6);
        var src = tree.Source();
        var o = TreemapOptions.Default;
        using var pool = new TreemapFramePool(2);
        var frame = pool.Rent(321, 123);
        Assert.Equal(328, frame.Stride);
        frame.SetLayout(new TreemapLayoutBuilder().Build(ref src, 0, 321, 123, o));
        new TreemapRenderer().Render(frame.Layout!, RendererTests.Colors(frame.Layout!), o, frame.Target);
        var layout = frame.Layout!;
        for (int i = 0; i < layout.Count; i++)
        {
            ref readonly TmRect r = ref layout[i];
            if (r.Kind == TmKind.Container) continue;
            var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(r, 321, 123);
            if (x0 >= x1 || y0 >= y1) continue;
            Assert.Equal(i, frame.HitTest((x0 + x1) / 2, (y0 + y1) / 2));
            Assert.Equal(r.Node, HitTester.HitTestNode(frame, x0, y0));
        }
        Assert.Equal(HitTester.None, frame.HitTest(-1, 0));
        Assert.Equal(HitTester.None, frame.HitTest(321, 0));
        frame.Dispose();
        Assert.True(layout.IsReleased);
        Assert.True(pool.FreeBytes > 0);

        long parked = pool.FreeBytes;
        var again = pool.Rent(300, 100); // fits in the parked buffer
        Assert.Equal(0, pool.FreeBytes);
        again.Dispose();
        Assert.Equal(parked, pool.FreeBytes);
        frame.Dispose(); // idempotent
    }

    [Fact]
    public async Task Runner_RendersFrame()
    {
        var tree = ArrayTree.Generate(5_000, seed: 3);
        using var runner = new RenderJobRunner();
        using var cache = new LayoutCache();
        var req = new RenderRequest
        {
            Width = 320,
            Height = 200,
            Options = TreemapOptions.Default,
            Colors = Colors,
            Layout = LayoutFactories.FromSource(tree.Source(), 0, cache, sourceVersion: 7),
            Tag = "t",
        };
        using var frame = await runner.Submit(req);
        Assert.NotNull(frame);
        Assert.Equal((320, 200), (frame.Width, frame.Height));
        Assert.Equal("t", frame.Tag);
        Assert.NotNull(frame.Layout);
        Assert.True(frame.Layout.Count > 1);
        Assert.True(frame.HitTest(10, 10) >= 0);
        Assert.Equal(1, cache.Count);

        // Second submit hits the cache.
        using var frame2 = await runner.Submit(req);
        Assert.Same(frame.Layout, frame2!.Layout);
        Assert.Equal(1, cache.Hits);
    }

    [Fact]
    public async Task Runner_NewRequestCancelsRunningOne()
    {
        var tree = ArrayTree.Generate(5_000, seed: 3);
        using var runner = new RenderJobRunner();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool sawCancellation = false;
        var slow = new RenderRequest
        {
            Width = 200,
            Height = 100,
            Options = TreemapOptions.Default,
            Colors = Colors,
            Layout = (builder, r, ct) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                sawCancellation = ct.IsCancellationRequested;
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("not cancelled");
            },
        };
        var first = runner.Submit(slow);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        // While the slow job runs: the 2nd submit cancels it, the 3rd replaces the queued 2nd.
        var fast = slow.WithLayout(LayoutFactories.FromSource(tree.Source(), 0));
        var queued = runner.Submit(fast);
        var last = runner.Submit(fast);
        Assert.Null(await queued);
        release.Set();

        Assert.Null(await first);
        Assert.True(sawCancellation);
        using var frame = await last;
        Assert.NotNull(frame);
        Assert.True(runner.CancelledCount >= 2);
    }

    [Fact]
    public async Task Runner_ExternalCancellation_AndFaults()
    {
        var tree = ArrayTree.Generate(2_000, seed: 3);
        using var runner = new RenderJobRunner();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var req = new RenderRequest
        {
            Width = 100,
            Height = 100,
            Options = TreemapOptions.Default,
            Colors = Colors,
            Layout = LayoutFactories.FromSource(tree.Source(), 0),
            CancellationToken = cts.Token,
        };
        Assert.Null(await runner.Submit(req));

        var faulty = new RenderRequest
        {
            Width = 100,
            Height = 100,
            Options = TreemapOptions.Default,
            Colors = Colors,
            Layout = (_, _, _) => throw new InvalidDataException("boom"),
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => runner.Submit(faulty));

        // The runner keeps working after a fault.
        using var ok = await runner.Submit(faulty.WithLayout(LayoutFactories.FromSource(tree.Source(), 0)));
        Assert.NotNull(ok);
    }
}

internal static class RequestExtensions
{
    // RenderRequest is a class with init-only properties; clone with a different layout factory.
    public static RenderRequest WithLayout(this RenderRequest r, LayoutFactory layout) => new()
    {
        Width = r.Width,
        Height = r.Height,
        Options = r.Options,
        Colors = r.Colors,
        Layout = layout,
        Tag = r.Tag,
    };
}

public class LabelPlannerTests
{
    [Fact]
    public void Labels_OnlyWhereTextFits_HeadersFirst_Capped()
    {
        var b = new TreeBuilder();
        uint dir = b.Dir(TreeBuilder.Root);
        for (int i = 0; i < 6; i++) b.File(dir, 1000 * (i + 1), (ushort)(i + 1));
        for (int i = 0; i < 40; i++) b.File(TreeBuilder.Root, 50 + i, 9);
        var tree = b.Build(sort: true);
        var src = tree.Source();
        var o = new TreemapOptions { HeaderHeightPx = 16 };
        using var l = new TreemapLayoutBuilder().Build(ref src, 0, 600, 400, o);
        var colors = ColorMap.Create(KeyWeights.FromLayout(l));
        var planner = new LabelPlanner();
        var labels = new List<LabelPlacement>();
        const float Font = 12;
        float Measure(int i, in TmRect r) => 7f * (4 + (int)(r.Node % 5)); // 28..56 px

        int n = planner.Plan(l, colors, o, Font, Measure, labels);
        Assert.Equal(labels.Count, n);
        Assert.True(n > 0);
        Assert.True(labels[0].IsHeader);
        Assert.Equal(dir, l[labels[0].RectIndex].Node);
        var labelled = new HashSet<int>();
        foreach (var p in labels)
        {
            Assert.True(labelled.Add(p.RectIndex));
            ref readonly TmRect r = ref l[p.RectIndex];
            float tw = Measure(p.RectIndex, r);
            Assert.True(r.W >= tw + 4);
            if (p.IsHeader) Assert.True(r.HeaderPx >= Font);
            else Assert.True(r.H >= Font + 2);
            Assert.True(p.X >= r.X && p.X + p.Width <= r.Right + 1e-3);
            Assert.True(p.TextColor == colors.DarkText || p.TextColor == colors.LightText);
        }
        // Every rect that fits and was not labelled must be because of the cap (not reached here).
        for (int i = 0; i < l.Count; i++)
        {
            ref readonly TmRect r = ref l[i];
            bool fits = r.Kind == TmKind.Container
                ? r.HeaderPx >= Font && r.W >= Measure(i, r) + 4 && r.W >= Font * 1.5f + 4
                : r.H >= Font + 2 && r.W >= Measure(i, r) + 4 && r.W >= Font * 1.5f + 4;
            Assert.Equal(fits, labelled.Contains(i));
        }

        Assert.Equal(3, planner.Plan(l, colors, o with { MaxLabels = 3 }, Font, Measure, labels));
        Assert.True(labels[0].IsHeader);
        Assert.Equal(0, planner.Plan(l, colors, o with { ShowLabels = false }, Font, Measure, labels));
    }
}
