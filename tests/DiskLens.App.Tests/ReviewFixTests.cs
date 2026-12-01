using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Views;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Tests;

/// <summary>Regression tests for defects found in the review of the App component.</summary>
public class ReviewFixTests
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

    private static bool PumpUntil(Func<bool> done, int timeoutMs = 10_000)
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
    public void Search_resumes_from_the_last_shown_match_when_the_same_query_is_rerun()
    {
        uint[] r = [3, 8, 20, 41];
        // Fresh query: forward shows r[0], backward shows the last match (ShowSearchResult steps ±1 with wrap).
        Assert.Equal(-1, MainForm.SearchResumeIndex(r, NodeStore.None, forward: true));
        Assert.Equal(0, MainForm.SearchResumeIndex(r, NodeStore.None, forward: false)); // (0 - 1 + 4) % 4 = 3
        // Re-run during a scan (more results arrive): continue after / before the match shown last.
        Assert.Equal(2, MainForm.SearchResumeIndex(r, 20, forward: true));               // next shows 41
        Assert.Equal(2, MainForm.SearchResumeIndex(r, 20, forward: false));              // next shows 8
        // The last match vanished (renamed / deleted): continue from its position.
        Assert.Equal(1, MainForm.SearchResumeIndex(r, 10, forward: true));               // next shows 20
        Assert.Equal(2, MainForm.SearchResumeIndex(r, 10, forward: false));              // next shows 8
        Assert.Equal(3, MainForm.SearchResumeIndex(r, 99, forward: true));               // wraps to 3
        Assert.Equal(-1, MainForm.SearchResumeIndex([], 5, forward: true));
    }

    [Fact]
    public void Recycle_targets_inside_another_selected_folder_are_dropped()
    {
        var targets = new List<ShellTarget>
        {
            new(5, @"D:\data\photos\a.jpg", 10, false),
            new(2, @"D:\data\photos", 100, true),
            new(7, @"D:\data\photos2\b.jpg", 20, false), // sibling with a common name prefix: kept
            new(9, @"D:\DATA\PHOTOS\sub", 30, true),     // case-insensitive containment
            new(2, @"D:\data\photos", 100, true),        // duplicate
            new(11, @"\\?\D:\data\photos\x.txt", 1, false), // \\?\ form is compared without the prefix
        };
        var kept = ShellActions.RemoveNested(targets);
        Assert.Equal(new uint[] { 2, 7 }, kept.Select(t => t.Node).ToArray());
        var single = targets.Take(1).ToList();
        Assert.Same(single, ShellActions.RemoveNested(single));
    }

    [Fact]
    public void Settings_with_out_of_range_enums_and_null_columns_are_repaired()
    {
        using var tmp = new TempDir();
        var svc = new SettingsService(tmp.Path);
        File.WriteAllText(svc.FilePath,
            "{ \"TreemapPosition\": 7, \"TreemapShading\": 9, \"TreemapLayout\": -1, \"Columns\": [null, { \"Id\": null, \"Width\": 5 }, { \"Id\": \"Size\", \"Width\": 120 }], \"SortColumn\": null }");
        var s = svc.Load();
        Assert.False(svc.RecoveredFromCorruptFile);
        Assert.Equal(TreemapPosition.Right, s.TreemapPosition);
        Assert.Equal(TreemapShading.Cushion, s.TreemapShading);
        Assert.Equal(TreemapLayoutKind.Nested, s.TreemapLayout);
        Assert.Equal("Size", Assert.Single(s.Columns).Id);
        Assert.Equal("Size", s.SortColumn);

        // The Options dialog indexes its combos with these values: it must build.
        RunSta(() =>
        {
            Localization.Loc.Initialize(Localization.Loc.English);
            using var f = new OptionsForm(s);
            f.CreateControl();
        });
    }

    [Fact]
    public void Stop_while_the_target_is_still_being_prepared_cancels_the_scan()
    {
        using var tree = new TempDir();
        Directory.CreateDirectory(Path.Combine(tree.Path, "a", "b"));
        File.WriteAllBytes(Path.Combine(tree.Path, "a", "b", "f.bin"), new byte[1000]);
        RunSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            using var scan = new ScanController(SynchronizationContext.Current!);
            var finished = new List<ScanSession>();
            scan.ScanFinished += finished.Add;
            scan.Start(new ScanRequest { RootPath = tree.Path });
            Assert.True(scan.IsPreparing);
            scan.Stop(); // before the session exists (Directory.Exists / volume query still running)
            Assert.True(PumpUntil(() => finished.Count > 0 && !scan.IsPreparing), "scan did not finish");
            Assert.Equal(ScanPhase.Cancelled, finished[0].Phase);
            Assert.False(scan.IsScanning);

            // The next scan is not affected by the earlier Stop.
            scan.Start(new ScanRequest { RootPath = tree.Path });
            Assert.True(PumpUntil(() => finished.Count > 1 && !scan.IsPreparing), "second scan did not finish");
            Assert.Equal(ScanPhase.Complete, finished[1].Phase);
            Assert.Equal(1, scan.Store!.GetFileCount(scan.Store.ScanRoot));

            // Each scan reports completion exactly once.
            for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(5); }
            Assert.Equal(2, finished.Count);
        });
    }

    [Fact]
    public void Stats_views_keep_the_focused_row_across_recomputes()
    {
        RunSta(() =>
        {
            Localization.Loc.Initialize(Localization.Loc.English);
            using var t = new FixtureTree();
            var view = new ViewOptions();
            using var icons = new IconCache(SynchronizationContext.Current);
            using var host = new Form { Size = new Size(800, 400) };
            var ext = new ExtensionStatsView(view, icons) { Dock = DockStyle.Fill };
            host.Controls.Add(ext);
            host.CreateControl();
            _ = ext.Handle;
            var lease = new StoreLease(t.Store, initialRefs: 2);
            ext.SetContext(lease, NodeStore.RootNode);
            ext.IsActive = true;
            Assert.True(PumpUntil(() => ext.Rows.Count > 0), "file types did not compute");

            var grid = (Controls.FlatGrid)ext.Controls[0];
            int highlighted = -2;
            ext.ExtensionHighlightRequested += e => highlighted = e;
            grid.SelectRow(1);
            ushort focusedExt = ext.Rows[1].ExtId;
            Assert.Equal(focusedExt, highlighted);

            var before = ext.Rows;
            ext.MarkDirty(); // periodic recompute during a scan
            Assert.True(PumpUntil(() => !ReferenceEquals(before, ext.Rows)), "no recompute");
            Assert.Equal(focusedExt, ext.Rows[grid.FocusedIndex].ExtId);

            // Re-sorting keeps the focus on the same extension (and so on the highlighted one).
            Invoke(grid, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, 40, 2, 0)); // "Extension" header
            Invoke(grid, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, 40, 2, 0));
            Assert.Equal(focusedExt, ext.Rows[grid.FocusedIndex].ExtId);
            Assert.Equal(focusedExt, highlighted);
        });
    }

    private static void Invoke(Control c, string method, EventArgs e) =>
        c.GetType().GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, [e.GetType()], null)!
            .Invoke(c, [e]);
}
