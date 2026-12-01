using System.Drawing;
using System.Windows.Forms;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Startup;
using DiskLens.App.Theming;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live;

namespace DiskLens.App.Tests;

/// <summary>
/// End-to-end live wiring through the real main window: a %TEMP% fixture is scanned (Dir engine, not elevated), the
/// directory watcher attaches, and creating / deleting files and folders reaches the store totals, the tree rows,
/// the selection repair and the treemap within a few seconds.
/// </summary>
public class LiveWiringTests
{

    private readonly record struct VirtualTreeGridAccessor(Controls.VirtualTreeGrid Grid)
    {
        public uint Key(int i) => Grid.Rows.KeyAt(i);
        public int Count => Grid.RowCount;
    }

    private static bool RowsContain(MainForm form, string name)
    {
        var store = form.Scan.Store;
        if (store == null) return false;
        var rows = new VirtualTreeGridAccessor(form.Tree);
        for (int i = 0; i < rows.Count; i++)
        {
            uint key = rows.Key(i);
            if (Controls.RowList.IsPseudo(key)) continue;
            if (string.Equals(store.GetNameString(key), name, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    [Fact]
    public void Re_root_of_a_complete_mft_store_moves_the_ui_root_without_rescanning()
    {
        TreemapControlTests.RunSta(() =>
        {
            using var data = new TempDir();
            using var tree = new TempDir();
            Directory.CreateDirectory(Path.Combine(tree.Path, "alpha", "deep"));
            File.WriteAllBytes(Path.Combine(tree.Path, "alpha", "deep", "x.bin"), new byte[5_000]);
            File.WriteAllBytes(Path.Combine(tree.Path, "top.dat"), new byte[1_000]);
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            var svc = new SettingsService(data.Path);
            var form = new MainForm(svc.Load(), svc, CommandLine.Parse(["--no-live", tree.Path]), single: null)
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-20000, -20000),
                ShellIntegrationSyncEnabled = false,
            };
            var startScan = typeof(MainForm).GetMethod("StartScan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var refresh = typeof(MainForm).GetMethod("RefreshScan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            try
            {
                form.Show();
                Assert.True(TreemapControlTests.PumpUntil(() => form.Scan.Session?.Phase == ScanPhase.Complete && form.Tree.RowCount > 1, 30_000), "scan");
                Assert.Equal(LiveMode.Off, form.Scan.Live); // --no-live
                var session = form.Scan.Session!;
                var store = form.Scan.Store!;
                // Pretend the shown store is a complete whole-volume MFT store (the re-root rule only looks at that).
                store.EngineName = "MFT";
                string alpha = Path.Combine(tree.Path, "alpha");
                startScan.Invoke(form, [alpha]);
                Application.DoEvents();
                Assert.Same(session, form.Scan.Session); // no new scan
                Assert.False(form.Scan.IsScanning);
                uint alphaNode = new PathResolver(store).Resolve(alpha);
                Assert.Equal(alphaNode, store.ScanRoot);
                Assert.Equal(alphaNode, form.Tree.Rows.Root);
                Assert.Equal(alphaNode, form.Selection.TreemapRoot);
                Assert.Equal(alpha, form.Scan.CurrentPath);
                Assert.True(TreemapControlTests.PumpUntil(() => form.Treemap.CurrentFrameTag is { Complete: true } tag && tag.Root == alphaNode, 10_000), "treemap re-rooted");
                // Back up to the parent folder: still no scan (the store holds the whole tree).
                startScan.Invoke(form, [tree.Path]);
                Assert.Same(session, form.Scan.Session);
                Assert.Equal(NodeStore.RootNode, store.ScanRoot);
                // Refresh / F5 always rescans.
                startScan.Invoke(form, [alpha]);
                refresh.Invoke(form, null);
                // Wait for the new store as well: the controller's "session started" post can arrive before its
                // store-attach post when the scan finishes in a few milliseconds.
                Assert.True(TreemapControlTests.PumpUntil(() => !ReferenceEquals(session, form.Scan.Session) && form.Scan.Session?.Phase == ScanPhase.Complete &&
                    form.Scan.Session.Store != null && ReferenceEquals(form.Scan.Store, form.Scan.Session.Store), 30_000), "refresh rescans");
                Assert.Equal(alpha, form.Scan.Store!.RootPath);
            }
            finally
            {
                form.Close();
                Application.DoEvents();
            }
        });
    }

    [Fact]
    public void Directory_watcher_keeps_tree_totals_selection_and_treemap_current()
    {
        TreemapControlTests.RunSta(Body, timeoutSeconds: 120);
    }

    private static void Body()
    {
        using var data = new TempDir();
        using var tree = new TempDir();
        Directory.CreateDirectory(Path.Combine(tree.Path, "alpha"));
        File.WriteAllBytes(Path.Combine(tree.Path, "alpha", "a.bin"), new byte[10_000]);
        File.WriteAllBytes(Path.Combine(tree.Path, "root.dat"), new byte[2_000]);

        Loc.Initialize(Loc.Turkish);
        ThemeManager.Initialize(ThemeMode.Light);
        var svc = new SettingsService(data.Path);
        var settings = svc.Load();
        Assert.True(settings.LiveUpdates);
        var cl = CommandLine.Parse([tree.Path]);
        var form = new MainForm(settings, svc, cl, single: null)
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-20000, -20000),
            ShellIntegrationSyncEnabled = false,
        };
        try
        {
            form.Show();
            Assert.True(TreemapControlTests.PumpUntil(() => form.Scan.Session?.Phase == ScanPhase.Complete && form.Tree.RowCount > 1, 30_000), "scan");
            Assert.Equal("Dir", form.Scan.Session!.EngineName);
            Assert.True(TreemapControlTests.PumpUntil(() => form.Scan.Live == LiveMode.Watcher, 10_000), "live state: " + form.Scan.Live);
            Assert.True(form.Scan.LiveWatcherActive);
            Assert.Equal(LiveWatcherKind.Directory, form.Scan.LiveHost!.Service.Kind);
            var store = form.Scan.Store!;
            uint root = store.ScanRoot;
            long before = store.GetTotalSize(root);
            Assert.Equal(12_000, before);
            Assert.True(TreemapControlTests.PumpUntil(() => form.Treemap.CurrentFrameTag is { Complete: true }, 10_000), "treemap");

            // Create: a new folder with a file shows up in the tree, the totals and (after its relayout) the treemap.
            string newDir = Path.Combine(tree.Path, "newdir");
            Directory.CreateDirectory(newDir);
            File.WriteAllBytes(Path.Combine(newDir, "n.bin"), new byte[300_000]);
            Assert.True(TreemapControlTests.PumpUntil(() => store.GetTotalSize(root) == before + 300_000 && RowsContain(form, "newdir"), 20_000),
                $"create not applied: total {store.GetTotalSize(root)}, live {form.Scan.Live}");
            uint newNode = NodeStore.None;
            using (var scope = ReadScope.TryEnter(store, 1000))
                newNode = new PathResolver(store).Resolve(newDir);
            Assert.NotEqual(NodeStore.None, newNode);
            Assert.True(TreemapControlTests.PumpUntil(() => form.Treemap.CurrentFrame?.Layout?.TryGetRect(newNode, out _) == true, 10_000), "treemap relayout");

            // A file grows: the totals follow.
            File.WriteAllBytes(Path.Combine(tree.Path, "root.dat"), new byte[52_000]);
            Assert.True(TreemapControlTests.PumpUntil(() => store.GetTotalSize(root) == before + 350_000, 20_000), "update: " + store.GetTotalSize(root));

            // Delete the selected folder: it leaves the tree and the selection moves to its parent.
            form.Selection.SelectFromTree(newNode, viaKeyboard: false);
            Assert.Equal(newNode, form.Selection.Selection);
            Directory.Delete(newDir, recursive: true);
            Assert.True(TreemapControlTests.PumpUntil(() => store.GetTotalSize(root) == before + 50_000 && !RowsContain(form, "newdir"), 20_000),
                "delete not applied: " + store.GetTotalSize(root));
            Assert.True(TreemapControlTests.PumpUntil(() => form.Selection.Selection == root, 5000), "selection repair");
            Assert.False(store.IsLive(newNode));

            // Turning live updates off stops the watcher.
            form.Scan.StopLive();
            Assert.Equal(LiveMode.Off, form.Scan.Live);
            Assert.False(form.Scan.LiveWatcherActive);
        }
        finally
        {
            form.Close();
            Application.DoEvents();
        }
        Assert.True(form.IsDisposed);
    }
}
