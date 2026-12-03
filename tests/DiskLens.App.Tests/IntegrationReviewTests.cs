using System.Collections.Concurrent;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Windows.Forms;
using DiskLens.App.Controls.Treemap;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Theming;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Tests;

/// <summary>Regression tests for the defects found in the integration review.</summary>
public class IntegrationReviewTests
{
    /// <summary>A UI context that only queues: the test decides when (and whether) posted work runs.</summary>
    private sealed class QueueContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

        public void RunAll()
        {
            while (_queue.TryDequeue(out var w)) w.Callback(w.State);
        }
    }

    private static LiveHost? FirstHost(ScanController scan)
    {
        var set = (HashSet<LiveHost>)typeof(ScanController).GetField("_hosts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scan)!;
        lock (set) return set.FirstOrDefault();
    }

    private static int RefsOf(StoreLease lease) =>
        (int)typeof(StoreLease).GetField("_refs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lease)!;

    [Fact]
    public void A_superseded_scans_live_host_holds_its_store_from_publication_until_the_watcher_is_stopped()
    {
        using var tree = new TempDir();
        Directory.CreateDirectory(Path.Combine(tree.Path, "a"));
        File.WriteAllBytes(Path.Combine(tree.Path, "a", "x.bin"), new byte[3000]);
        File.WriteAllBytes(Path.Combine(tree.Path, "y.txt"), new byte[100]);
        var ui = new QueueContext();
        var scan = new ScanController(ui);
        try
        {
            scan.Start(new ScanRequest { RootPath = tree.Path, Engine = ScanEngineKind.Dir }, live: true);
            LiveHost? host = null;
            Assert.True(SpinWait.SpinUntil(() => (host = FirstHost(scan)) != null, 20_000), "live host created");
            // Nothing posted to the UI has run: the host must already hold a reference on the published store, because
            // AttachWhenComplete attaches its watcher to that store when the session ends, shown or not.
            Assert.True(SpinWait.SpinUntil(() => host!.BoundLease != null, 20_000), "the host was not bound when the store was published");
            var lease = host!.BoundLease!;
            var store = lease.Store;
            // The session finishes (the watcher attaches) and drops its own reference: the UI's and the host's remain.
            Assert.True(SpinWait.SpinUntil(() => RefsOf(lease) == 2, 20_000), "session reference: " + RefsOf(lease));

            // A newer scan supersedes this one before the UI processed anything of it.
            scan.Start(new ScanRequest { RootPath = tree.Path, Engine = ScanEngineKind.Dir }, live: false);
            ui.RunAll(); // the old store's post drops the UI reference and retires the host (disposed on a pool thread)
            Assert.False(store.IsDisposed && !host.IsDisposed, "the store was freed while its watcher was still running");
            Assert.True(SpinWait.SpinUntil(() => store.IsDisposed, 20_000), "the store must go once the watcher stopped (no leak)");
            Assert.True(host.IsDisposed);
            Assert.Null(host.BoundLease);
        }
        finally
        {
            SpinWait.SpinUntil(() =>
            {
                ui.RunAll();
                return scan.Session is { } s && ScanController.IsTerminal(s.Phase) && scan.Store != null;
            }, 20_000);
            ui.RunAll();
            scan.Dispose();
            ui.RunAll();
        }
    }

    [Fact]
    public void Live_off_and_on_again_never_runs_two_watchers_on_one_store()
    {
        using var tree = new TempDir();
        File.WriteAllBytes(Path.Combine(tree.Path, "y.txt"), new byte[100]);
        var ui = new QueueContext();
        var scan = new ScanController(ui);
        try
        {
            scan.Start(new ScanRequest { RootPath = tree.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                ui.RunAll();
                return scan.Session?.Phase == ScanPhase.Complete && scan.Store != null && scan.Live == LiveMode.Watcher;
            }, 20_000), "live: " + scan.Live);
            var oldHost = scan.LiveHost!;
            var lease = scan.Current!;

            scan.StopLive();
            bool startedNow = scan.StartLiveForCurrent();
            // Started right away only if the previous watcher had already stopped; otherwise it starts once that one has.
            if (startedNow) Assert.Null(oldHost.BoundLease);
            else Assert.Null(scan.LiveHost);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                ui.RunAll();
                return scan.LiveHost != null && scan.Live == LiveMode.Watcher;
            }, 20_000), "the deferred start never happened: " + scan.Live);
            Assert.NotSame(oldHost, scan.LiveHost);
            Assert.True(oldHost.IsDisposed);
            Assert.Null(oldHost.BoundLease);
            Assert.Same(lease, scan.LiveHost!.BoundLease);
        }
        finally
        {
            scan.Dispose();
            ui.RunAll();
        }
    }

    [Fact]
    public void Recycle_leaves_the_store_to_the_watcher_only_while_one_still_applies_changes()
    {
        var scan = new ScanController(new QueueContext());
        try
        {
            scan.Live = LiveMode.Usn;
            Assert.True(scan.LiveWatcherActive);
            scan.Live = LiveMode.Watcher;
            Assert.True(scan.LiveWatcherActive);
            scan.Live = LiveMode.Off;
            Assert.False(scan.LiveWatcherActive);
            // A stale USN watcher has stopped reading the journal: nobody would remove recycled items.
            scan.Live = LiveMode.Stale;
            Assert.False(scan.LiveWatcherActive);
        }
        finally
        {
            scan.Dispose();
        }
    }

    [Fact]
    public void Legend_strip_never_reserves_an_empty_row()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(Settings.ThemeMode.Light);
            using var t = new FixtureTree();
            var lease = new StoreLease(t.Store, initialRefs: 2);
            var selection = new SelectionService();
            using var form = new Form
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-20000, -20000),
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
            };
            // Narrow: one legend entry per row, so the four extensions overflow the two-row strip.
            form.ClientSize = new Size(form.LogicalToDeviceUnits(170), form.LogicalToDeviceUnits(300));
            var tm = new TreemapControl(selection, new ViewOptions()) { Dock = DockStyle.Fill };
            form.Controls.Add(tm);
            form.Show();
            tm.SetStore(lease, null);
            selection.Reset(new StoreTopology(t.Store));
            Assert.True(TreemapControlTests.PumpUntil(() => !tm.IsRenderBusy && tm.CurrentFrameTag is { Complete: true } && tm.Legend.Count > 0), "no frame");

            var shown = Enumerable.Range(0, tm.Legend.Count).Select(tm.LegendItemBounds).Where(r => !r.IsEmpty).ToList();
            Assert.NotEmpty(shown);
            Assert.True(shown.Count < tm.Legend.Count, "the strip should overflow in this size");
            int rows = shown.Select(r => r.Y).Distinct().Count();
            Assert.InRange(rows, 1, 2);
            var bounds = tm.LegendBounds;
            // Exactly the rows in use plus the padding (it used to reserve a third, empty row over the tiles).
            Assert.Equal(rows * shown[0].Height + tm.LogicalToDeviceUnits(6), bounds.Height);
            Assert.True(shown.Max(r => r.Bottom) <= bounds.Bottom);
            tm.SetStore(null, null);
            form.Close();
        });
    }

    [Fact]
    public void Legend_strip_sits_below_the_map_instead_of_covering_tiles()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(Settings.ThemeMode.Light);
            using var t = new FixtureTree();
            var lease = new StoreLease(t.Store, initialRefs: 2);
            var selection = new SelectionService();
            using var form = new Form
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-20000, -20000),
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
            };
            form.ClientSize = new Size(form.LogicalToDeviceUnits(420), form.LogicalToDeviceUnits(300));
            var tm = new TreemapControl(selection, new ViewOptions()) { Dock = DockStyle.Fill };
            form.Controls.Add(tm);
            form.Show();
            tm.SetStore(lease, null);
            selection.Reset(new StoreTopology(t.Store));
            Assert.True(TreemapControlTests.PumpUntil(() => !tm.IsRenderBusy && tm.CurrentFrameTag is { Complete: true } && tm.Legend.Count > 0), "no frame");

            var legend = tm.LegendBounds;
            Assert.False(legend.IsEmpty);
            // The map is rendered above the strip: the frame is exactly as tall as the area the strip leaves free.
            int mapHeight = tm.ClientSize.Height - legend.Height;
            Assert.True(TreemapControlTests.PumpUntil(() => !tm.IsRenderBusy && tm.CurrentFrame is { } f && f.Height == mapHeight),
                "the map was not re-rendered above the legend strip");
            Assert.Equal(mapHeight, legend.Top);
            tm.SetStore(null, null);
            form.Close();
        });
    }

    [Fact]
    public void Start_screen_rebuilds_dispose_every_old_child()
    {
        TreemapControlTests.RunSta(() =>
        {
            using var panel = new Panel();
            var children = Enumerable.Range(0, 7).Select(i => new LinkLabel { Text = "p" + i.ToString(CultureInfo.InvariantCulture) }).ToArray();
            panel.Controls.AddRange(children);
            _ = panel.Handle;
            foreach (var c in children) _ = c.Handle;
            Controls.StartScreen.DisposeChildren(panel);
            Assert.Empty(panel.Controls);
            Assert.All(children, c => Assert.True(c.IsDisposed, c.Text + " leaked"));
        });
    }

    [Fact]
    public void Fast_scans_never_read_as_zero_seconds()
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        Assert.Equal("0,03", MainForm.FormatSeconds(0.027, tr));
        Assert.Equal("0,01", MainForm.FormatSeconds(0.001, tr));
        Assert.Equal("0,50", MainForm.FormatSeconds(0.5, tr));
        Assert.Equal("1,0", MainForm.FormatSeconds(0.996, tr));
        Assert.Equal("2,8", MainForm.FormatSeconds(2.84, tr));
        Assert.Equal("0.27", MainForm.FormatSeconds(0.27, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Directory_engine_fallback_notice_is_localized()
    {
        Loc.Initialize(Loc.Turkish);
        string text = EngineNotices.Localize(@"Dir: Directory not found: C:\gone");
        Assert.Contains(Loc.T(S.NoticeDirNotFound), text, StringComparison.Ordinal);
        Assert.Contains(@"(C:\gone)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory not found", text, StringComparison.Ordinal);
    }
}
