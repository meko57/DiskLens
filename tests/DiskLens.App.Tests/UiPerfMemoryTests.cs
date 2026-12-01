using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using DiskLens.App.Controls;
using DiskLens.App.Controls.Treemap;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Startup;
using DiskLens.App.Theming;
using DiskLens.App.Views;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Core.Stats;
using DiskLens.Treemap;

namespace DiskLens.App.Tests;

/// <summary>Wave 5: UI stall fixes (icons, paint buffer, warm-up) and memory trims (pool, minimize, stats, trim).</summary>
public class UiPerfMemoryTests
{
    private static void RunSta(Action body, int timeoutSeconds = 90)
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

    private static bool PumpUntil(Func<bool> done, int timeoutMs = 8000)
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

    [Fact]
    public void Icon_cache_draws_from_its_own_image_list_and_looks_up_type_names_separately()
    {
        RunSta(() =>
        {
            var icons = new IconCache(null);
            try
            {
                Assert.True(PumpUntil(() => icons.FolderIcon >= 0 && icons.FileIcon >= 0), "folder/file icons");
                Assert.True(icons.HasIcons);
                int unknown = -2;
                Assert.True(PumpUntil(() => (unknown = icons.GetFileIcon("zz-unknown-ext")) >= 0), "generic icon");
                Assert.True(icons.IconSize >= 16);

                // Drawn from the private list: the pixels change, and the index is the private one (dense, from 0).
                Assert.InRange(icons.FolderIcon, 0, 16);
                using var bmp = new Bitmap(40, 20, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    nint hdc = g.GetHdc();
                    try
                    {
                        icons.Draw(hdc, icons.FolderIcon, 0, 0);
                        icons.Draw(hdc, IconCache.Pending, 20, 0); // pending / unavailable: nothing drawn, no failure
                    }
                    finally { g.ReleaseHdc(hdc); }
                }
                bool drawn = false;
                for (int y = 0; y < 16 && !drawn; y++)
                    for (int x = 0; x < 16 && !drawn; x++)
                        drawn = bmp.GetPixel(x, y).ToArgb() != Color.White.ToArgb();
                Assert.True(drawn, "the folder icon was not drawn");
                for (int x = 20; x < 40; x++) Assert.Equal(Color.White.ToArgb(), bmp.GetPixel(x, 8).ToArgb());

                // Type names are their own lookup (no icon extraction for File Types rows).
                Assert.True(PumpUntil(() => icons.TryGetTypeName("txt", out _)), "type name");
                Assert.True(icons.TryGetTypeName("txt", out string type));
                Assert.False(string.IsNullOrEmpty(type));
                Assert.Equal(type, icons.GetTypeName("txt"));
            }
            finally
            {
                icons.Dispose();
            }
            Assert.True(PumpUntil(() => !icons.HasIcons), "the private list is destroyed on dispose");
        });
    }

    [Fact]
    public void Working_set_trim_drops_shared_pages_and_can_be_switched_off()
    {
        bool old = WorkingSetTrim.Enabled;
        try
        {
            WorkingSetTrim.Enabled = true;
            var (before, after, ms) = WorkingSetTrim.TrimSharedPages();
            Assert.True(before > 0);
            Assert.True(after < before, $"working set {before} -> {after}");
            Assert.True(ms >= 0);
            // Code still runs after the trim (pages come back on demand).
            Assert.Equal(6, Enumerable.Range(1, 3).Sum());

            WorkingSetTrim.Enabled = false;
            var off = WorkingSetTrim.TrimSharedPages();
            Assert.Equal(off.Before, off.After);
            Assert.Equal(0, off.Ms);
        }
        finally
        {
            WorkingSetTrim.Enabled = old;
        }
    }

    [Fact]
    public void No_trim_switch_parses_and_round_trips_as_a_test_switch()
    {
        var cl = CommandLine.Parse(["--no-trim", @"C:\"]);
        Assert.True(cl.NoTrim);
        Assert.Empty(cl.Errors);
        Assert.Contains("--no-trim", CommandLine.ToArgumentList(cl, includeTestSwitches: true));
        Assert.DoesNotContain("--no-trim", CommandLine.ToArgumentList(cl));
        Assert.False(CommandLine.Parse([@"C:\"]).NoTrim);
    }

    [Fact]
    public void Extension_stats_are_shared_for_a_complete_store_only()
    {
        ExtensionStatsCache.Clear();
        using (var t = new FixtureTree())
        {
            t.Store.Phase = StorePhase.Complete;
            t.Store.Lock.EnterReadLock();
            ExtensionStat[] a, b, sub;
            try
            {
                a = ExtensionStatsCache.Get(t.Store, NodeStore.RootNode);
                b = ExtensionStatsCache.Get(t.Store, NodeStore.RootNode);
                sub = ExtensionStatsCache.Get(t.Store, t.Big);
            }
            finally { t.Store.Lock.ExitReadLock(); }
            Assert.Same(a, b);
            Assert.NotSame(a, sub);
            Assert.Equal(ExtensionStats.Compute(t.Store, NodeStore.RootNode).Select(s => (s.ExtId, s.Size, s.Count)),
                a.Select(s => (s.ExtId, s.Size, s.Count)));

            t.Store.BumpVersion(); // live batch
            t.Store.Lock.EnterReadLock();
            try { Assert.NotSame(a, ExtensionStatsCache.Get(t.Store, NodeStore.RootNode)); }
            finally { t.Store.Lock.ExitReadLock(); }
        }
        using (var scanning = new FixtureTree(finalize: false))
        {
            scanning.Store.Phase = StorePhase.Scanning; // sizes change without version bumps: never cached
            Assert.NotSame(ExtensionStatsCache.Get(scanning.Store, NodeStore.RootNode), ExtensionStatsCache.Get(scanning.Store, NodeStore.RootNode));
        }
        ExtensionStatsCache.Clear();
    }

    [Fact]
    public void Treemap_gives_back_its_spare_buffer_and_frames_while_suspended()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            using var t = new FixtureTree();
            t.Store.Phase = StorePhase.Complete;
            var lease = new StoreLease(t.Store, initialRefs: 2);
            var selection = new SelectionService();
            using var form = OffscreenForm(new Size(480, 320));
            var tm = new TreemapControl(selection, new ViewOptions()) { Dock = DockStyle.Fill };
            form.Controls.Add(tm);
            form.Show();
            tm.SetStore(lease, null);
            selection.Reset(new StoreTopology(t.Store));
            bool Settled() => !tm.IsRenderBusy && tm.CurrentFrameTag is { Complete: true };
            Assert.True(PumpUntil(Settled), "no complete frame");

            // Two renders (resize) leave a spare buffer in the pool; a settled complete map frees it after the delay.
            form.ClientSize = new Size(500, 330);
            Assert.True(PumpUntil(() => Settled() && tm.CurrentFrame!.Width == tm.ClientSize.Width), "no frame after resize");
            Assert.True(PumpUntil(() => tm.PooledFrameBytes == 0, TreemapControl.PoolTrimDelayMs + 4000), "spare buffer kept");
            Assert.NotNull(tm.CurrentFrame);

            tm.Suspend();
            Assert.True(tm.IsSuspended);
            Assert.Null(tm.CurrentFrame);
            tm.RequestRender(); // ignored while suspended
            Assert.True(PumpUntil(() => !tm.IsRenderBusy && tm.PooledFrameBytes == 0), "buffers released");
            Application.DoEvents();
            Assert.Null(tm.CurrentFrame);
            using (var bmp = tm.Snapshot()) Assert.Equal(tm.ClientSize.Width, bmp.Width); // paints without a frame

            tm.Resume();
            Assert.False(tm.IsSuspended);
            Assert.True(PumpUntil(Settled), "no frame after resume");
            Assert.True(tm.CurrentFrame!.Layout!.Count > 3);
            tm.SetStore(null, null);
        });
    }

    [Fact]
    public void Tree_name_cell_draws_without_changing_the_graphics_clip()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var t = new FixtureTree();
            using var icons = new IconCache(null);
            var view = new ViewOptions();
            using var form = OffscreenForm(new Size(700, 300));
            var grid = new VirtualTreeGrid(view, icons) { Dock = DockStyle.Fill };
            form.Controls.Add(grid);
            form.Show();
            grid.SetStore(new StoreLease(t.Store, initialRefs: 2));
            grid.ExpandToLevel(4);
            Assert.True(grid.RowCount >= 8);
            using (var a = new Bitmap(grid.Width, grid.Height))
            using (var b = new Bitmap(grid.Width, grid.Height))
            {
                grid.DrawToBitmap(a, new Rectangle(Point.Empty, grid.Size));
                grid.DrawToBitmap(b, new Rectangle(Point.Empty, grid.Size)); // no clip state leaks from one paint into the next
                for (int y = 0; y < a.Height; y += 7)
                    for (int x = 0; x < a.Width; x += 7)
                        Assert.Equal(a.GetPixel(x, y), b.GetPixel(x, y));
            }

            // A Name column narrower than the indentation of the deepest rows: nothing is drawn past the column.
            grid.SetColumnState("Name", 40, visible: true, order: 0);
            grid.ApplyColumnStates();
            using var narrow = new Bitmap(grid.Width, grid.Height);
            grid.DrawToBitmap(narrow, new Rectangle(Point.Empty, grid.Size));
            int nameRight = grid.LogicalToDeviceUnits(40);
            for (int y = grid.LogicalToDeviceUnits(34); y < narrow.Height - 2; y++)
            {
                // The left part of the right-aligned Size column is plain row background: no bar, glyph or text spilled.
                var c0 = narrow.GetPixel(nameRight + 1, y);
                for (int x = nameRight + 1; x < nameRight + grid.LogicalToDeviceUnits(30); x++)
                    Assert.Equal(c0, narrow.GetPixel(x, y));
            }
            grid.SetStore(null);
        });
    }

    [Fact]
    public async Task Tree_paint_warmup_and_sort_warmup_run_off_the_ui_thread()
    {
        var fonts = new TreePaintWarmup.Fonts(SystemFonts.MessageBoxFont?.Name ?? "Segoe UI", 9f, Glyphs.FamilyName, 7f);
        await Task.Run(() => TreePaintWarmup.Run(fonts, CultureInfo.GetCultureInfo("tr-TR"), null)).WaitAsync(TimeSpan.FromSeconds(30));
        RowList.WarmUpSort();
    }

    [Fact]
    public void Main_window_suspends_the_views_while_minimized()
    {
        RunSta(() =>
        {
            using var data = new TempDir();
            using var tree = new TempDir();
            Directory.CreateDirectory(Path.Combine(tree.Path, "alpha"));
            File.WriteAllBytes(Path.Combine(tree.Path, "alpha", "a.bin"), new byte[50_000]);
            File.WriteAllBytes(Path.Combine(tree.Path, "b.txt"), new byte[2_000]);
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            var svc = new SettingsService(data.Path);
            var cl = CommandLine.Parse(["--no-trim", tree.Path]);
            var form = new MainForm(svc.Load(), svc, cl, single: null)
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-20000, -20000),
                ShellIntegrationSyncEnabled = false,
            };
            try
            {
                form.Show();
                Assert.True(PumpUntil(() => form.Scan.Session?.Phase == ScanPhase.Complete && form.Tree.RowCount > 1, 20_000), "scan");
                Assert.True(PumpUntil(() => form.Treemap.CurrentFrame != null && form.FileTypes.Rows.Count == 2, 8000), "views");
                Assert.True(form.FileTypes.IsActive);

                form.WindowState = FormWindowState.Minimized;
                Application.DoEvents();
                Assert.True(form.IsMinimized);
                Assert.True(form.Treemap.IsSuspended);
                Assert.Null(form.Treemap.CurrentFrame);
                Assert.False(form.FileTypes.IsActive);

                form.WindowState = FormWindowState.Normal;
                Application.DoEvents();
                Assert.False(form.IsMinimized);
                Assert.False(form.Treemap.IsSuspended);
                Assert.True(form.FileTypes.IsActive);
                Assert.True(PumpUntil(() => form.Treemap.CurrentFrame != null, 8000), "treemap after restore");

                // Seconds after the scan, one settle pass (full collection + shared-page trim) runs.
                Assert.True(PumpUntil(() => form.SettleCount >= 1, MainForm.SettleDelayMs + 8000), "no settle pass");
                Assert.Equal(1, form.SettleCount);
            }
            finally
            {
                form.Close();
                Application.DoEvents();
            }
        });
    }
}
