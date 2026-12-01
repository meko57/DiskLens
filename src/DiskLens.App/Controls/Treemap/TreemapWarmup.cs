using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Stats;
using DiskLens.Treemap;

namespace DiskLens.App.Controls.Treemap;

/// <summary>
/// Runs the whole treemap pipeline once on a tiny throwaway store, on a pool thread right after startup. ReadyToRun
/// cannot precompile the generic instantiations over the App's <see cref="NodeStoreTreemapSource"/> (or over the
/// Treemap assembly's structs used from here), and the first <c>Parallel.For</c> initializes the TPL; without this the
/// first frame of the first scan paid ~20 ms of JIT and initialization on the UI thread.
/// </summary>
internal static class TreemapWarmup
{
    private static int _done;

    public static void RunInBackground()
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return;
        Task.Run(Run);
    }

    internal static unsafe void Run()
    {
        try
        {
            // The category table (a FrozenDictionary over the Treemap assembly's enum: JIT-compiled, not precompiled) is
            // built here, not by the first File Types swatch: the warm-up store's extensions all get top-12 hues, so the
            // resolver was never called below and the first swatch paint built it on the UI thread (14–16 ms).
            _ = ExtensionCategories.Of("dll");
            using var store = new NodeStore(@"W:\", 4096);
            store.CreateRoot(FileAttr.Directory, mtime: 1);
            store.Dirs.Pending[NodeStore.RootDir] = 0;
            uint dir = store.DirIdOf[StoreMutator.AddDirectory(store, NodeStore.RootDir, "d", FileAttr.Directory, 1)];
            for (int i = 0; i < 24; i++)
                StoreMutator.AddFile(store, (i & 1) == 0 ? dir : NodeStore.RootDir, "f" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + (i % 3 == 0 ? ".bin" : ".txt"),
                    FileAttr.Archive, 1000 + i * 37, 4096, 1);
            // A single-child chain (c\c2), a folder too small to nest (tinted by its dominant file) and 600 tiny files that
            // merge into a textured "small items" tile: the polish paths get compiled here, not in the first real frame.
            uint chain = store.DirIdOf[StoreMutator.AddDirectory(store, NodeStore.RootDir, "c", FileAttr.Directory, 1)];
            uint chain2 = store.DirIdOf[StoreMutator.AddDirectory(store, chain, "c2", FileAttr.Directory, 1)];
            StoreMutator.AddFile(store, chain2, "x.bin", FileAttr.Archive, 9000, 12288, 1);
            uint tiny = store.DirIdOf[StoreMutator.AddDirectory(store, NodeStore.RootDir, "s", FileAttr.Directory, 1)];
            StoreMutator.AddFile(store, tiny, "y.txt", FileAttr.Archive, 300, 4096, 1);
            for (int i = 0; i < 600; i++)
                StoreMutator.AddFile(store, NodeStore.RootDir, "t" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".log", FileAttr.Archive, 2, 4096, 1);
            StoreFinalizer.Finalize(store);

            var weights = TreemapControl.ToKeyWeights(ExtensionStats.Compute(store, NodeStore.RootNode), TreemapWeight.Size);
            _ = TreemapControl.TopKeysOf(weights);
            var colors = ColorMap.Create(weights, ExtensionCategories.ResolverFor(store));
            _ = TreemapLegend.Build(colors, weights, store.Extensions);
            var options = new TreemapOptions { MinTilePx = 1, Brightness = 1.2f, TextureMinPx = 8 };
            var factory = LayoutFactories.FromSource(new NodeStoreTreemapSource(store, TreemapWeight.Size), NodeStore.RootNode, null, 0, 0, null);
            var builder = new TreemapLayoutBuilder();
            using var layout = factory(builder, new RenderRequest { Width = 96, Height = 64, Options = options, Colors = colors, Layout = factory }, CancellationToken.None);
            _ = KeyWeights.FromLayout(layout);
            const int W = 96, H = 64;
            uint[] pixels = new uint[W * H], ids = new uint[W * H], display = new uint[W * H];
            new TreemapRenderer().Render(layout, colors, options, pixels, ids, W, H, W, CancellationToken.None);
            fixed (uint* p = pixels, d = display, id = ids)
            {
                var src = new PixelTarget(p, W, id, W, W, H);
                var dst = new PixelTarget(d, W, null, 0, W, H);
                TreemapOverlay.Copy(src, dst);
                var mask = TreemapOverlay.BuildKeyMask(layout, [colors.TopKeys.Length > 0 ? colors.TopKeys[0] : (ushort)0]);
                TreemapOverlay.Highlight(src, dst, mask, 0.78f, 0xFFF2F2F2);
                _ = HitTester.HitTest(src, 3, 3);
            }
            var placements = new List<LabelPlacement>();
            new LabelPlanner().Plan(layout, colors, options, 15, (int i, in TmRect r) => 8, placements);
            _ = HitTester.FindRect(layout, store.NodeCount - 1, n => n == NodeStore.RootNode ? TmRect.NoNode : store.Parent[n]);
            _ = layout.TryGetRect(NodeStore.RootNode, out _);
            _ = HitTester.ResolveTarget(layout, 0, 1, 1);
            for (int i = 0; i < layout.Count; i++) _ = colors.GetTileColor(layout[i]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Diagnostics only: a failed warm-up just means the first frame is a little slower.
        }
    }
}
