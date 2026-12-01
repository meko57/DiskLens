using System.Diagnostics;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Treemap;

namespace DiskLens.Bench;

/// <summary>
/// <c>treemap &lt;path&gt; [--width 3840 --height 2160] [--mode size|alloc|count] [--shading cushion|flat]
/// [--layout nested|leaves] [--repeat K] [--png out.png]</c>: scans with the directory engine, then times layout,
/// raster and label planning with DiskLens.Treemap over a <see cref="StoreTreemapSource"/> (plan M5: 4K &lt; 30 ms).
/// </summary>
internal static unsafe class TreemapCommand
{
    /// <summary>Average glyph width of the UI font at 9 pt / 96 dpi, for the label planner's measure callback.</summary>
    private const float CharWidthPx = 7f;
    private const float FontHeightPx = 15f;

    public static int Run(string path, BenchOptions o)
    {
        var volume = VolumeInspector.Inspect(path);
        var request = new ScanRequest
        {
            RootPath = path,
            Engine = ScanEngineKind.Dir,
            Options = o.ScanOptions(countLinksOnce: !o.NoDedup),
        };
        var scan = TimedScan.Run(request, volume, EngineFactory.Create(EngineChoice.Dir, volume, o.DirSettings));
        using var store = scan.Store;
        if (store == null || scan.Session.Fault != null)
            return JsonLine.Error("scan failed: " + (scan.Session.Fault?.Message ?? "no store"), 1);

        uint root = store.ScanRoot;
        bool volumeRoot = string.Equals(store.RootPath.TrimEnd('\\'), volume.RootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        var options = new TreemapOptions
        {
            Shading = o.Shading,
            Layout = o.Layout,
            // Plan §4: the free-space tile is shown for volume roots in Size/Alloc mode.
            FreeSpaceWeight = volumeRoot && o.Weight != WeightMode.Count ? Math.Max(0, volume.FreeBytes) : 0,
        };
        var source = new StoreTreemapSource(store, o.Weight);

        var sw = Stopwatch.StartNew();
        KeyWeight[] keys;
        store.Lock.EnterReadLock();
        try { keys = KeyWeights.FromSource(ref source, root); }
        finally { store.Lock.ExitReadLock(); }
        var colors = ColorMap.Create(keys, ExtensionCategories.For(store), o.Theme);
        double colorMs = sw.Elapsed.TotalMilliseconds;

        var builder = new TreemapLayoutBuilder();
        var renderer = new TreemapRenderer();
        var planner = new LabelPlanner();
        var labels = new List<LabelPlacement>(options.MaxLabels);
        using var pool = new TreemapFramePool(1);
        using var frame = pool.Rent(o.Width, o.Height);
        var target = frame.Target;

        var layoutMs = new List<double>();
        var rasterMs = new List<double>();
        var labelMs = new List<double>();
        var totalMs = new List<double>();
        TreemapLayout? last = null;
        try
        {
            for (int run = 1; run <= o.Repeat; run++)
            {
                last?.Release();
                last = null;
                long t0 = Stopwatch.GetTimestamp();
                store.Lock.EnterReadLock();
                try { last = builder.Build(ref source, root, o.Width, o.Height, options); }
                finally { store.Lock.ExitReadLock(); }
                long t1 = Stopwatch.GetTimestamp();
                renderer.Render(last, colors, options, target);
                long t2 = Stopwatch.GetTimestamp();
                var layoutRef = last;
                int planned = planner.Plan(last, colors, options, FontHeightPx, (int i, in TmRect r) => MeasureLabel(store, in r), labels);
                long t3 = Stopwatch.GetTimestamp();

                double lm = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
                double rm = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
                double pm = Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;
                layoutMs.Add(lm);
                rasterMs.Add(rm);
                labelMs.Add(pm);
                totalMs.Add(lm + rm + pm);
                new JsonLine()
                    .Str("kind", "treemapRun")
                    .Num("run", run)
                    .Dbl("layoutMs", lm, "0.000")
                    .Dbl("rasterMs", rm, "0.000")
                    .Dbl("setupMs", renderer.LastSetupTime.TotalMilliseconds, "0.000")
                    .Dbl("bandMs", renderer.LastRasterTime.TotalMilliseconds, "0.000")
                    .Dbl("labelMs", pm, "0.000")
                    .Num("labels", planned)
                    .Dbl("totalMs", lm + rm + pm, "0.000")
                    .Num("rects", layoutRef.Count)
                    .Print();
            }

            // Rect statistics of the last layout.
            long leaves = 0, containers = 0, small = 0, free = 0, collapsed = 0, truncated = 0, smallMerged = 0;
            foreach (ref readonly TmRect r in last!.Rects)
            {
                switch (r.Kind)
                {
                    case TmKind.Leaf: leaves++; break;
                    case TmKind.Container: containers++; break;
                    case TmKind.SmallItems: small++; smallMerged += r.ItemCount; break;
                    case TmKind.FreeSpace: free++; break;
                }
                if ((r.Flags & TmRectFlags.CollapsedContainer) != 0) collapsed++;
                if ((r.Flags & TmRectFlags.Truncated) != 0) truncated++;
            }

            double pngMs = double.NaN;
            if (o.PngPath != null)
            {
                var psw = Stopwatch.StartNew();
                PngWriter.Write(o.PngPath, frame.Pixels, frame.Width, frame.Height, frame.Stride);
                pngMs = psw.Elapsed.TotalMilliseconds;
            }

            // With several runs the first one (JIT, cold caches) is reported apart from the steady-state statistics.
            int skip = o.Repeat > 1 ? 1 : 0;
            var lw = layoutMs.Skip(skip).ToList();
            var rw = rasterMs.Skip(skip).ToList();
            var pw = labelMs.Skip(skip).ToList();
            var tw = totalMs.Skip(skip).ToList();
            var summary = new JsonLine()
                .Str("kind", "treemap")
                .Str("path", path)
                .Num("width", o.Width)
                .Num("height", o.Height)
                .Str("mode", o.Weight.ToString().ToLowerInvariant())
                .Str("shading", o.Shading.ToString().ToLowerInvariant())
                .Str("layout", o.Layout == TreemapLayoutMode.Nested ? "nested" : "leaves")
                .Num("nodes", store.NodeCount)
                .Num("scanMs", scan.Session.Elapsed.ElapsedMilliseconds)
                .Dbl("colorMs", colorMs, "0.00")
                .Num("runs", o.Repeat)
                .Bool("vector", renderer.UsesVectorPath)
                .Num("rects", last.Count)
                .Num("leaves", leaves)
                .Num("containers", containers)
                .Num("smallItems", small)
                .Num("smallItemsMerged", smallMerged)
                .Num("freeSpace", free)
                .Num("collapsed", collapsed)
                .Num("truncatedRects", truncated)
                .Bool("layoutTruncated", last.IsTruncated)
                .Dbl("firstRunMs", totalMs[0], "0.000")
                .Dbl("layoutMsMin", Stats.Min(lw), "0.000")
                .Dbl("layoutMsMedian", Stats.Median(lw), "0.000")
                .Dbl("rasterMsMin", Stats.Min(rw), "0.000")
                .Dbl("rasterMsMedian", Stats.Median(rw), "0.000")
                .Dbl("labelMsMedian", Stats.Median(pw), "0.000")
                .Dbl("totalMsMin", Stats.Min(tw), "0.000")
                .Dbl("totalMsMedian", Stats.Median(tw), "0.000")
                .Dbl("totalMsMax", Stats.Max(tw), "0.000")
                .Num("labels", labels.Count);
            if (o.PngPath != null) summary.Str("png", o.PngPath).Dbl("pngMs", pngMs, "0.0");
            summary.Print();
            return 0;
        }
        finally
        {
            last?.Release();
        }
    }

    /// <summary>Approximate label width in pixels (names are measured by length; the UI measures real text).</summary>
    private static float MeasureLabel(NodeStore store, in TmRect r) => r.Kind switch
    {
        TmKind.SmallItems => 14 * CharWidthPx,
        TmKind.FreeSpace => 9 * CharWidthPx,
        _ => r.Node == TmRect.NoNode ? 0 : Math.Max(1, store.GetName(r.Node).Length) * CharWidthPx,
    };
}
