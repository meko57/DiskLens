using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using DiskLens.App.Localization;
using DiskLens.App.Settings;
using DiskLens.App.Startup;
using DiskLens.App.Theming;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Tests;

/// <summary>In-process integration of the main window (offscreen, STA) against a real temp folder.</summary>
public class MainFormTests
{
    [Fact]
    public void Command_line_scan_populates_views_and_runtime_theme_and_language_switch()
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { Body(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(90)), "timed out");
        error?.Throw();
    }

    private static bool PumpUntil(Func<bool> done, int timeoutMs)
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

    private static void Body()
    {
        using var data = new TempDir();
        using var tree = new TempDir();
        Directory.CreateDirectory(Path.Combine(tree.Path, "alpha", "deep"));
        Directory.CreateDirectory(Path.Combine(tree.Path, "beta"));
        File.WriteAllBytes(Path.Combine(tree.Path, "alpha", "deep", "big.bin"), new byte[200_000]);
        File.WriteAllBytes(Path.Combine(tree.Path, "alpha", "a.txt"), new byte[1_000]);
        File.WriteAllBytes(Path.Combine(tree.Path, "beta", "çğıöşü İI.txt"), new byte[3_000]);
        File.WriteAllBytes(Path.Combine(tree.Path, "root.dat"), new byte[500]);

        Loc.Initialize(Loc.Turkish);
        ThemeManager.Initialize(ThemeMode.Light);
        var svc = new SettingsService(data.Path);
        var settings = svc.Load();
        var cl = CommandLine.Parse([tree.Path]);
        Assert.NotNull(cl.Path);

        var form = new MainForm(settings, svc, cl, single: null)
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-20000, -20000),
            ShellIntegrationSyncEnabled = false, // never touch the user's real HKCU Explorer verb
        };
        try
        {
            form.Show();
            Assert.True(PumpUntil(() => form.Scan.Session?.Phase == ScanPhase.Complete && form.Tree.RowCount > 1, 20_000), "scan did not complete");
            var store = form.Scan.Store!;
            Assert.Equal(cl.Path, store.RootPath);
            Assert.Equal(7, store.GetFileCount(store.ScanRoot) + store.GetDirCount(store.ScanRoot)); // 4 files + 3 dirs
            Assert.Equal(store.ScanRoot, form.Selection.TreemapRoot);
            Assert.Equal(4, store.GetFileCount(store.ScanRoot));
            Assert.Equal(4, form.Tree.RowCount); // root, alpha, beta, [1 dosya]
            Assert.Equal("alpha", store.GetNameString(form.Tree.Rows.KeyAt(1)));

            // Default bottom tab (File Types) computes off the UI thread.
            Assert.True(PumpUntil(() => form.FileTypes.Rows.Count == 3, 5000), "file types");
            Assert.Equal("bin", form.FileTypes.Rows[0].Extension);

            // Tree → selection → treemap-root follow (inside root: no re-root).
            form.Selection.SelectFromTree(form.Tree.Rows.KeyAt(1), viaKeyboard: false);
            Assert.Equal(store.ScanRoot, form.Selection.TreemapRoot);
            form.Selection.Drill(form.Tree.Rows.KeyAt(1));
            Assert.NotEqual(store.ScanRoot, form.Selection.TreemapRoot);
            Assert.True(PumpUntil(() => form.FileTypes.Rows.Count == 2, 5000), "scoped file types follow the treemap root");
            Assert.True(form.Selection.Back());

            // Runtime theme and language switches re-apply everything without throwing.
            ThemeManager.SetMode(ThemeMode.Dark);
            Application.DoEvents();
            Loc.SetLanguage(Loc.English);
            Application.DoEvents();
            Assert.Contains(tree.Path.TrimEnd('\\'), form.Text, StringComparison.OrdinalIgnoreCase);
            using (var bmp = new Bitmap(Math.Max(1, form.Tree.Width), Math.Max(1, form.Tree.Height)))
                form.Tree.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.Tree.Size));
        }
        finally
        {
            form.Close();
            Application.DoEvents();
            ThemeManager.SetMode(ThemeMode.Light);
            Loc.Initialize(Loc.Turkish);
        }
        Assert.True(form.IsDisposed);
        var saved = new SettingsService(data.Path).Load();
        Assert.Equal(cl.Path, saved.RecentPaths[0]);
        Assert.NotNull(saved.Window);
    }
}
