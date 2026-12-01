using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Windows.Forms;
using DiskLens.App.Controls;
using DiskLens.App.Controls.Treemap;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Theming;
using DiskLens.App.Views;
using DiskLens.Core.Format;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Treemap;

namespace DiskLens.App.Tests;

/// <summary>
/// "Delete" (Recycle Bin, Del) and "Delete permanently…" (Shift+Del) in the shared item menu: same enable rules, the
/// stronger confirmation, the key routing of the tree, the treemap and Largest Files, and a real permanent delete of
/// %TEMP% fixtures through the production code path (only the confirmation dialog is replaced).
/// </summary>
public class PermanentDeleteTests
{
    private const Keys ShiftDel = Keys.Shift | Keys.Delete;

    private static void SetCurrent(ScanController scan, StoreLease lease) =>
        typeof(ScanController).GetProperty(nameof(ScanController.Current))!.SetValue(scan, lease);

    private static void KeyDown(Control c, Keys keys) =>
        typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(c, [new KeyEventArgs(keys)]);

    private static Form OffscreenForm(Size client) => new()
    {
        StartPosition = FormStartPosition.Manual,
        Location = new Point(-20000, -20000),
        ClientSize = client,
        ShowInTaskbar = false,
        FormBorderStyle = FormBorderStyle.None,
    };

    private static uint Child(NodeStore store, uint parent, string name)
    {
        foreach (uint c in store.GetChildrenOfNode(parent).ToArray())
            if (string.Equals(store.GetNameString(c), name, StringComparison.Ordinal)) return c;
        return NodeStore.None;
    }

    [Fact]
    public void Menu_has_delete_and_delete_permanently_below_it_with_their_shortcuts_and_tooltips()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            try
            {
                using var t = new FixtureTree();
                var lease = new StoreLease(t.Store, initialRefs: 2);
                using var scan = new ScanController(new SynchronizationContext());
                SetCurrent(scan, lease);
                using var shell = new ShellActions(scan, () => (SizeUnit.Auto, 1));
                var items = shell.Menu.Items;
                Assert.Equal(items.IndexOf(shell.RecycleItem) + 1, items.IndexOf(shell.DeleteItem));
                Assert.Equal("Sil", shell.RecycleItem.Text);
                Assert.Equal("Del", shell.RecycleItem.ShortcutKeyDisplayString);
                Assert.Equal("Kalıcı olarak sil…", shell.DeleteItem.Text);
                Assert.Equal("Shift+Del", shell.DeleteItem.ShortcutKeyDisplayString);

                using var owner = new Control();
                Assert.True(shell.PrepareMenu(owner, [t.A], aggregate: false));
                Assert.Equal("Geri Dönüşüm Kutusuna taşır", shell.RecycleItem.ToolTipText);
                Assert.Equal(Loc.T(S.CmDeletePermanentTip), shell.DeleteItem.ToolTipText);

                Loc.Initialize(Loc.English);
                shell.ApplyStrings();
                Assert.Equal("Delete", shell.RecycleItem.Text);
                Assert.Equal("Delete permanently…", shell.DeleteItem.Text);
                Assert.Equal("Moves to the Recycle Bin", shell.RecycleItem.ToolTipText);
                Assert.Equal("Shift+Del", shell.DeleteItem.ShortcutKeyDisplayString);
            }
            finally { Loc.Initialize(Loc.Turkish); }
        });
    }

    [Fact]
    public void Delete_permanently_is_enabled_and_disabled_exactly_like_delete()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var t = new PolishFixture();
            var s = t.Store;
            var lease = new StoreLease(s, initialRefs: 2);
            using var scan = new ScanController(new SynchronizationContext());
            SetCurrent(scan, lease);
            using var shell = new ShellActions(scan, () => (SizeUnit.Auto, 1));
            using var owner = new Control();
            void Same(bool enabled)
            {
                Assert.Equal(enabled, shell.RecycleItem.Enabled);
                Assert.Equal(enabled, shell.DeleteItem.Enabled);
            }

            Assert.True(shell.PrepareMenu(owner, [t.Big], aggregate: false));  // a file
            Same(true);
            Assert.True(shell.PrepareMenu(owner, [t.Docs], aggregate: false)); // a folder
            Same(true);
            Assert.True(shell.PrepareMenu(owner, [t.Docs, t.A, t.Big], aggregate: false)); // multi-select (nested a.txt)
            Same(true);

            Assert.True(shell.PrepareMenu(owner, [t.Many], aggregate: true)); // "N small items" tile
            Same(false);
            Assert.Equal(Loc.T(S.RecycleAggregate), shell.RecycleItem.ToolTipText);
            Assert.Equal(Loc.T(S.DeleteAggregate), shell.DeleteItem.ToolTipText);

            Assert.True(shell.PrepareMenu(owner, [NodeStore.RootNode], aggregate: false)); // the store root
            Same(false);
            Assert.True(shell.PrepareMenu(owner, [t.Big, NodeStore.RootNode], aggregate: false)); // root in a multi-select
            Same(false);
            s.ScanRoot = t.Game; // re-rooted store: the scan root
            try
            {
                Assert.True(shell.PrepareMenu(owner, [t.Game], aggregate: false));
                Same(false);
                Assert.Equal(Loc.T(S.RecycleScanRoot), shell.RecycleItem.ToolTipText);
                Assert.Equal(Loc.T(S.DeleteScanRoot), shell.DeleteItem.ToolTipText);
            }
            finally { s.ScanRoot = NodeStore.RootNode; }
        });
    }

    [Fact]
    public void Delete_permanently_is_disabled_and_refused_for_a_name_the_shell_would_resolve_to_another_item()
    {
        Loc.Initialize(Loc.Turkish);
        using var dir = new TempDir();
        string x = Path.Combine(dir.Path, "x"), xDot = x + ".";
        File.WriteAllBytes(PathNormalizer.ToExtended(x), new byte[10]);
        File.WriteAllBytes(PathNormalizer.ToExtended(xDot), new byte[20]);
        var session = ScanRunner.Run(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, [new DirScanEngine()]);
        var store = session.Store!;
        var lease = new StoreLease(store, initialRefs: 2);
        var scan = new ScanController(new SynchronizationContext());
        try
        {
            uint nXDot = Child(store, NodeStore.RootNode, "x.");
            Assert.NotEqual(NodeStore.None, nXDot);
            SetCurrent(scan, lease);
            using var shell = new ShellActions(scan, () => (SizeUnit.Auto, 1));
            var asked = new List<string>();
            shell.ConfirmOverride = q => { asked.Add(q); return true; };
            var notices = new List<string>();
            shell.Notice += f => notices.Add(f());
            using var owner = new Control();
            Assert.True(shell.PrepareMenu(owner, [nXDot], aggregate: false));
            Assert.False(shell.RecycleItem.Enabled || shell.DeleteItem.Enabled);
            Assert.Equal(Loc.T(S.PathUnsafeName), shell.DeleteItem.ToolTipText);

            shell.Invoke(owner, [nXDot], ShiftDel); // refused before the confirmation: SHFileOperation would delete "x"
            Assert.Empty(asked);
            Assert.Equal(new[] { Loc.T(S.PathUnsafeName) }, notices);
            Assert.True(File.Exists(PathNormalizer.ToExtended(x)) && File.Exists(PathNormalizer.ToExtended(xDot)));
            Assert.True(store.IsLive(nXDot));
        }
        finally
        {
            scan.Dispose();
            lease.Release();
        }
    }

    [Fact]
    public void Permanent_confirmation_names_what_goes_and_says_it_cannot_be_undone()
    {
        Loc.Initialize(Loc.English);
        try
        {
            var five = Enumerable.Range(1, 5).Select(i => new ShellTarget((uint)i, @"C:\d\f" + i.ToString(CultureInfo.InvariantCulture), 10, false)).ToList();
            string text = ShellActions.ConfirmText(five, "50 B", permanent: true);
            Assert.StartsWith("Permanently delete 5 items (50 B)?", text, StringComparison.Ordinal);
            Assert.Contains(@"C:\d\f1" + "\n" + @"C:\d\f2" + "\n" + @"C:\d\f3" + "\n… and 2 more", text, StringComparison.Ordinal);
            Assert.DoesNotContain(@"C:\d\f4", text, StringComparison.Ordinal);
            Assert.Contains("This cannot be undone.", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Move ", text, StringComparison.Ordinal);
            string one = ShellActions.ConfirmText([new ShellTarget(1, @"C:\Users\me\Projects", 64 << 20, true)], "64.0 MB", permanent: true);
            Assert.Equal("Permanently delete 1 item (64.0 MB)?\n\n" + @"C:\Users\me\Projects" + "\n\nThis cannot be undone. The item will not go to the Recycle Bin.", one);
            // The recycle question is unchanged.
            Assert.StartsWith("Move 5 items (50 B) to the Recycle Bin?", ShellActions.ConfirmText(five, "50 B"), StringComparison.Ordinal);

            Loc.Initialize(Loc.Turkish);
            string tr = ShellActions.ConfirmText(five, "50 B", permanent: true);
            Assert.StartsWith("5 öğe (50 B) kalıcı olarak silinsin mi?", tr, StringComparison.Ordinal);
            Assert.Contains(@"C:\d\f3" + "\n… ve 2 öğe daha", tr, StringComparison.Ordinal);
            Assert.Contains("Bu işlem geri alınamaz.", tr, StringComparison.Ordinal);
            Assert.Contains("Bu işlem geri alınamaz.", ShellActions.ConfirmText([five[0]], "10 B", permanent: true), StringComparison.Ordinal);
        }
        finally { Loc.Initialize(Loc.Turkish); }
    }

    [Fact]
    public void Shell_invoke_routes_del_to_recycle_and_shift_del_to_permanent_delete()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.English);
            try
            {
                using var t = new PolishFixture();
                var s = t.Store;
                var lease = new StoreLease(s, initialRefs: 2);
                using var scan = new ScanController(new SynchronizationContext());
                SetCurrent(scan, lease);
                using var shell = new ShellActions(scan, () => (SizeUnit.Auto, 1));
                var asked = new List<string>();
                shell.ConfirmOverride = q => { asked.Add(q); return false; }; // "No": nothing reaches the shell (fake Y:\ paths)
                var notices = new List<string>();
                shell.Notice += f => notices.Add(f());
                using var owner = new Control();

                shell.Invoke(owner, [t.Big], Keys.Delete);
                shell.Invoke(owner, [t.Big], ShiftDel);
                Assert.Equal(2, asked.Count);
                Assert.StartsWith("Move 1 item", asked[0], StringComparison.Ordinal);
                Assert.StartsWith("Permanently delete 1 item", asked[1], StringComparison.Ordinal);
                Assert.Contains(@"Y:\big.iso", asked[1], StringComparison.Ordinal);
                Assert.Contains("This cannot be undone.", asked[1], StringComparison.Ordinal);
                // A folder with an item inside it in the same selection: only the folder is asked about (and deleted).
                asked.Clear();
                shell.Invoke(owner, [t.Docs, t.A], ShiftDel);
                Assert.StartsWith("Permanently delete 1 item", Assert.Single(asked), StringComparison.Ordinal);
                Assert.Empty(notices);

                // Refusals before any confirmation: the "N small items" tile and the scan root.
                asked.Clear();
                shell.Invoke(owner, [t.Many], ShiftDel, aggregate: true);
                shell.Invoke(owner, [t.Many], Keys.Delete, aggregate: true);
                shell.Invoke(owner, [NodeStore.RootNode], ShiftDel);
                Assert.Empty(asked);
                Assert.Equal(new[] { Loc.T(S.DeleteAggregate), Loc.T(S.RecycleAggregate), Loc.T(S.DeleteScanRoot) }, notices);
                // Other modifiers do nothing.
                notices.Clear();
                shell.Invoke(owner, [t.Big], Keys.Control | Keys.Delete);
                Assert.Empty(asked);
                Assert.Empty(notices);
                Assert.True(s.IsLive(t.Big) && s.IsLive(t.Docs));
            }
            finally { Loc.Initialize(Loc.Turkish); }
        });
    }

    [Fact]
    public void Tree_treemap_and_largest_files_raise_shift_del_with_its_modifier_and_del_without()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);

            // Tree
            using (var t = new FixtureTree())
            {
                using var icons = new IconCache(null);
                using var grid = new VirtualTreeGrid(new ViewOptions(), icons) { Size = new Size(900, 400) };
                grid.CreateControl();
                grid.SetStore(new StoreLease(t.Store, initialRefs: 2));
                var keys = new List<Keys>();
                grid.ShellKeyRequested += (k, nodes) => { if (nodes.Count > 0) keys.Add(k); };
                KeyDown(grid, Keys.Down); // focus the first folder
                KeyDown(grid, Keys.Delete);
                KeyDown(grid, ShiftDel);
                KeyDown(grid, Keys.Control | Keys.Delete); // not a shell key
                Assert.Equal(new[] { Keys.Delete, ShiftDel }, keys);
            }

            // Largest Files
            using (var t = new FixtureTree())
            {
                var lease = new StoreLease(t.Store, initialRefs: 2);
                using var form = OffscreenForm(new Size(600, 300));
                var top = new TopFilesView(new ViewOptions()) { Dock = DockStyle.Fill, TopN = 10 };
                form.Controls.Add(top);
                form.Show();
                top.SetContext(lease, NodeStore.RootNode);
                top.IsActive = true;
                Assert.True(TreemapControlTests.PumpUntil(() => top.Rows.Count == 6), "largest files");
                var keys = new List<(Keys, uint)>();
                top.ShellKeyRequested += (k, n) => keys.Add((k, n));
                var grid = (FlatGrid)top.Controls[0];
                grid.SelectRow(0);
                KeyDown(grid, Keys.Delete);
                KeyDown(grid, ShiftDel);
                KeyDown(grid, Keys.Control | Keys.Delete);
                Assert.Equal(new[] { (Keys.Delete, t.A), (ShiftDel, t.A) }, keys);
                form.Close();
            }

            // Treemap
            using (var t = new PolishFixture())
            {
                var s = t.Store;
                var lease = new StoreLease(s, initialRefs: 3);
                var selection = new SelectionService();
                using var form = OffscreenForm(new Size(640, 420));
                var tm = new TreemapControl(selection, new ViewOptions()) { Dock = DockStyle.Fill };
                tm.ApplySettings(new TreemapViewSettings { Legend = false });
                form.Controls.Add(tm);
                form.Show();
                tm.SetStore(lease, null);
                selection.Reset(new StoreTopology(s));
                Assert.True(TreemapControlTests.PumpUntil(() => !tm.IsRenderBusy && tm.CurrentFrameTag is { Complete: true }), "no frame");
                var frame = tm.CurrentFrame!;
                var layout = frame.Layout!;
                var keys = new List<(Keys Key, uint Node, bool Aggregate)>();
                tm.ShellKeyRequested += (k, n, agg) => keys.Add((k, n, agg));

                tm.HandleClick(tm.PointOf(t.Big)!.Value, MouseButtons.Left);
                KeyDown(tm, Keys.Delete);
                KeyDown(tm, ShiftDel);
                KeyDown(tm, Keys.Control | Keys.Delete);
                Assert.Equal(new[] { (Keys.Delete, t.Big, false), (ShiftDel, t.Big, false) }, keys);

                // The "N small items" tile: Shift+Del goes out flagged as aggregate (ShellActions refuses it).
                int small = Enumerable.Range(0, layout.Count).Single(i => layout[i].Kind == TmKind.SmallItems && layout[i].Node == t.Many);
                var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(layout[small], frame.Width, frame.Height);
                tm.HandleClick(new Point((x0 + x1) / 2, (y0 + y1) / 2), MouseButtons.Left);
                keys.Clear();
                KeyDown(tm, ShiftDel);
                Assert.Equal(new[] { (ShiftDel, t.Many, true) }, keys);
                tm.SetStore(null, null);
                form.Close();
            }
        });
    }

    [Fact]
    public void Delete_permanently_removes_a_temp_file_and_a_temp_folder_from_disk_and_from_the_store()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var dir = new TempDir();
            Assert.StartsWith(Path.GetTempPath(), dir.Path, StringComparison.OrdinalIgnoreCase);
            string file = Path.Combine(dir.Path, "silinecek.bin");
            string folder = Path.Combine(dir.Path, "klasör");
            string inner = Path.Combine(folder, "iç.txt");
            string keep = Path.Combine(dir.Path, "kalsın.txt");
            File.WriteAllBytes(file, new byte[1000]);
            Directory.CreateDirectory(Path.Combine(folder, "alt"));
            File.WriteAllBytes(inner, new byte[300]);
            File.WriteAllBytes(Path.Combine(folder, "alt", "derin.dat"), new byte[200]);
            File.WriteAllBytes(keep, new byte[50]);

            var session = ScanRunner.Run(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, [new DirScanEngine()]);
            var store = session.Store!;
            var lease = new StoreLease(store, initialRefs: 2);
            var scan = new ScanController(new SynchronizationContext());
            try
            {
                uint nFile = Child(store, NodeStore.RootNode, "silinecek.bin");
                uint nFolder = Child(store, NodeStore.RootNode, "klasör");
                uint nKeep = Child(store, NodeStore.RootNode, "kalsın.txt");
                Assert.NotEqual(NodeStore.None, nFile);
                Assert.NotEqual(NodeStore.None, nFolder);
                Assert.NotEqual(NodeStore.None, nKeep);
                uint nInner = Child(store, nFolder, "iç.txt");
                Assert.NotEqual(NodeStore.None, nInner);
                SetCurrent(scan, lease);
                Assert.False(scan.LiveWatcherActive || scan.IsScanning);

                using var shell = new ShellActions(scan, () => (SizeUnit.Auto, 1));
                // Every target of this test lies in its own %TEMP% folder: checked before anything is deleted. (The
                // scanned root may spell %TEMP% differently, e.g. 8.3 vs long names, so it is matched by its unique name.)
                string root = Assert.Single(shell.Resolve([NodeStore.RootNode])).ShellPath.TrimEnd('\\');
                Assert.Equal(Path.GetFileName(dir.Path), Path.GetFileName(root), StringComparer.OrdinalIgnoreCase);
                Assert.StartsWith("DiskLensAppTests-", Path.GetFileName(root), StringComparison.Ordinal);
                Assert.True(File.Exists(Path.Combine(root, "kalsın.txt")));
                foreach (var target in shell.Resolve([nFile, nFolder, nInner]))
                    Assert.StartsWith(root + "\\", target.ShellPath, StringComparison.OrdinalIgnoreCase);
                file = Path.Combine(root, "silinecek.bin");
                folder = Path.Combine(root, "klasör");
                inner = Path.Combine(folder, "iç.txt");
                var asked = new List<string>();
                shell.ConfirmOverride = q => { asked.Add(q); return true; };
                var notices = new List<string>();
                shell.Notice += f => notices.Add(f());
                using var owner = new Control();
                Assert.True(shell.PrepareMenu(owner, [nFile, nFolder, nInner], aggregate: false));
                Assert.True(shell.DeleteItem.Enabled);

                shell.Invoke(owner, [nFile, nFolder, nInner], ShiftDel); // iç.txt is inside klasör: covered by it

                string q = Assert.Single(asked);
                Assert.StartsWith("2 öğe (", q, StringComparison.Ordinal);
                Assert.Contains(file, q, StringComparison.Ordinal);
                Assert.Contains(folder, q, StringComparison.Ordinal);
                Assert.DoesNotContain(inner, q, StringComparison.Ordinal);
                Assert.Contains("Bu işlem geri alınamaz.", q, StringComparison.Ordinal);
                Assert.Empty(notices); // no failure code
                Assert.False(File.Exists(file), "the file is still on disk");
                Assert.False(Directory.Exists(folder), "the folder is still on disk");
                Assert.True(File.Exists(keep), "an item that was not selected was deleted");
                Assert.True(SpinWait.SpinUntil(() => !store.IsLive(nFile) && !store.IsLive(nFolder), 5000), "the deleted items stayed in the store");
                Assert.True(store.IsLive(nKeep));
                Assert.True(store.IsLive(NodeStore.RootNode));
            }
            finally
            {
                scan.Dispose();
                lease.Release();
            }
        });
    }
}
