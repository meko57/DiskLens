using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DiskLens.App.Controls.Treemap;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Theming;
using DiskLens.Core.Format;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Treemap;

namespace DiskLens.App.Tests;

/// <summary>
/// A store with a single-child folder chain, a tiny folder and a folder of thousands of tiny files:
/// <code>
/// Y:\
///   game\ engine\ bin\   core.dll 45000, tool.exe 15000        = 60000 (game → engine → bin: one child each)
///   big.iso 20000
///   many\   readme.md 3000, 6000 × fNNNN.log (2 bytes each)    = 15000 (the .log files merge into "N small items")
///   docs\   b.txt 20, a.txt 30 (in that order)                 = 50    (too small to nest: one folder tile)
/// </code>
/// </summary>
internal sealed class PolishFixture : IDisposable
{
    public const int TinyFiles = 6000;
    public NodeStore Store { get; }
    public uint Game, Engine, Bin, Many, Docs, Big, Core, Tool, Readme, A, B, FirstLog;

    public PolishFixture(bool finalize = true, int extraDepth = 0)
    {
        Store = new NodeStore(@"Y:\", 1u << 16);
        Store.CreateRoot(FileAttr.Directory, mtime: 10);
        var names = new NameStore.Writer(Store.Names);
        using var batch = new DirectoryBatch();

        batch.Clear();
        Dir(batch, "game");
        Dir(batch, "many");
        Dir(batch, "docs");
        File(batch, "big.iso", 20_000);
        var root = DirectoryPublisher.Publish(Store, NodeStore.RootDir, batch, names, dedupHardLinks: false);
        Game = root.FirstNode;
        Many = root.FirstNode + 1;
        Docs = root.FirstNode + 2;
        Big = root.FirstNode + 3;
        uint gameDir = root.FirstChildDir, manyDir = root.FirstChildDir + 1, docsDir = root.FirstChildDir + 2;

        batch.Clear();
        Dir(batch, "engine");
        var game = DirectoryPublisher.Publish(Store, gameDir, batch, names, dedupHardLinks: false);
        Engine = game.FirstNode;

        batch.Clear();
        Dir(batch, "bin");
        var engine = DirectoryPublisher.Publish(Store, game.FirstChildDir, batch, names, dedupHardLinks: false);
        Bin = engine.FirstNode;
        uint binDir = engine.FirstChildDir;

        // Optional extra single-child levels below bin (depth-bound tests of the source walk).
        for (int i = 0; i < extraDepth; i++)
        {
            batch.Clear();
            Dir(batch, "d" + i.ToString(CultureInfo.InvariantCulture));
            binDir = DirectoryPublisher.Publish(Store, binDir, batch, names, dedupHardLinks: false).FirstChildDir;
        }

        batch.Clear();
        File(batch, "core.dll", 45_000);
        File(batch, "tool.exe", 15_000);
        var bin = DirectoryPublisher.Publish(Store, binDir, batch, names, dedupHardLinks: false);
        Core = bin.FirstNode;
        Tool = bin.FirstNode + 1;

        batch.Clear();
        File(batch, "readme.md", 3000);
        for (int i = 0; i < TinyFiles; i++) File(batch, "f" + i.ToString("D4", CultureInfo.InvariantCulture) + ".log", 2);
        var many = DirectoryPublisher.Publish(Store, manyDir, batch, names, dedupHardLinks: false);
        Readme = many.FirstNode;
        FirstLog = many.FirstNode + 1;

        batch.Clear();
        File(batch, "b.txt", 20);
        File(batch, "a.txt", 30);
        var docs = DirectoryPublisher.Publish(Store, docsDir, batch, names, dedupHardLinks: false);
        B = docs.FirstNode;
        A = docs.FirstNode + 1;

        if (finalize) StoreFinalizer.Finalize(Store);
    }

    private static void Dir(DirectoryBatch b, string name)
    {
        ref var e = ref b.Add(name);
        e.Flags = NodeFlags.IsDir;
        e.Attributes = FileAttr.Directory;
    }

    private static void File(DirectoryBatch b, string name, long size)
    {
        ref var e = ref b.Add(name);
        e.Size = size;
        e.Alloc = (size + 4095) / 4096 * 4096;
        e.MTime = 100;
        e.Attributes = FileAttr.Archive;
    }

    public void Dispose() => Store.Dispose();
}

/// <summary>Treemap UX polish in the real control: tinted folder tiles, merged header chains, textured small items.</summary>
public class TreemapPolishTests
{
    private static Form OffscreenForm(Size client) => new()
    {
        StartPosition = FormStartPosition.Manual,
        Location = new Point(-20000, -20000),
        ClientSize = client,
        ShowInTaskbar = false,
        FormBorderStyle = FormBorderStyle.None,
    };

    private static bool Settled(TreemapControl tm, uint root) =>
        !tm.IsRenderBusy && tm.CurrentFrameTag is { Complete: true } tag && tag.Root == root && tag.Weight == TreemapWeight.Size;

    private static int RectOf(TreemapLayout l, uint node)
    {
        Assert.True(l.TryGetRect(node, out int i), "no tile for node " + node.ToString(CultureInfo.InvariantCulture));
        return i;
    }

    [Fact]
    public void Folder_tiles_are_tinted_chains_share_one_header_and_small_items_are_textured()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            using var t = new PolishFixture();
            var s = t.Store;
            var lease = new StoreLease(s, initialRefs: 2); // the fixture disposes the store
            var selection = new SelectionService();
            var view = new ViewOptions();
            using var form = OffscreenForm(new Size(640, 420));
            var tm = new TreemapControl(selection, view) { Dock = DockStyle.Fill };
            tm.ApplySettings(new TreemapViewSettings { Legend = false });
            form.Controls.Add(tm);
            form.Show();
            tm.SetStore(lease, null);
            selection.Reset(new StoreTopology(s));
            Assert.True(TreemapControlTests.PumpUntil(() => Settled(tm, NodeStore.RootNode)), "no complete frame");
            var frame = tm.CurrentFrame!;
            var layout = frame.Layout!;

            // 1) docs is one folder tile, tinted by its dominant file (a.txt), not the plain folder gray.
            int docs = RectOf(layout, t.Docs);
            ref readonly TmRect rd = ref layout[docs];
            Assert.True((rd.Flags & TmRectFlags.CollapsedContainer) != 0);
            Assert.True(rd.HasDominantKey);
            Assert.Equal(s.ExtId[t.A], rd.ColorKey);
            var (dx0, dy0, dx1, dy1) = TreemapRenderer.GetPixelBounds(rd, frame.Width, frame.Height);
            Assert.Equal(docs, frame.HitTest((dx0 + dx1) / 2, (dy0 + dy1) / 2)); // a visible tile of its own
            uint px = frame.GetPixelRow((dy0 + dy1) / 2)[(dx0 + dx1) / 2];
            uint tint = tm.Colors.GetFolderTint(rd.ColorKey);
            Assert.NotEqual(tm.Colors.FolderLeaf, tm.Colors.GetTileColor(in rd));
            // Cushion shading scales the channels: their order is the tint's (the plain folder gray is bluish).
            Assert.Equal(((tint >> 16) & 0xFF) > (tint & 0xFF), ((px >> 16) & 0xFF) > (px & 0xFF));
            Assert.True(((tint >> 16) & 0xFF) > (tint & 0xFF), "the .txt hue is warm");
            // Legend weights stay real file weights: exact (ExtensionStats) for .txt, and the tile is not a file tile.
            Assert.Equal(50, tm.Legend.Single(li => li.ExtId == s.ExtId[t.A]).Weight);
            Assert.DoesNotContain(KeyWeights.FromLayout(layout), kw => kw.Key == s.ExtId[t.A]);

            // 2) game → engine → bin: one header with the joined path and bin's size; engine and bin have no frame.
            int game = RectOf(layout, t.Game), engine = RectOf(layout, t.Engine), bin = RectOf(layout, t.Bin);
            Assert.True(layout[game].HeaderPx > 0);
            Assert.True(layout[engine].IsChained && layout[bin].IsChained);
            Assert.Equal(0, layout[engine].HeaderPx + layout[engine].PadPx + layout[bin].HeaderPx + layout[bin].PadPx);
            Assert.Equal(bin, HitTester.ChainTail(layout, game));
            Assert.Equal(@"game\engine\bin · " + view.FormatSize(60_000), tm.LabelTextOf(game));
            Assert.Null(tm.LabelTextOf(engine));

            // The header means bin: hover (outline + tooltip), click selects it, double-click drills into it.
            var header = tm.PointOf(t.Game)!.Value;
            tm.HandleMouseMove(header);
            Assert.Equal(bin, tm.HoverRect);
            tm.ShowTip();
            Assert.StartsWith(@"Y:\game\engine\bin", tm.TooltipText, StringComparison.Ordinal);
            tm.HandleClick(header, MouseButtons.Left);
            Assert.Equal(t.Bin, selection.Selection);
            Assert.Equal(bin, tm.SelectionRect);
            // game's own frame (its left padding) still selects game.
            var (gx0, gy0, _, gy1) = TreemapRenderer.GetPixelBounds(layout[game], frame.Width, frame.Height);
            tm.HandleClick(new Point(gx0 + 1, (gy0 + gy1) / 2), MouseButtons.Left);
            Assert.Equal(t.Game, selection.Selection);

            // 3) many's 6000 tiny .log files: one textured tile, tinted, labeled with count and total size.
            int small = Enumerable.Range(0, layout.Count).Single(i => layout[i].Kind == TmKind.SmallItems && layout[i].Node == t.Many);
            ref readonly TmRect rs = ref layout[small];
            Assert.Equal(PolishFixture.TinyFiles, rs.ItemCount);
            Assert.True((rs.Flags & TmRectFlags.Textured) != 0, $"{rs.W}x{rs.H}");
            Assert.True(rs.HasDominantKey);
            Assert.Equal(s.ExtId[t.FirstLog], rs.ColorKey);
            Assert.Equal(Loc.F(S.TmSmallItems, SizeFormatter.FormatCount(PolishFixture.TinyFiles, Loc.Culture)) + " · " + view.FormatSize(12_000),
                tm.LabelTextOf(small));
            // A click there still selects the folder, and a double-click drills into it.
            var (sx0, sy0, sx1, sy1) = TreemapRenderer.GetPixelBounds(rs, frame.Width, frame.Height);
            tm.HandleClick(new Point((sx0 + sx1) / 2, (sy0 + sy1) / 2), MouseButtons.Left);
            Assert.Equal(t.Many, selection.Selection);

            // Double-click on the chain header drills straight to bin.
            tm.HandleDoubleClick(header);
            Assert.Equal(t.Bin, selection.TreemapRoot);
            Assert.True(TreemapControlTests.PumpUntil(() => Settled(tm, t.Bin)), "no frame for bin");
            tm.SetStore(null, null);
            form.Close();
        });
    }

    [Fact]
    public void NodeStore_source_dominant_key_sorted_unsorted_filecount_and_depth_bound()
    {
        using (var t = new PolishFixture())
        {
            var s = t.Store;
            var size = new NodeStoreTreemapSource(s, TreemapWeight.Size);
            Assert.Equal(s.ExtId[t.Core], size.DominantColorKey(t.Game));
            Assert.Equal(s.ExtId[t.Core], size.DominantColorKey(NodeStore.RootNode));
            Assert.Equal(s.ExtId[t.Readme], size.DominantColorKey(t.Many));
            Assert.Equal(s.ExtId[t.A], size.DominantColorKey(t.Docs));
            var alloc = new NodeStoreTreemapSource(s, TreemapWeight.Allocated);
            Assert.Equal(s.ExtId[t.Core], alloc.DominantColorKey(t.Game));
            // File counts: many holds the most files, and each of its files counts 1 (the first, largest one wins ties).
            var count = new NodeStoreTreemapSource(s, TreemapWeight.FileCount);
            Assert.Equal(s.ExtId[t.Readme], count.DominantColorKey(NodeStore.RootNode));

            // No allocation per call (it runs for every folder tile of every frame).
            long before = GC.GetAllocatedBytesForCurrentThread();
            int sum = 0;
            for (int i = 0; i < 10_000; i++) sum += size.DominantColorKey(t.Game) + count.DominantColorKey(t.Docs);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.True(sum > 0);
        }

        // While scanning (not finalized) child blocks keep their publication order: b.txt (20) comes before a.txt (30).
        using (var raw = new PolishFixture(finalize: false))
        {
            Assert.NotEqual(StorePhase.Complete, raw.Store.Phase);
            var src = new NodeStoreTreemapSource(raw.Store, TreemapWeight.Size);
            Assert.Equal(raw.Store.ExtId[raw.A], src.DominantColorKey(raw.Docs));
        }

        // Bounded walk: bin sits 2 levels below game; with 61 more levels the file is at the bound, with 62 beyond it.
        using (var deep = new PolishFixture(extraDepth: TreemapLayoutBuilder.DominantKeyMaxDepth - 3))
        {
            var src = new NodeStoreTreemapSource(deep.Store, TreemapWeight.Size);
            Assert.Equal(deep.Store.ExtId[deep.Core], src.DominantColorKey(deep.Game));
        }
        using (var tooDeep = new PolishFixture(extraDepth: TreemapLayoutBuilder.DominantKeyMaxDepth - 2))
        {
            var src = new NodeStoreTreemapSource(tooDeep.Store, TreemapWeight.Size);
            Assert.Equal(TreemapLayoutBuilder.NoColorKey, src.DominantColorKey(tooDeep.Game));
        }
    }
}
