using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using DiskLens.Treemap;
using Xunit.Abstractions;

namespace DiskLens.Treemap.Tests;

[CollectionDefinition("Perf", DisableParallelization = true)]
public sealed class PerfCollection : ICollectionFixture<BigTreeFixture>;

/// <summary>Shared 3M-node synthetic tree (generated once).</summary>
public sealed class BigTreeFixture
{
    public BigTreeFixture()
    {
        var sw = Stopwatch.StartNew();
        Tree = ArrayTree.Generate(3_000_000, seed: 42);
        GenerateMs = sw.Elapsed.TotalMilliseconds;
    }

    internal ArrayTree Tree { get; }
    public double GenerateMs { get; }
}

[Collection("Perf")]
[Trait("Category", "Perf")]
public class PerfTests(BigTreeFixture fixture, ITestOutputHelper output)
{
    private static bool Optimized =>
        typeof(TreemapRenderer).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled != true;

    /// <summary>Medians (reported) and best-of-N (asserted: the machine may be shared with other builds).</summary>
    private sealed record Result(int Rects, double LayoutMs, double SetupMs, double RasterMs, double BestLayoutMs, double BestRasterMs)
    {
        public double TotalMs => LayoutMs + RasterMs;
        public double BestTotalMs => BestLayoutMs + BestRasterMs;

        /// <summary>Tinted folder leaves, textured SmallItems tiles and chained headers of the last layout.</summary>
        public (int Tinted, int Textured, int Chained) Polish { get; init; }
    }

    private static (int, int, int) CountPolish(TreemapLayout l)
    {
        int tinted = 0, textured = 0, chained = 0;
        foreach (ref readonly TmRect r in l.Rects)
        {
            if (r.Kind == TmKind.Leaf && r.HasDominantKey) tinted++;
            if ((r.Flags & TmRectFlags.Textured) != 0) textured++;
            if (r.IsChained) chained++;
        }
        return (tinted, textured, chained);
    }

    private Result Measure(int w, int h, TreemapOptions o, int runs = 7)
    {
        var src = fixture.Tree.Source();
        var builder = new TreemapLayoutBuilder();
        var renderer = new TreemapRenderer();
        using var pool = new TreemapFramePool();
        var colors = RendererTests.Colors(builder.Build(ref src, 0, w, h, o)); // warm-up + colors
        var layoutMs = new List<double>();
        var rasterMs = new List<double>();
        var setupMs = new List<double>();
        int rects = 0;
        (int, int, int) polish = default;
        for (int i = 0; i < runs; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            var layout = builder.Build(ref src, 0, w, h, o);
            layoutMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            rects = layout.Count;
            if (i == runs - 1) polish = CountPolish(layout);
            using var frame = pool.Rent(w, h);
            frame.SetLayout(layout);
            long t1 = Stopwatch.GetTimestamp();
            renderer.Render(layout, colors, o, frame.Target);
            rasterMs.Add(Stopwatch.GetElapsedTime(t1).TotalMilliseconds);
            setupMs.Add(renderer.LastSetupTime.TotalMilliseconds);
        }
        return new Result(rects, Median(layoutMs), Median(setupMs), Median(rasterMs), layoutMs.Min(), rasterMs.Min()) { Polish = polish };
    }

    private static double Median(List<double> v)
    {
        v.Sort();
        return v[v.Count / 2];
    }

    private void Report(string name, int w, int h, Result r) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name,-22} {w}x{h}: rects={r.Rects,7} layout={r.LayoutMs,6:F2} ms raster={r.RasterMs,6:F2} ms (setup {r.SetupMs:F2}) total={r.TotalMs,6:F2} ms | best layout={r.BestLayoutMs:F2} raster={r.BestRasterMs:F2} total={r.BestTotalMs:F2} | tinted={r.Polish.Tinted} textured={r.Polish.Textured} chained={r.Polish.Chained}"));

    [Fact]
    public void Synthetic3M_LayoutAndRasterTimings()
    {
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"nodes={fixture.Tree.Count} generate={fixture.GenerateMs:F0} ms optimized={Optimized} vector={new TreemapRenderer().UsesVectorPath} cores={Environment.ProcessorCount}"));
        var nested = TreemapOptions.Default;
        var leaves = new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly };
        var flat = nested with { Shading = TreemapShading.Flat };

        var n4k = Measure(3840, 2160, nested);
        Report("nested cushion", 3840, 2160, n4k);
        var l4k = Measure(3840, 2160, leaves);
        Report("leaves-only cushion", 3840, 2160, l4k);
        var f4k = Measure(3840, 2160, flat);
        Report("nested flat", 3840, 2160, f4k);
        var n1080 = Measure(1920, 1080, nested);
        Report("nested cushion", 1920, 1080, n1080);
        var l1080 = Measure(1920, 1080, leaves);
        Report("leaves-only cushion", 1920, 1080, l1080);

        // A/B in the same run: folder tints, header chains and textured SmallItems off (the pre-polish output).
        static TreemapOptions Off(TreemapOptions o) => o with { TintCollapsedFolders = false, MergeHeaderChains = false, TextureSmallItems = false };
        Report("nested cushion (off)", 3840, 2160, Measure(3840, 2160, Off(nested)));
        Report("leaves-only (off)", 3840, 2160, Measure(3840, 2160, Off(leaves)));
        Report("nested cushion (off)", 1920, 1080, Measure(1920, 1080, Off(nested)));

        Assert.True(n4k.Rects > 1000);
        if (!Optimized)
        {
            output.WriteLine("Debug build (JIT optimizer disabled): timings reported, budgets not asserted.");
            return;
        }
        // Budgets (plan Â§4): 4K layout <= 10 ms, raster <= 8 ms, total < 30 ms; 1080p total < 8 ms.
        // Asserted with 2x slack against noisy CI machines; the report above has the real numbers.
        foreach (var r in new[] { n4k, l4k })
        {
            Assert.True(r.BestLayoutMs <= 20, $"4K layout {r.BestLayoutMs:F2} ms");
            Assert.True(r.BestRasterMs <= 16, $"4K raster {r.BestRasterMs:F2} ms");
            Assert.True(r.BestTotalMs <= 30, $"4K total {r.BestTotalMs:F2} ms");
        }
        Assert.True(n1080.BestTotalMs <= 16, $"1080p total {n1080.BestTotalMs:F2} ms");
    }
}
