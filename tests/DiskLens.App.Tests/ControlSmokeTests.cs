using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using DiskLens.App.Controls;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Views;
using DiskLens.Core.Model;

namespace DiskLens.App.Tests;

/// <summary>Drives the real WinForms controls (hidden, on an STA thread) against the fixture store.</summary>
public class ControlSmokeTests
{
    private static void RunSta(Action body)
    {
        ExceptionDispatchInfo? error = null;
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "STA body timed out");
        error?.Throw();
    }

    /// <summary>Pumps messages until <paramref name="done"/> or the timeout (Forms timers and BeginInvoke need a pump).</summary>
    private static bool PumpUntil(Func<bool> done, int timeoutMs = 5000)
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

    [Fact]
    public void Tree_grid_paints_reveals_sorts_and_selects()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var t = new FixtureTree();
            var view = new ViewOptions();
            using var icons = new IconCache(null);
            using var grid = new VirtualTreeGrid(view, icons) { Size = new Size(900, 400) };
            grid.CreateControl();
            var lease = new StoreLease(t.Store, initialRefs: 2); // never reaches 0 here; the fixture disposes
            grid.SetStore(lease);
            Assert.Equal(5, grid.RowCount);

            uint focused = NodeStore.None;
            grid.FocusedNodeChanged += (n, _) => focused = n;
            grid.RevealNode(t.C);
            Assert.Equal(t.C, grid.FocusedNode);
            Assert.Equal(NodeStore.None, focused); // programmatic reveal does not echo back
            Assert.Equal(new[] { t.C }, grid.SelectedNodes);

            grid.ExpandToLevel(3);
            Assert.True(grid.RowCount >= 8);
            grid.SetSort(TreeColumn.Name, descending: false);
            Assert.Equal(TreeColumn.Name, grid.Sort.Column);
            Assert.Equal(t.Big, grid.Rows.KeyAt(1));

            using var bmp = new Bitmap(grid.Width, grid.Height);
            grid.DrawToBitmap(bmp, new Rectangle(Point.Empty, grid.Size)); // full paint path incl. snapshot + icons
            view.SetMode(Settings.ViewMode.Percent);
            grid.OnViewOptionsChanged(false);
            grid.DrawToBitmap(bmp, new Rectangle(Point.Empty, grid.Size));
            Assert.NotEqual(bmp.GetPixel(5, 5), bmp.GetPixel(5, grid.Height - 5)); // header vs body painted

            // Columns: hide one and reset.
            grid.SetColumnState("Allocated", 90, visible: false, order: 2);
            grid.ApplyColumnStates();
            Assert.False(grid.Columns.First(c => c.Key == "Allocated").Visible);
            grid.ResetColumns();
            Assert.True(grid.Columns.First(c => c.Key == "Allocated").Visible);

            // A version bump (live update / recycle) rebuilds rows from the store.
            t.Store.Lock.EnterWriteLock();
            try { StoreMutator.Remove(t.Store, t.Sub); t.Store.BumpVersion(); }
            finally { t.Store.Lock.ExitWriteLock(); }
            grid.RefreshRows(resort: false);
            Assert.Equal(-1, grid.Rows.IndexOf(t.Sub));
            Assert.Equal(-1, grid.Rows.IndexOf(t.C));
            grid.DrawToBitmap(bmp, new Rectangle(Point.Empty, grid.Size));
            grid.SetStore(null);
            Assert.Equal(0, grid.RowCount);
        });
    }

    private static void Invoke(Control c, string method, EventArgs e) =>
        c.GetType().GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, [e.GetType()], null)!
            .Invoke(c, [e]);

    private static int Prop(Control c, string name) =>
        (int)typeof(OwnerGridBase).GetProperty(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(c)!;

    [Fact]
    public void Tree_keyboard_and_mouse_commands()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var t = new FixtureTree();
            using var icons = new IconCache(null);
            using var grid = new VirtualTreeGrid(new ViewOptions(), icons) { Size = new Size(900, 400) };
            grid.CreateControl();
            grid.SetStore(new StoreLease(t.Store, initialRefs: 2));
            var focusLog = new List<(uint Node, bool Keyboard)>();
            var drills = new List<uint>();
            var shellKeys = new List<(Keys Key, int Count)>();
            grid.FocusedNodeChanged += (n, k) => focusLog.Add((n, k));
            grid.DrillRequested += drills.Add;
            grid.ShellKeyRequested += (k, nodes) => shellKeys.Add((k, nodes.Count));
            void Key(Keys k) => Invoke(grid, "OnKeyDown", new KeyEventArgs(k));
            void Char(char c) => Invoke(grid, "OnKeyPress", new KeyPressEventArgs(c));

            Key(Keys.Down);
            Assert.Equal(t.Big, grid.FocusedNode);
            Assert.Equal((t.Big, true), focusLog[^1]);
            Key(Keys.Right);                                   // expand
            Assert.Equal(7, grid.RowCount);
            Key(Keys.Right);                                   // first child ([2 dosya])
            Assert.True(RowList.IsPseudo(grid.FocusedKey));
            Assert.Equal(t.Big, focusLog[^1].Node);            // pseudo rows report their folder
            Key(Keys.Left);                                    // collapsed pseudo → parent
            Assert.Equal(t.Big, grid.FocusedNode);
            Key(Keys.Left);                                    // expanded → collapse
            Assert.Equal(5, grid.RowCount);
            Char('*');                                         // whole subtree
            Assert.True(grid.Rows.IsExpanded(t.Sub));
            Char('-');
            Assert.False(grid.Rows.IsExpanded(t.Big));
            Char('+');
            Assert.True(grid.Rows.IsExpanded(t.Big));

            Key(Keys.Enter);
            Assert.Equal(new[] { t.Big }, drills);
            Char('s');                                         // type-ahead → "sub"
            Assert.Equal(t.Sub, grid.FocusedNode);
            Key(Keys.Shift | Keys.Down);                       // sub → [1 dosya] → [2 dosya] → small
            Key(Keys.Shift | Keys.Down);
            Key(Keys.Shift | Keys.Down);
            Assert.Equal(new[] { t.Sub, t.Small }.Order().ToArray(), grid.SelectedNodes.Order().ToArray());
            Key(Keys.Control | Keys.C);
            Key(Keys.Delete);
            Assert.Equal(Keys.C, shellKeys[0].Key);
            Assert.Equal(Keys.Delete, shellKeys[1].Key);
            Assert.True(shellKeys[0].Count >= 2);              // multi-selection (pseudo rows are not shell items)
            Key(Keys.Home);
            Assert.Equal(NodeStore.RootNode, grid.FocusedNode);
            Key(Keys.End);
            Assert.Equal(grid.RowCount - 1, grid.FocusedIndex);

            // Mouse: clicking the expander of "small" toggles it; clicking the row text selects it.
            int small = grid.Rows.IndexOf(t.Small);
            int rowH = Prop(grid, "RowHeight"), headerH = Prop(grid, "HeaderHeight");
            int y = headerH + (small - grid.TopRow) * rowH + rowH / 2;
            int expX = grid.LogicalToDeviceUnits(5) / 2 + grid.Rows.DepthAt(small) * grid.LogicalToDeviceUnits(16) + 4;
            Invoke(grid, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, expX, y, 0));
            Assert.True(grid.Rows.IsExpanded(t.Small));
            Invoke(grid, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, 200, y, 0));
            Assert.Equal(t.Small, grid.FocusedNode);
            Assert.Equal((t.Small, false), focusLog[^1]);
            Invoke(grid, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, 200, 2, 0)); // header: sort click is on mouse up
            Invoke(grid, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, 200, 2, 0));
            Assert.Equal(TreeColumn.Name, grid.Sort.Column);
        });
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    public void Dialogs_build_and_options_round_trip(string lang)
    {
        RunSta(() =>
        {
            Loc.Initialize(lang);
            string? shots = Environment.GetEnvironmentVariable("DISKLENS_TEST_SHOTS");
            void Shot(Form f, string name)
            {
                f.CreateControl();
                if (shots != null)
                {
                    // Manual visual check only (DISKLENS_TEST_SHOTS): children paint only once the form is shown.
                    f.StartPosition = FormStartPosition.Manual;
                    f.Location = new Point(-20000, -20000);
                    f.Show();
                    Application.DoEvents();
                }
                using var bmp = new Bitmap(f.Width, f.Height);
                f.DrawToBitmap(bmp, new Rectangle(Point.Empty, f.Size));
                if (shots != null)
                {
                    bmp.Save(Path.Combine(shots, name + "-" + lang + ".png"));
                    f.Hide();
                }
            }

            var settings = new Settings.AppSettings
            {
                Language = lang, Theme = Settings.ThemeMode.Dark, Engine = Core.Scanning.ScanEngineKind.Dir, Threads = 7, Decimals = 2,
                TopN = 333, FilesInTree = true, TreemapPosition = Settings.TreemapPosition.Bottom, TreemapShading = Settings.TreemapShading.Flat,
                TreemapLayout = Settings.TreemapLayoutKind.LeavesOnly, TreemapMinTilePx = 6, SkipUnpopulatedCloudDirs = false, LiveUpdates = false,
                ExplorerContextMenu = true, AlwaysElevated = true, SingleInstance = false, CompressedInBlue = false, TreemapLegend = false,
            };
            using (var options = new OptionsForm(settings))
            {
                Shot(options, "options");
                ((Button)options.AcceptButton!).PerformClick();
                var r = options.Result;
                Assert.NotSame(settings, r);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(settings, Settings.SettingsJsonContext.Default.AppSettings),
                             System.Text.Json.JsonSerializer.Serialize(r, Settings.SettingsJsonContext.Default.AppSettings));
            }
            using (var about = new AboutForm()) Shot(about, "about");
            var session = new Core.Scanning.ScanSession(new Core.Scanning.ScanRequest { RootPath = @"X:\" },
                new Core.Scanning.VolumeInfo { RootPath = @"X:\", FileSystem = "NTFS" });
            using var t = new FixtureTree();
            session.ReportError(t.Sub, Core.Interop.NtStatus.AccessDenied);
            using (var errors = new ErrorListForm(session, new StoreLease(t.Store, initialRefs: 2)))
            {
                Invoke(errors, "OnLoad", EventArgs.Empty);
                Assert.Single(errors.Rows);
                Assert.Equal(@"X:\big\sub", errors.Rows[0].Path);
                Assert.Equal("0xC0000022", errors.Rows[0].Code);
                Shot(errors, "errors");
            }
            using (var crash = new Startup.CrashDialog(new InvalidOperationException("boom"), @"C:\x\crash.txt", canContinue: true)) Shot(crash, "crash");
        });
    }

    [Fact]
    public void Stats_views_match_brute_force_linq()
    {
        RunSta(() =>
        {
            Loc.Initialize(Loc.English);
            using var t = new FixtureTree();
            var s = t.Store;
            var view = new ViewOptions();
            using var icons = new IconCache(SynchronizationContext.Current);
            using var host = new Form { Size = new Size(800, 400) };
            var ext = new ExtensionStatsView(view, icons) { Dock = DockStyle.Fill };
            var top = new TopFilesView(view) { Dock = DockStyle.Fill, TopN = 3 };
            host.Controls.Add(ext);
            host.Controls.Add(top);
            host.CreateControl();
            _ = ext.Handle;
            _ = top.Handle;
            var lease = new StoreLease(s, initialRefs: 2);

            ext.SetContext(lease, NodeStore.RootNode);
            ext.IsActive = true;
            top.SetContext(lease, NodeStore.RootNode);
            top.IsActive = true;
            Assert.True(PumpUntil(() => ext.Rows.Count > 0 && top.Rows.Count > 0), "views did not compute");

            var files = Enumerable.Range(0, (int)s.ReadableNodeCount).Select(i => (uint)i)
                .Where(n => s.IsCounted(n) && !s.IsDir(n)).ToArray();
            var expected = files.GroupBy(n => s.Extensions.GetName(s.ExtId[n]), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (Size: g.Sum(n => s.Size[n]), Alloc: g.Sum(n => s.Alloc[n]), Count: (long)g.Count()), StringComparer.Ordinal);
            Assert.Equal(expected.Count, ext.Rows.Count);
            foreach (var r in ext.Rows) Assert.Equal(expected[r.Extension], (r.Size, r.Alloc, r.Count));
            Assert.Equal("bin", ext.Rows[0].Extension); // largest first

            var expectedTop = files.OrderByDescending(n => s.Size[n]).Take(3).ToArray();
            Assert.Equal(expectedTop, top.Rows.Select(r => r.Node).ToArray());
            Assert.Equal(@"X:\big", top.Rows[0].Folder);

            // Scoped to a subfolder (treemap root): only big\ and below.
            ext.SetContext(lease, t.Big);
            Assert.True(PumpUntil(() => ext.Rows.Count == 3), "scoped stats");
            Assert.DoesNotContain(ext.Rows, r => r.Extension == "dat");

            int highlighted = -2;
            ext.ExtensionHighlightRequested += e => highlighted = e;
            using var bmp = new Bitmap(host.Width, host.Height);
            ext.DrawToBitmap(bmp, new Rectangle(0, 0, 400, 300));
            top.DrawToBitmap(bmp, new Rectangle(0, 0, 400, 300));
            Assert.Equal(-2, highlighted);
        });
    }
}
