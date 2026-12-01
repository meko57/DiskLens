using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using DiskLens.App.Controls;
using DiskLens.App.Controls.Treemap;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Theming;
using DiskLens.App.Views;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Treemap;

namespace DiskLens.App.Tests;

/// <summary>The real TreemapControl (and the integration UX fixes) on an STA thread against the fixture store.</summary>
public class TreemapControlTests
{
    internal static void RunSta(Action body, int timeoutSeconds = 90)
    {
        ExceptionDispatchInfo? error = null;
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(timeoutSeconds)), "STA body timed out");
        error?.Throw();
    }

    internal static bool PumpUntil(Func<bool> done, int timeoutMs = 8000)
    {
        long end = Environment.TickCount64 + timeoutMs;
        while (!done())
        {
            if (Environment.TickCount64 > end) return false;
            Application.DoEvents();
            Thread.Sleep(5);
        }
        return true;
    }

    private static Form OffscreenForm(Size client) => new()
    {
        StartPosition = FormStartPosition.Manual,
        Location = new Point(-20000, -20000),
        ClientSize = client,
        ShowInTaskbar = false,
        FormBorderStyle = FormBorderStyle.None,
    };

    private static bool Settled(TreemapControl tm, uint root, TreemapWeight weight = TreemapWeight.Size) =>
        !tm.IsRenderBusy && tm.CurrentFrameTag is { Complete: true } tag && tag.Root == root && tag.Weight == weight;

    [Fact]
    public void Treemap_renders_hit_tests_drills_and_goes_back()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            using var t = new FixtureTree();
            var lease = new StoreLease(t.Store, initialRefs: 2); // the fixture disposes the store
            var selection = new SelectionService();
            var view = new ViewOptions();
            using var form = OffscreenForm(new Size(640, 420));
            var tm = new TreemapControl(selection, view) { Dock = DockStyle.Fill };
            tm.ApplySettings(new TreemapViewSettings { Legend = false });
            form.Controls.Add(tm);
            form.Show();

            tm.SetStore(lease, null); // no volume: no free-space tile
            selection.Reset(new StoreTopology(t.Store));
            Assert.True(PumpUntil(() => Settled(tm, NodeStore.RootNode)), "no complete frame");
            var frame = tm.CurrentFrame!;
            Assert.Equal(tm.ClientSize, new Size(frame.Width, frame.Height));
            var layout = frame.Layout!;
            Assert.Equal(8860, layout.TotalWeight);
            foreach (uint n in new[] { t.Big, t.A, t.B, t.C, t.R1, t.R2 })
                Assert.True(layout.TryGetRect(n, out _), "tile missing for " + t.Store.GetNameString(n));
            // Exact colors from ExtensionStats: the largest extension (bin) has the first hue.
            Assert.Equal(t.Store.ExtId[t.A], tm.Colors.TopKeys[0]);
            Assert.Equal(ColorMap.GetPaletteColor(0, TreemapTheme.Light) | 0xFF000000u, (uint)tm.GetSwatchColor(t.Store.ExtId[t.A]).ToArgb());
            Assert.True(tm.LabelCount > 0, "labels drawn");

            // Single click selects (and outlines) only.
            var pA = tm.PointOf(t.A)!.Value;
            tm.HandleClick(pA, MouseButtons.Left);
            Assert.Equal(t.A, selection.Selection);
            Assert.Equal(NodeStore.RootNode, selection.TreemapRoot);
            Assert.True(tm.SelectionRect > 0);
            Assert.Equal(t.A, layout[tm.SelectionRect].Node);

            // Hover + tooltip (path, sizes, type), drawn over the cached frame.
            int framesBefore = tm.FramesShown;
            tm.HandleMouseMove(tm.PointOf(t.R1)!.Value);
            Assert.Equal(t.R1, layout[tm.HoverRect].Node);
            tm.ShowTip();
            Assert.Contains(@"X:\r1.dat", tm.TooltipText, StringComparison.Ordinal);
            Assert.Contains("Boyut: ", tm.TooltipText, StringComparison.Ordinal);
            Assert.Contains("Ayrılan: ", tm.TooltipText, StringComparison.Ordinal);
            Assert.Contains("% üst: ", tm.TooltipText, StringComparison.Ordinal);
            Assert.Equal(framesBefore, tm.FramesShown); // no re-render for overlays

            // Right click: selects and asks for the shared context menu.
            uint menuNode = NodeStore.None;
            tm.ContextMenuRequested += (_, n, _) => menuNode = n;
            tm.HandleClick(tm.PointOf(t.Small)!.Value, MouseButtons.Right);
            Assert.Equal(t.Small, menuNode);
            Assert.Equal(t.Small, selection.Selection);

            // Double click drills (file → its folder) and pushes history; the treemap re-renders for the new root.
            tm.HandleDoubleClick(pA);
            Assert.Equal(t.Big, selection.TreemapRoot);
            Assert.Equal(t.A, selection.Selection);
            Assert.True(PumpUntil(() => Settled(tm, t.Big)), "no frame for the drilled root");
            Assert.False(tm.CurrentFrame!.Layout!.TryGetRect(t.R1, out _));
            Assert.True(tm.CurrentFrame!.Layout!.TryGetRect(t.C, out _));

            // Back returns to the previous root (served from the layout cache).
            Assert.True(selection.Back());
            Assert.True(PumpUntil(() => Settled(tm, NodeStore.RootNode)), "no frame after Back");

            // Enter on a selected folder drills too.
            selection.SelectFromTreemap(t.Big, TreemapHitKind.Node);
            tm.Focus();
            var enter = typeof(Control).GetMethod("OnKeyDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            enter.Invoke(tm, [new KeyEventArgs(Keys.Enter)]);
            Assert.Equal(t.Big, selection.TreemapRoot);
            selection.Back();

            // Extension highlight is composed from the frame without re-rendering.
            Assert.True(PumpUntil(() => Settled(tm, NodeStore.RootNode)));
            int frames = tm.FramesShown;
            selection.HighlightExtension(t.Store.ExtId[t.C]);
            Application.DoEvents();
            Assert.Equal(frames, tm.FramesShown);
            Assert.Equal(t.Store.ExtId[t.C], tm.HighlightedExtension);
            using (var bmp = tm.Snapshot())
            {
                var colors = new HashSet<int>();
                for (int y = 0; y < bmp.Height; y += 7)
                    for (int x = 0; x < bmp.Width; x += 7) colors.Add(bmp.GetPixel(x, y).ToArgb());
                Assert.True(colors.Count > 20, "the snapshot shows a shaded treemap");
            }
            selection.HighlightExtension(-1);

            // Mode change → re-layout with file-count weights.
            view.SetMode(ViewMode.FileCount);
            Assert.True(PumpUntil(() => Settled(tm, NodeStore.RootNode, TreemapWeight.FileCount)), "no file-count frame");
            Assert.Equal(6, tm.CurrentFrame!.Layout!.TotalWeight);
            view.SetMode(ViewMode.Size);
            Assert.True(PumpUntil(() => Settled(tm, NodeStore.RootNode)));

            // Resize: the stale frame is stretched (hit tests scale), then a new frame of the new size arrives.
            form.ClientSize = new Size(500, 360);
            Application.DoEvents();
            Assert.True(PumpUntil(() => tm.CurrentFrame is { Width: 500, Height: 360 } && !tm.IsRenderBusy), "no frame after resize");

            // Detach: the frame is dropped; the store is released once the runner is idle.
            tm.SetStore(null, null);
            Assert.Null(tm.CurrentFrame);
            using (tm.Snapshot()) { } // placeholder paint path
            form.Close();
        });
    }

    [Fact]
    public void Treemap_free_space_tile_and_legend_highlight()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Dark);
            try
            {
                using var t = new FixtureTree();
                var lease = new StoreLease(t.Store, initialRefs: 2);
                var selection = new SelectionService();
                var view = new ViewOptions();
                using var form = OffscreenForm(new Size(700, 480));
                var tm = new TreemapControl(selection, view) { Dock = DockStyle.Fill };
                form.Controls.Add(tm);
                form.Show();
                tm.ApplyTheme(ThemeManager.Current);
                // X:\ is the volume root here: a free-space tile of the volume's free bytes is laid out at the root.
                tm.SetStore(lease, new VolumeInfo { RootPath = @"X:\", FileSystem = "NTFS", FreeBytes = 8860 });
                selection.Reset(new StoreTopology(t.Store));
                Assert.True(PumpUntil(() => Settled(tm, NodeStore.RootNode)), "no frame");
                var layout = tm.CurrentFrame!.Layout!;
                Assert.Equal(2 * 8860, layout.TotalWeight);
                Assert.Contains(layout.Rects.ToArray(), r => r.Kind == TmKind.FreeSpace);
                Assert.Equal(TreemapTheme.Dark, tm.Colors.Theme);

                // The free-space tile is never selectable.
                var free = layout.Rects.ToArray().First(r => r.Kind == TmKind.FreeSpace);
                var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(free, tm.CurrentFrame.Width, tm.CurrentFrame.Height);
                uint before = selection.Selection;
                tm.HandleClick(new Point((x0 + x1) / 2, (y0 + y1) / 2), MouseButtons.Left);
                Assert.Equal(before, selection.Selection);

                // Legend: entries with sizes; a click highlights that extension (same as File Types), again clears.
                Assert.Equal(4, tm.Legend.Count);
                var b0 = tm.LegendItemBounds(0);
                Assert.False(b0.IsEmpty, "legend shown");
                var center = new Point(b0.X + b0.Width / 2, b0.Y + b0.Height / 2);
                tm.HandleClick(center, MouseButtons.Left);
                Assert.Equal(tm.Legend[0].ExtId, selection.HighlightedExtension);
                Assert.Equal(NodeStore.RootNode, selection.TreemapRoot); // a legend click is not a tile click
                tm.HandleClick(center, MouseButtons.Left);
                Assert.Equal(-1, selection.HighlightedExtension);

                // Allocated mode keeps the tile; file-count mode drops it.
                view.SetMode(ViewMode.FileCount);
                Assert.True(PumpUntil(() => Settled(tm, NodeStore.RootNode, TreemapWeight.FileCount)));
                Assert.DoesNotContain(tm.CurrentFrame!.Layout!.Rects.ToArray(), r => r.Kind == TmKind.FreeSpace);
                tm.SetStore(null, null);
                form.Close();
            }
            finally { ThemeManager.Initialize(ThemeMode.Light); }
        });
    }

    [Fact]
    public void Live_relayout_rule_is_visible_change_or_one_percent()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var t = new FixtureTree();
            var lease = new StoreLease(t.Store, initialRefs: 2);
            var selection = new SelectionService();
            using var form = OffscreenForm(new Size(600, 400));
            var tm = new TreemapControl(selection, new ViewOptions()) { Dock = DockStyle.Fill };
            form.Controls.Add(tm);
            form.Show();
            tm.SetStore(lease, null);
            selection.Reset(new StoreTopology(t.Store));
            Assert.True(PumpUntil(() => Settled(tm, NodeStore.RootNode)));
            var s = t.Store;
            var layout = tm.CurrentFrame!.Layout!;
            uint bigDir = s.DirIdOf[t.Big], emptyDir = s.DirIdOf[t.Empty];
            Assert.True(layout.TryGetRect(t.Big, out int bi) && layout[bi].Kind == TmKind.Container);
            Assert.False(layout.TryGetRect(t.Empty, out _)); // weight 0: not visible

            // A change inside a visible (expanded) folder relayouts; one in an invisible folder does not.
            Assert.True(tm.NeedsLiveRelayout(s, layout, TreemapWeight.Size, [bigDir]));
            Assert.False(tm.NeedsLiveRelayout(s, layout, TreemapWeight.Size, [emptyDir]));
            // A tiny weight change elsewhere stays below 1 % of the root.
            s.Lock.EnterWriteLock();
            try { StoreMutator.UpdateFile(s, t.C, 3001, 4096, 1000, Core.Interop.FileAttr.Archive); s.BumpVersion(); }
            finally { s.Lock.ExitWriteLock(); }
            Assert.False(tm.NeedsLiveRelayout(s, layout, TreemapWeight.Size, [emptyDir]));
            // More than 1 % of the root weight relayouts.
            s.Lock.EnterWriteLock();
            try { StoreMutator.UpdateFile(s, t.C, 3500, 4096, 1000, Core.Interop.FileAttr.Archive); s.BumpVersion(); }
            finally { s.Lock.ExitWriteLock(); }
            Assert.True(tm.NeedsLiveRelayout(s, layout, TreemapWeight.Size, [emptyDir]));
            tm.SetStore(null, null);
            form.Close();
        });
    }

    [Fact]
    public void Info_bar_is_an_overlay_that_never_moves_the_workspace()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var form = OffscreenForm(new Size(800, 500));
            var workspace = new Panel { Dock = DockStyle.Fill };
            var status = new StatusStrip();
            var bar = new InfoBar();
            form.Controls.Add(workspace);
            form.Controls.Add(status);
            form.Controls.Add(bar);
            bar.LayoutRequested += () => bar.SetBounds(0, status.Top - bar.BarHeight, form.ClientSize.Width, bar.BarHeight);
            bar.BringToFront(); // the owner keeps the overlay above the workspace
            form.Show();
            bar.Prewarm();
            var before = workspace.Bounds;
            int clicked = 0;
            bar.ShowNotice("k", "Bir not", warning: true, ("Eylem", () => clicked++));
            Application.DoEvents();
            Assert.True(bar.Visible);
            Assert.Equal(before, workspace.Bounds); // no reflow (the docked bar moved the whole workspace)
            Assert.Equal(status.Top, bar.Bounds.Bottom);
            Assert.Empty(bar.Controls); // one owner-drawn window, no child windows to create
            Assert.Equal("Bir not", bar.Message);
            bar.InvokeAction(0);
            Assert.Equal(1, clicked);
            bar.ShowNotice("k2", "İkinci", warning: false);
            Assert.Equal("k2", bar.CurrentKey);
            bar.HideIf("k");
            Assert.True(bar.Visible);
            bar.HideIf("k2");
            Assert.False(bar.Visible);
            Assert.Equal(before, workspace.Bounds);
            form.Close();
        });
    }

    [Fact]
    public void Heartbeat_toggle_never_runs_two_pingers()
    {
        RunSta(() =>
        {
            using var form = OffscreenForm(new Size(200, 100));
            var hb = new HeartbeatOverlay();
            form.Controls.Add(hb);
            form.Show();
            for (int i = 0; i < 5; i++)
            {
                hb.Toggle(); // on
                hb.Toggle(); // off
            }
            hb.Toggle(); // on
            Assert.True(PumpUntil(() => hb.AlivePingers == 1, 2000), "pingers alive: " + hb.AlivePingers);
            Thread.Sleep(60);
            Application.DoEvents();
            Assert.Equal(1, hb.AlivePingers);
            hb.Toggle();
            Assert.True(PumpUntil(() => hb.AlivePingers == 0, 2000));
            form.Close();
        });
    }

    [Fact]
    public void File_types_percent_follows_the_view_mode_and_swatches_come_from_the_treemap()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var t = new FixtureTree();
            var lease = new StoreLease(t.Store, initialRefs: 2);
            var view = new ViewOptions();
            using var icons = new IconCache(null);
            using var form = OffscreenForm(new Size(600, 300));
            var ext = new ExtensionStatsView(view, icons) { Dock = DockStyle.Fill };
            form.Controls.Add(ext);
            form.Show();
            ext.SetContext(lease, NodeStore.RootNode);
            ext.IsActive = true;
            Assert.True(PumpUntil(() => ext.Rows.Count == 4), "file types");
            var bin = ext.Rows.First(r => r.Extension == "bin");
            Assert.Equal(5000 / 8860.0, ext.ShareOf(in bin), 6);
            view.SetMode(ViewMode.Allocated);
            Assert.Equal(8192 / (8192.0 + 5 * 4096), ext.ShareOf(in bin), 6);
            view.SetMode(ViewMode.FileCount);
            Assert.Equal(1 / 6.0, ext.ShareOf(in bin), 6);
            view.SetMode(ViewMode.Percent);
            Assert.Equal(5000 / 8860.0, ext.ShareOf(in bin), 6);

            var asked = new List<ushort>();
            ext.SwatchColor = id => { asked.Add(id); return Color.Red; };
            using var bmp = new Bitmap(ext.Width, ext.Height);
            ext.DrawToBitmap(bmp, new Rectangle(Point.Empty, ext.Size));
            Assert.Contains(bin.ExtId, asked);
            form.Close();
        });
    }
}
