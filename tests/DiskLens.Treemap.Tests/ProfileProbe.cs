using System.Diagnostics;
using System.Globalization;
using DiskLens.Treemap;
using Xunit.Abstractions;

namespace DiskLens.Treemap.Tests;

/// <summary>Breakdown of the layout/raster costs; runs only when DISKLENS_TREEMAP_PROFILE=1.</summary>
[Collection("Perf")]
[Trait("Category", "Perf")]
public class ProfileProbe(BigTreeFixture fixture, ITestOutputHelper output)
{
    private static double Best(int runs, Action a)
    {
        double best = double.MaxValue;
        for (int i = 0; i < runs; i++)
        {
            long t = Stopwatch.GetTimestamp();
            a();
            best = Math.Min(best, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }
        return best;
    }

    private void Line(FormattableString s) => output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{s}"));

    [Fact]
    public unsafe void Breakdown()
    {
        if (Environment.GetEnvironmentVariable("DISKLENS_TREEMAP_PROFILE") != "1") return;
        var tree = fixture.Tree;
        var src = tree.Source();
        var builder = new TreemapLayoutBuilder();
        var o = new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly };
        const int W = 3840, H = 2160;

        TreemapLayout? layout = null;
        double lay = Best(5, () => { layout?.Release(); layout = builder.Build(ref src, 0, W, H, o); });
        Line($"layout leaves 4K best={lay:F2} ms rects={layout!.Count} visitedChildren={builder.LastVisitedChildren}");

        // Lower bound of the O(k) pass: read every child weight of every directory once.
        long sink = 0;
        double gather = Best(5, () =>
        {
            long s = 0;
            for (int n = 0; n < tree.Count; n++)
            {
                if (!tree.IsDir[n]) continue;
                foreach (uint c in src.GetChildren((uint)n)) s += Math.Max(0, src.Weight(c));
            }
            sink += s;
        });
        Line($"gather all {tree.Count} weights best={gather:F2} ms ({sink % 7})");

        var colors = RendererTests.Colors(layout);
        using var pool = new TreemapFramePool();
        using var frame = pool.Rent(W, H);
        var target = frame.Target;
        var r = new TreemapRenderer();
        r.Render(layout, colors, o, target);
        double par = Best(5, () => r.Render(layout, colors, o, target));
        Line($"raster parallel vector best={par:F2} ms setup={r.LastSetupTime.TotalMilliseconds:F2} draws={r.LastDrawCount}");
        double fresh = Best(5, () =>
        {
            var l2 = builder.Build(ref src, 0, W, H, o);
            long t = Stopwatch.GetTimestamp();
            r.Render(l2, colors, o, target);
            Line($"  fresh-layout render {Stopwatch.GetElapsedTime(t).TotalMilliseconds:F2} ms (setup {r.LastSetupTime.TotalMilliseconds:F2})");
            l2.Release();
        });
        for (int i = 0; i < 3; i++)
        {
            long t = Stopwatch.GetTimestamp();
            r.Render(layout, colors, o, target);
            Line($"  same-layout render {Stopwatch.GetElapsedTime(t).TotalMilliseconds:F2} ms (setup {r.LastSetupTime.TotalMilliseconds:F2})");
        }
        r.MaxDegreeOfParallelism = 1;
        double one = Best(3, () => r.Render(layout, colors, o, target));
        Line($"raster 1-thread vector best={one:F2} ms");
        r.ForceScalar = true;
        double oneScalar = Best(3, () => r.Render(layout, colors, o, target));
        Line($"raster 1-thread scalar best={oneScalar:F2} ms");
        r.ForceScalar = false;
        r.MaxDegreeOfParallelism = -1;
        var flat = o with { Shading = TreemapShading.Flat };
        double flatPar = Best(5, () => r.Render(layout, colors, flat, target));
        Line($"raster parallel flat best={flatPar:F2} ms");

        nint px = (nint)frame.Pixels, ids = (nint)frame.Ids;
        int stride = frame.Stride;
        double fill = Best(5, () => Parallel.For(0, (H + 63) / 64, b =>
        {
            for (int y = b * 64; y < Math.Min(H, b * 64 + 64); y++)
            {
                new Span<uint>((uint*)px + (nint)y * stride, W).Fill(0xFF112233);
                new Span<uint>((uint*)ids + (nint)y * stride, W).Fill((uint)y);
            }
        }));
        Line($"memset both buffers (parallel bands) best={fill:F2} ms");

        var nested = TreemapOptions.Default;
        TreemapLayout? ln = null;
        double layN = Best(5, () => { ln?.Release(); ln = builder.Build(ref src, 0, W, H, nested); });
        Line($"layout nested 4K best={layN:F2} ms rects={ln!.Count} visitedChildren={builder.LastVisitedChildren}");
        ln.Release();
        layout.Release();
    }
}
