using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows.Forms;
using DiskLens.App.Controls;
using DiskLens.App.Controls.Treemap;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Startup;
using DiskLens.App.Theming;
using DiskLens.App.Views;
using DiskLens.Core.Format;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Live;
using DiskLens.Treemap;

namespace DiskLens.App.Tests;

/// <summary>Regression tests for the wave-5 App findings (each fails without its fix). %TEMP% fixtures, not elevated.</summary>
public class Wave5FixTests
{
    /// <summary>A UI context that only queues: the test pumps it.</summary>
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

    /// <summary>Publishes nothing and runs until cancelled (an MFT scan stopped while it still reads the MFT).</summary>
    private sealed class NeverPublishesEngine : IScanEngine
    {
        public string Name => "Dir";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public Task RunAsync(ScanSession session, CancellationToken ct)
        {
            ct.WaitHandle.WaitOne(30_000);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("never cancelled");
        }
    }

    private static bool Pump(QueueContext ui, Func<bool> done, int timeoutMs = 20_000) =>
        SpinWait.SpinUntil(() =>
        {
            ui.RunAll();
            return done();
        }, timeoutMs);

    private static List<LiveHost> Hosts(ScanController scan)
    {
        var set = (HashSet<LiveHost>)typeof(ScanController).GetField("_hosts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scan)!;
        lock (set) return [.. set];
    }

    private static void SetCurrent(ScanController scan, StoreLease lease) =>
        typeof(ScanController).GetProperty(nameof(ScanController.Current))!.SetValue(scan, lease);

    /// <summary>True while another handle with read access to the folder is open (the directory watcher's watch handle).</summary>
    private static bool WatchHandleHeld(string folder)
    {
        using var h = Kernel32.CreateFile(folder, NtAccess.ListDirectory, 0, 0, NtAccess.OpenExisting, NtAccess.FlagBackupSemantics, 0);
        if (!h.IsInvalid) return false;
        Assert.Equal(32, Marshal.GetLastPInvokeError()); // anything else means the probe itself is broken
        return true;
    }

    private static bool Released(string folder) => SpinWait.SpinUntil(() => !WatchHandleHeld(folder), 3000);

    private static void KeyDown(Control c, Keys keys) =>
        typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(c, [new KeyEventArgs(keys)]);

    private static bool CmdKey(Control c, Keys keys)
    {
        var msg = new Message();
        object[] args = [msg, keys];
        return (bool)c.GetType().GetMethod("ProcessCmdKey", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(c, args)!;
    }

    private static Form OffscreenForm(Size client) => new()
    {
        StartPosition = FormStartPosition.Manual,
        Location = new Point(-20000, -20000),
        ClientSize = client,
        ShowInTaskbar = false,
        FormBorderStyle = FormBorderStyle.None,
    };

    // ---- concurrency-2: a scan cancelled before it publishes a store retires its live host ------------------

    [Fact]
    public void A_scan_cancelled_before_it_publishes_a_store_retires_its_live_host()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "a.bin"), new byte[100]);
        var ui = new QueueContext();
        EngineCatalog.EnginesOverride = _ => [new NeverPublishesEngine()];
        var scan = new ScanController(ui);
        try
        {
            // 1) Stopped while the engine runs (it publishes only at the end, like the MFT engine).
            scan.Start(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, live: true);
            LiveHost? host = null;
            Assert.True(Pump(ui, () => scan.Session != null && (host = Hosts(scan).FirstOrDefault()) != null && host.Service.Current != null), "early capture");
            Assert.True(WatchHandleHeld(dir.Path), "the early capture watches the folder");
            var first = scan.Session!;
            scan.Stop();
            Assert.True(Pump(ui, () => first.Phase == ScanPhase.Cancelled), "cancelled: " + first.Phase);
            Assert.Null(first.Store);
            Assert.True(Pump(ui, () => host!.IsStopped && Hosts(scan).Count == 0), "the host of the cancelled scan was never retired");
            Assert.True(Released(dir.Path), "the cancelled scan's watcher still holds the folder");
            Assert.Null(scan.LiveHost);

            // 2) Stop pressed while the target is still being prepared.
            scan.Start(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, live: true);
            scan.Stop();
            Assert.True(Pump(ui, () => !scan.IsPreparing && scan.Session is { Phase: ScanPhase.Cancelled } s && !ReferenceEquals(s, first) && Hosts(scan).Count == 0),
                "a scan stopped while preparing left its host running: " + Hosts(scan).Count.ToString(CultureInfo.InvariantCulture));
            Assert.True(Released(dir.Path));
        }
        finally
        {
            EngineCatalog.EnginesOverride = null;
            scan.Dispose();
            ui.RunAll();
        }
    }

    // ---- concurrency-4: StartLiveForCurrent never blocks the UI thread ---------------------------------------

    [Fact]
    public void Live_switched_on_after_the_scan_starts_its_watcher_off_the_ui_thread()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "a.bin"), new byte[100]);
        var ui = new QueueContext();
        var scan = new ScanController(ui);
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        try
        {
            scan.Start(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, live: false);
            Assert.True(Pump(ui, () => scan.Session?.Phase == ScanPhase.Complete && scan.Store != null), "scan");
            int uiThread = Environment.CurrentManagedThreadId;
            int startThread = -1;
            scan.BeforeLiveStart = _ =>
            {
                startThread = Environment.CurrentManagedThreadId;
                entered.Set();
                gate.Wait(10_000); // a slow SMB CreateFile
            };

            var sw = Stopwatch.StartNew();
            Assert.True(scan.StartLiveForCurrent());
            sw.Stop();
            Assert.True(entered.Wait(10_000), "the start never ran");
            Assert.NotEqual(uiThread, startThread);
            Assert.True(sw.ElapsedMilliseconds < 2000, "StartLiveForCurrent blocked its caller for " + sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms");
            var host = scan.LiveHost;
            Assert.NotNull(host); // StopLive and device removal reach it while it starts
            Assert.Null(host.Service.Current);
            gate.Set();
            Assert.True(Pump(ui, () => scan.Live == LiveMode.Watcher), "live: " + scan.Live);
            Assert.True(WatchHandleHeld(dir.Path));

            // Switched off while the next start is still opening the folder: a quiet cancel, nothing keeps running.
            scan.StopLive();
            Assert.True(Pump(ui, () => host.IsStopped && Hosts(scan).Count == 0), "the first watcher never stopped");
            entered.Reset();
            gate.Reset();
            Assert.True(scan.StartLiveForCurrent());
            Assert.True(entered.Wait(10_000));
            var second = scan.LiveHost!;
            scan.StopLive();
            gate.Set();
            Assert.True(Pump(ui, () => second.IsStopped && Hosts(scan).Count == 0), "the cancelled start left a watcher");
            Pump(ui, () => false, 300);
            Assert.Null(scan.LiveHost);
            Assert.Equal(LiveMode.Off, scan.Live);
            Assert.Equal(LiveFallbackReason.None, scan.LiveFallback);
            Assert.True(Released(dir.Path));
        }
        finally
        {
            gate.Set();
            scan.Dispose();
            ui.RunAll();
        }
    }

    // ---- semantics-4: hard-link secondaries get no share of the parent and are not counted ----------------

    [Fact]
    public void Hard_link_secondaries_get_no_share_of_the_parent_and_the_files_row_counts_only_counted_files()
    {
        Loc.Initialize(Loc.Turkish);
        using var t = new FixtureTree();
        var s = t.Store;
        s.Lock.EnterWriteLock();
        try { StoreMutator.SetHardLinkSecondary(s, t.A, secondary: true); }
        finally { s.Lock.ExitWriteLock(); }
        Assert.Equal(3100, s.GetTotalSize(t.Big)); // a.bin (5000) is no longer in big's total
        var tr = CultureInfo.GetCultureInfo("tr-TR");

        var rows = new RowList();
        rows.Reset(s, NodeStore.RootNode);
        long rootSize = rows.MetricOf(NodeStore.RootNode, MetricKind.Size);
        rows.Expand(rows.IndexOf(t.Big));
        uint bigFiles = RowList.PseudoKeyOf(s.DirIdOf[t.Big]);
        int pseudoRow = rows.IndexOf(bigFiles);
        var pseudo = TreeRowReader.Read(s, rows, pseudoRow, MetricKind.Size, rootSize, wantPath: false);
        Assert.Equal("[2 dosya]", CellFormatter.Format(pseudo, TreeColumn.Name, SizeUnit.Auto, 1, tr)); // both rows are listed
        Assert.Equal("1", CellFormatter.Format(pseudo, TreeColumn.Files, SizeUnit.Auto, 1, tr));   // one of them is counted
        Assert.Equal(1, rows.MetricOf(bigFiles, MetricKind.Files));

        rows.Expand(pseudoRow);
        var a = TreeRowReader.Read(s, rows, rows.IndexOf(t.A), MetricKind.Size, rootSize, wantPath: false);
        Assert.True(a.Secondary);
        Assert.Equal(5000, a.Size); // its own size is still shown
        Assert.Equal(0, a.ParentFraction);
        Assert.Equal(0, a.TotalFraction);
        Assert.Equal("0,0 %", CellFormatter.Format(a, TreeColumn.PercentParent, SizeUnit.Auto, 1, tr));
        var b = TreeRowReader.Read(s, rows, rows.IndexOf(t.B), MetricKind.Size, rootSize, wantPath: false);
        Assert.Equal(100 / 3100.0, b.ParentFraction, 6);
        long rootAlloc = rows.MetricOf(NodeStore.RootNode, MetricKind.Allocated);
        Assert.Equal(0, TreeRowReader.Read(s, rows, rows.IndexOf(t.A), MetricKind.Allocated, rootAlloc, wantPath: false).ParentFraction);
    }

    // ---- semantics-6: re-root only from a store built with the same options -------------------------------

    [Fact]
    public void Re_root_requires_the_build_options_and_language_of_the_request()
    {
        var o = new ScanOptions();
        Assert.True(EngineSelector.SameBuild(o, "tr", o with { ThreadCount = 7, SkipUnpopulatedCloudDirs = !o.SkipUnpopulatedCloudDirs }, "tr"));
        Assert.False(EngineSelector.SameBuild(o, "tr", o with { CountHardLinksOnce = !o.CountHardLinksOnce }, "tr"));
        Assert.False(EngineSelector.SameBuild(o, "tr", o with { ShowNtfsMetadata = !o.ShowNtfsMetadata }, "tr"));
        Assert.False(EngineSelector.SameBuild(o, "tr", o with { IncludeDirIndexAllocation = !o.IncludeDirIndexAllocation }, "tr"));
        Assert.False(EngineSelector.SameBuild(o, "tr", o, "en"));
        Assert.False(EngineSelector.SameBuild(null, "tr", o, "tr"));

        TreemapControlTests.RunSta(() =>
        {
            using var data = new TempDir();
            using var tree = new TempDir();
            Directory.CreateDirectory(Path.Combine(tree.Path, "alpha"));
            File.WriteAllBytes(Path.Combine(tree.Path, "alpha", "x.bin"), new byte[5_000]);
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            var svc = new SettingsService(data.Path);
            var settings = svc.Load();
            var form = new MainForm(settings, svc, CommandLine.Parse(["--no-live", tree.Path]), single: null)
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-20000, -20000),
                ShellIntegrationSyncEnabled = false,
            };
            var startScan = typeof(MainForm).GetMethod("StartScan", BindingFlags.Instance | BindingFlags.NonPublic)!;
            try
            {
                form.Show();
                Assert.True(TreemapControlTests.PumpUntil(() => form.Scan.Session?.Phase == ScanPhase.Complete && form.Scan.Store != null, 30_000), "scan");
                var session = form.Scan.Session!;
                var lease = form.Scan.Current!;
                Assert.Equal(session.Request.Options, lease.BuildOptions);
                Assert.Equal(Loc.Turkish, lease.BuildLanguage);
                form.Scan.Store!.EngineName = "MFT"; // pretend it is a complete whole-volume MFT store (the re-root rule)

                // "Count hard links once" changed in the Options: the store has the old semantics, so it is scanned anew.
                settings.CountHardLinksOnce = !settings.CountHardLinksOnce;
                string alpha = Path.Combine(tree.Path, "alpha");
                startScan.Invoke(form, [alpha]);
                Assert.True(TreemapControlTests.PumpUntil(() => !ReferenceEquals(session, form.Scan.Session) && form.Scan.Session?.Phase == ScanPhase.Complete &&
                    form.Scan.Session.Store != null && ReferenceEquals(form.Scan.Store, form.Scan.Session.Store), 30_000), "the old store was re-rooted instead");
                Assert.Equal(alpha, form.Scan.Store!.RootPath);
                Assert.Equal(settings.CountHardLinksOnce, form.Scan.Current!.BuildOptions!.CountHardLinksOnce);
            }
            finally
            {
                form.Close();
                Application.DoEvents();
            }
        });
    }

    // ---- semantics-7 / ux-4: "Hesaplanmayan" = Used − root Allocated ----------------------------------------

    [Fact]
    public void Unaccounted_space_is_used_minus_root_allocated_for_a_complete_volume_root_scan_only()
    {
        using var t = new FixtureTree();
        var store = t.Store;
        var volume = new VolumeInfo { RootPath = @"X:\", FileSystem = "NTFS", TotalBytes = 1_000_000, FreeBytes = 900_000 };
        var session = new ScanSession(new ScanRequest { RootPath = @"X:\" }, volume);
        session.PublishStore(store);
        session.SetPhase(ScanPhase.Complete);
        long alloc = store.GetTotalAlloc(NodeStore.RootNode);
        Assert.Equal(8192 + 5 * 4096, alloc);

        Assert.Equal(100_000 - alloc, VolumeSummary.Unaccounted(store, session, volume, 900_000));
        Assert.Equal(150_000 - alloc, VolumeSummary.Unaccounted(store, session, volume, 850_000)); // follows the live free value
        Assert.Equal(0, VolumeSummary.Unaccounted(store, session, volume, 999_000));                // never negative

        store.ScanRoot = t.Big; // a folder (or re-rooted) view: the volume figure means nothing there
        Assert.Null(VolumeSummary.Unaccounted(store, session, volume, 900_000));
        store.ScanRoot = NodeStore.RootNode;
        Assert.Null(VolumeSummary.Unaccounted(store, session, volume with { RootPath = @"Y:\" }, 900_000));
        var stopped = new ScanSession(new ScanRequest { RootPath = @"X:\" }, volume);
        stopped.PublishStore(store);
        stopped.SetPhase(ScanPhase.Cancelled); // partial totals
        Assert.Null(VolumeSummary.Unaccounted(store, stopped, volume, 900_000));
        Assert.Null(VolumeSummary.Unaccounted(null, session, volume, 900_000));

        Loc.Initialize(Loc.Turkish);
        Assert.StartsWith("Hesaplanmayan: ", Loc.F(S.StatusUnaccounted, "1 GB"), StringComparison.Ordinal);
    }

    // ---- ux-1: File Types and the treemap highlight stay in sync ------------------------------------------

    [Fact]
    public void A_click_on_the_focused_file_types_row_asks_for_its_highlight_again()
    {
        TreemapControlTests.RunSta(() =>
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
            Assert.True(TreemapControlTests.PumpUntil(() => ext.Rows.Count == 4), "file types");
            var grid = (FlatGrid)ext.Controls[0];
            var requests = new List<int>();
            ext.ExtensionHighlightRequested += requests.Add;
            var down = typeof(FlatGrid).GetMethod("OnRowMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
            down.Invoke(grid, [0, new MouseEventArgs(MouseButtons.Left, 1, 5, 30, 0)]);
            int e0 = ext.Rows[0].ExtId;
            Assert.Equal(new[] { e0, e0 }, requests); // focus change + click
            requests.Clear();
            down.Invoke(grid, [0, new MouseEventArgs(MouseButtons.Left, 1, 5, 30, 0)]); // the row is already focused
            Assert.Equal(new[] { e0 }, requests);

            // The highlight changed elsewhere: the focus follows it without asking for anything.
            requests.Clear();
            ext.SyncHighlight(ext.Rows[2].ExtId);
            Assert.Equal(2, grid.FocusedIndex);
            ext.SyncHighlight(-1);
            Assert.Equal(-1, grid.FocusedIndex);
            Assert.Empty(requests);
            form.Close();
        });
    }

    [Fact]
    public void Main_window_keeps_file_types_and_treemap_highlight_in_sync_and_follows_a_language_switch()
    {
        TreemapControlTests.RunSta(() =>
        {
            using var data = new TempDir();
            using var tree = new TempDir();
            File.WriteAllBytes(Path.Combine(tree.Path, "a.bin"), new byte[50_000]);
            File.WriteAllBytes(Path.Combine(tree.Path, "b.txt"), new byte[20_000]);
            File.WriteAllBytes(Path.Combine(tree.Path, "c.jpg"), new byte[5_000]);
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            var svc = new SettingsService(data.Path);
            var form = new MainForm(svc.Load(), svc, CommandLine.Parse(["--no-live", tree.Path]), single: null)
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-20000, -20000),
                ShellIntegrationSyncEnabled = false,
            };
            try
            {
                form.Show();
                Assert.True(TreemapControlTests.PumpUntil(() => form.Scan.Session?.Phase == ScanPhase.Complete && form.FileTypes.Rows.Count == 3, 30_000), "file types");
                var grid = (FlatGrid)form.FileTypes.Controls[0];
                var down = typeof(FlatGrid).GetMethod("OnRowMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
                void Click(int row) => down.Invoke(grid, [row, new MouseEventArgs(MouseButtons.Left, 1, 5, 30, 0)]);

                int ext0 = form.FileTypes.Rows[0].ExtId;
                Click(0);
                Assert.Equal(ext0, form.Selection.HighlightedExtension);
                Assert.Equal(ext0, form.Treemap.HighlightedExtension);
                // Esc in the treemap clears the highlight: the File Types row lets go of it too…
                KeyDown(form.Treemap, Keys.Escape);
                Assert.Equal(-1, form.Selection.HighlightedExtension);
                Assert.Equal(-1, grid.FocusedIndex);
                // …so clicking the same row highlights it again.
                Click(0);
                Assert.Equal(ext0, form.Treemap.HighlightedExtension);
                // A highlight from the legend moves the File Types focus to that extension.
                int ext2 = form.FileTypes.Rows[2].ExtId;
                form.Selection.HighlightExtension(ext2);
                Assert.Equal(2, grid.FocusedIndex);

                // Accessible names are localized and follow a language switch; so does the search status.
                Assert.Equal("Ağaç harita", form.Treemap.AccessibleName);
                Assert.Equal("Klasör ağacı", form.Tree.AccessibleName);
                Assert.Equal("Dosya Türleri", grid.AccessibleName);
                Assert.Equal("En Büyük Dosyalar", ((FlatGrid)form.LargestFiles.Controls[0]).AccessibleName);
                var tb = (ToolStripTextBox)typeof(MainForm).GetField("_tbSearch", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
                tb.Text = "b.txt";
                typeof(MainForm).GetMethod("RunSearch", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, [true]);
                Assert.True(TreemapControlTests.PumpUntil(() => form.SearchStatusText.StartsWith("Arama: 1 / 1", StringComparison.Ordinal), 10_000), "search: " + form.SearchStatusText);

                Loc.SetLanguage(Loc.English);
                Application.DoEvents();
                Assert.Equal("Treemap", form.Treemap.AccessibleName);
                Assert.Equal("Folder tree", form.Tree.AccessibleName);
                Assert.Equal("File Types", grid.AccessibleName);
                Assert.Equal("Largest Files", ((FlatGrid)form.LargestFiles.Controls[0]).AccessibleName);
                Assert.Equal("Search: 1 / 1", form.SearchStatusText);
            }
            finally
            {
                form.Close();
                Application.DoEvents();
                Loc.Initialize(Loc.Turkish);
            }
        });
    }

    // ---- ux-5 / ux-8: a failed start: one message, not recent, nothing to navigate; notices follow the language

    [Fact]
    public void A_failed_start_names_the_path_once_is_not_recent_disables_navigation_and_its_notice_follows_the_language()
    {
        Loc.Initialize(Loc.Turkish);
        Assert.Equal(Loc.F(S.ErrorScanStartFailed, @"D:\x", "Erişim engellendi."), MainForm.StartFailedText(@"D:\x", new UnauthorizedAccessException("Erişim engellendi.")));
        Assert.Equal(Loc.F(S.ErrorPathNotFound, @"D:\x"), MainForm.StartFailedText(@"D:\x", new DirectoryNotFoundException(@"D:\x")));

        TreemapControlTests.RunSta(() =>
        {
            using var data = new TempDir();
            using var tree = new TempDir();
            string missing = Path.Combine(tree.Path, "yok", "klasor");
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            var svc = new SettingsService(data.Path);
            var settings = svc.Load();
            var form = new MainForm(settings, svc, CommandLine.Parse(["--no-live", missing]), single: null)
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-20000, -20000),
                ShellIntegrationSyncEnabled = false,
            };
            try
            {
                form.Show();
                Assert.True(TreemapControlTests.PumpUntil(() => form.Notices.CurrentKey == "start" && !form.Scan.IsPreparing, 20_000), "start failure notice");
                Assert.Equal("Yol bulunamadı: " + missing, form.Notices.Message); // not "… (path)" again
                Assert.DoesNotContain(settings.RecentPaths, p => string.Equals(p, missing, StringComparison.OrdinalIgnoreCase));
                foreach (string name in new[] { "_navBack", "_navForward", "_navUp" })
                {
                    var button = (ToolStripButton)typeof(MainForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
                    Assert.False(button.Enabled, name + " is enabled with nothing to navigate");
                }

                Loc.SetLanguage(Loc.English);
                Application.DoEvents();
                Assert.Equal("Path not found: " + missing, form.Notices.Message);
            }
            finally
            {
                form.Close();
                Application.DoEvents();
                Loc.Initialize(Loc.Turkish);
            }
        });
    }

    [Fact]
    public void Info_bar_notices_built_from_functions_are_rebuilt_on_refresh_and_fixed_ones_stay()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var bar = new InfoBar();
            bar.ShowNotice("stale", () => Loc.T(S.InfoStale), warning: true, (() => Loc.T(S.InfoRescan), () => { }));
            Assert.Equal(Loc.T(S.InfoStale), bar.Message);
            Assert.Equal(new[] { "Yeniden tara" }, bar.ActionTexts);
            Loc.Initialize(Loc.English);
            bar.RefreshTexts();
            Assert.Equal("Live update events were lost; the results may be out of date.", bar.Message);
            Assert.Equal(new[] { "Rescan" }, bar.ActionTexts);
            bar.ShowNotice("x", "fixed", warning: false);
            Loc.Initialize(Loc.Turkish);
            bar.RefreshTexts();
            Assert.Equal("fixed", bar.Message);
        });
    }

    [Fact]
    public void Error_list_title_keeps_its_count_across_a_language_switch_and_says_1_error()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            try
            {
                var session = new ScanSession(new ScanRequest { RootPath = @"X:\" }, new VolumeInfo { RootPath = @"X:\", FileSystem = "NTFS" });
                using var t = new FixtureTree();
                session.ReportError(t.Sub, NtStatus.AccessDenied);
                using var errors = new ErrorListForm(session, new StoreLease(t.Store, initialRefs: 2));
                typeof(Form).GetMethod("OnLoad", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(errors, [EventArgs.Empty]);
                Assert.Equal("Tarama hataları — 1 hata", errors.Text);
                Loc.Initialize(Loc.English);
                errors.ApplyStrings();
                Assert.Equal("Scan errors — 1 error", errors.Text);
            }
            finally { Loc.Initialize(Loc.Turkish); }
        });
    }

    // ---- ux-2: render failures are recorded and shown once -----------------------------------------------

    [Fact]
    public void A_treemap_render_failure_writes_a_crash_report_and_shows_a_notice_once()
    {
        TreemapControlTests.RunSta(() =>
        {
            using var data = new TempDir();
            using var tree = new TempDir();
            File.WriteAllBytes(Path.Combine(tree.Path, "a.bin"), new byte[5_000]);
            string? oldDir = Environment.GetEnvironmentVariable(SettingsService.DataDirVariable);
            Environment.SetEnvironmentVariable(SettingsService.DataDirVariable, data.Path); // crash reports go to %TEMP%
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            var svc = new SettingsService(data.Path);
            var form = new MainForm(svc.Load(), svc, CommandLine.Parse(["--no-live", "--inject-fault", "render", tree.Path]), single: null)
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-20000, -20000),
                ShellIntegrationSyncEnabled = false,
            };
            try
            {
                Assert.True(form.Treemap.InjectRenderFault);
                form.Show();
                Assert.True(TreemapControlTests.PumpUntil(() => form.Scan.Session?.Phase == ScanPhase.Complete && form.RenderFailures > 0 &&
                    form.Notices.CurrentKey == "render", 30_000), "render failures: " + form.RenderFailures.ToString(CultureInfo.InvariantCulture));
                Assert.Contains("--inject-fault render", form.Notices.Message, StringComparison.Ordinal);
                Assert.Null(form.Treemap.CurrentFrame);
                string crashDir = Path.Combine(data.Path, "crash");
                var reports = Directory.GetFiles(crashDir, "crash-*.txt");
                Assert.Single(reports);
                Assert.Contains("treemap render", File.ReadAllText(reports[0]), StringComparison.Ordinal);

                // Every retry of the same view fails the same way: no second report.
                int failures = form.RenderFailures;
                form.Treemap.RequestRender();
                Assert.True(TreemapControlTests.PumpUntil(() => form.RenderFailures > failures, 10_000), "no retry");
                Assert.Single(Directory.GetFiles(crashDir, "crash-*.txt"));
            }
            finally
            {
                form.Close();
                Application.DoEvents();
                Environment.SetEnvironmentVariable(SettingsService.DataDirVariable, oldDir);
            }
        });
    }

    // ---- ux-9 / safety-3 / ux-10: treemap keys, "N small items" and the scan root ------------------------

    [Fact]
    public void Treemap_shortcut_keys_act_on_the_selection_and_a_small_items_tile_is_never_recycled_as_a_whole()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            using var t = new PolishFixture();
            var s = t.Store;
            var lease = new StoreLease(s, initialRefs: 3); // the fixture disposes the store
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
            var menus = new List<(uint Node, TreemapHitKind Kind)>();
            tm.ContextMenuRequested += (_, n, kind) => menus.Add((n, kind));

            // A file tile: Del, Ctrl+C and Alt+Enter reach the shared actions for it (the keys the menu shows).
            tm.HandleClick(tm.PointOf(t.Big)!.Value, MouseButtons.Left);
            KeyDown(tm, Keys.Delete);
            KeyDown(tm, Keys.Control | Keys.C);
            Assert.True(CmdKey(tm, Keys.Alt | Keys.Enter));
            Assert.Equal(new[] { (Keys.Delete, t.Big, false), (Keys.C, t.Big, false), (Keys.Enter, t.Big, false) }, keys);

            // The "N small items" tile stands for its folder: the menu and Del say so.
            int small = Enumerable.Range(0, layout.Count).Single(i => layout[i].Kind == TmKind.SmallItems && layout[i].Node == t.Many);
            var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(layout[small], frame.Width, frame.Height);
            tm.HandleClick(new Point((x0 + x1) / 2, (y0 + y1) / 2), MouseButtons.Right);
            Assert.Equal((t.Many, TreemapHitKind.SmallItems), menus[^1]);
            Assert.Equal(t.Many, selection.Selection);
            Assert.True(tm.SelectionIsAggregate);
            keys.Clear();
            KeyDown(tm, Keys.Delete);
            Assert.Equal(new[] { (Keys.Delete, t.Many, true) }, keys);
            // Selected some other way afterwards: a normal selection again.
            selection.SelectFromTree(t.Docs, viaKeyboard: false);
            Assert.False(tm.SelectionIsAggregate);

            // The shared menu: no Recycle for the small-items container, nor for the scan root after a re-root.
            var scan = new ScanController(new QueueContext());
            SetCurrent(scan, lease);
            using var shell = new ShellActions(scan, () => (SizeUnit.Auto, 1));
            var notices = new List<string>();
            shell.Notice += f => notices.Add(f());
            Assert.True(shell.PrepareMenu(tm, [t.Many], aggregate: true));
            Assert.False(shell.RecycleItem.Enabled);
            Assert.Equal(Loc.T(S.RecycleAggregate), shell.RecycleItem.ToolTipText);
            Assert.True(shell.CopyItem.Enabled && shell.ScanFolderItem.Enabled && shell.OpenItem.Enabled);
            Assert.True(shell.PrepareMenu(tm, [t.Many], aggregate: false));
            Assert.True(shell.RecycleItem.Enabled);
            shell.Invoke(tm, [t.Many], Keys.Delete, aggregate: true); // refused before any confirmation
            Assert.Equal(new[] { Loc.T(S.RecycleAggregate) }, notices);

            s.ScanRoot = t.Game; // a re-rooted store: the top row is the scan root, not the store root
            try
            {
                Assert.True(shell.PrepareMenu(tm, [t.Game], aggregate: false));
                Assert.False(shell.RecycleItem.Enabled);
                Assert.Equal(Loc.T(S.RecycleScanRoot), shell.RecycleItem.ToolTipText);
                notices.Clear();
                shell.Invoke(tm, [t.Game], Keys.Delete);
                Assert.Equal(new[] { Loc.T(S.RecycleScanRoot) }, notices);
            }
            finally { s.ScanRoot = NodeStore.RootNode; }
            tm.SetStore(null, null);
            form.Close();
        });
    }

    [Fact]
    public void Largest_files_forwards_the_shortcut_keys_of_the_focused_file()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            using var t = new FixtureTree();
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
            KeyDown(grid, Keys.Control | Keys.C);
            Assert.True(CmdKey(grid, Keys.Alt | Keys.Enter));
            Assert.Equal(new[] { (Keys.Delete, t.A), (Keys.C, t.A), (Keys.Enter, t.A) }, keys);
            form.Close();
        });
    }

    [Fact]
    public void Recycle_confirmation_names_what_goes()
    {
        Loc.Initialize(Loc.English);
        try
        {
            var five = Enumerable.Range(1, 5).Select(i => new ShellTarget((uint)i, @"C:\d\f" + i.ToString(CultureInfo.InvariantCulture), 10, false)).ToList();
            string text = ShellActions.ConfirmText(five, "50 B");
            Assert.StartsWith("Move 5 items (50 B) to the Recycle Bin?", text, StringComparison.Ordinal);
            Assert.Contains(@"C:\d\f1" + "\n" + @"C:\d\f2" + "\n" + @"C:\d\f3" + "\n… and 2 more", text, StringComparison.Ordinal);
            Assert.DoesNotContain(@"C:\d\f4", text, StringComparison.Ordinal);
            string one = ShellActions.ConfirmText([new ShellTarget(1, @"C:\Users\me\Projects", 64 << 20, true)], "64.0 MB");
            Assert.Equal("Move 1 item (64.0 MB) to the Recycle Bin?\n\n" + @"C:\Users\me\Projects", one);
        }
        finally { Loc.Initialize(Loc.Turkish); }
    }

    // ---- safety-1: names the shell would resolve to another item ------------------------------------------

    [Fact]
    public void Shell_path_rules_refuse_trailing_dots_and_spaces_reserved_characters_and_device_names()
    {
        foreach (string bad in new[]
        {
            @"C:\d\report.", @"C:\d\Backup ", @"C:\d\Backup \x.txt", @"C:\d\nul", @"C:\d\NUL.txt", @"C:\d\con", @"C:\d\aux.tar.gz",
            @"C:\d\com1", @"C:\d\LPT9", "C:\\d\\lpt\u00B2", @"C:\d\conout$", @"C:\d\a*b", @"C:\d\a?b", "C:\\d\\a\u0001b", @"\\server\share\x.",
        })
            Assert.True(ShellPathRules.Problem(bad) == S.PathUnsafeName, bad);
        foreach (string ok in new[]
        {
            @"C:\", @"C:\d\report.txt", @"C:\d\.gitignore", @"C:\d\console", @"C:\d\com10", @"C:\d\nullable.txt", @"C:\d\a b\c",
            @"\\server\share\x", @"\\server\share\", @"\\?\Volume{0e9a5f1e-0000-0000-0000-100000000000}\x", "D:\\çğıöşü İI.txt",
        })
            Assert.True(ShellPathRules.Problem(ok) == null, ok);
        Assert.Equal(S.PathTooLong, ShellPathRules.Problem(@"C:\" + new string('a', 300)));
    }

    [Fact]
    public void A_name_ending_in_a_dot_is_never_handed_to_the_shell_and_only_items_gone_under_their_exact_name_leave_the_store()
    {
        Loc.Initialize(Loc.Turkish);
        using var dir = new TempDir();
        string x = Path.Combine(dir.Path, "x"), xDot = x + ".";
        File.WriteAllBytes(PathNormalizer.ToExtended(x), new byte[10]);
        File.WriteAllBytes(PathNormalizer.ToExtended(xDot), new byte[20]);
        var session = ScanRunner.Run(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, [new DirScanEngine()]);
        var store = session.Store!;
        var lease = new StoreLease(store, initialRefs: 2);
        var scan = new ScanController(new QueueContext());
        try
        {
            uint nX = NodeStore.None, nXDot = NodeStore.None;
            foreach (uint c in store.GetChildren(NodeStore.RootDir))
            {
                string name = store.GetNameString(c);
                if (string.Equals(name, "x", StringComparison.Ordinal)) nX = c;
                else if (string.Equals(name, "x.", StringComparison.Ordinal)) nXDot = c;
            }
            Assert.NotEqual(NodeStore.None, nX);
            Assert.NotEqual(NodeStore.None, nXDot);
            SetCurrent(scan, lease);
            using var shell = new ShellActions(scan, () => (SizeUnit.Auto, 1));
            var target = Assert.Single(shell.Resolve([nXDot]));
            Assert.EndsWith(@"\x.", target.ShellPath, StringComparison.Ordinal);
            Assert.Equal(S.PathUnsafeName, target.ShellProblem); // SHFileOperation would recycle "x" for it

            var notices = new List<string>();
            shell.Notice += f => notices.Add(f());
            shell.Recycle([target]); // refused before the confirmation
            Assert.Equal(new[] { Loc.T(S.PathUnsafeName) }, notices);
            Assert.True(File.Exists(PathNormalizer.ToExtended(x)) && File.Exists(PathNormalizer.ToExtended(xDot)));
            using var owner = new Control();
            Assert.True(shell.PrepareMenu(owner, [nXDot], aggregate: false));
            Assert.False(shell.RecycleItem.Enabled || shell.OpenItem.Enabled || shell.PropertiesItem.Enabled || shell.RevealItem.Enabled);
            Assert.True(shell.CopyItem.Enabled);

            // "x" is gone, "x." is still there: only "x" leaves the store (a plain File.Exists("…\x.") tests "…\x").
            File.Delete(PathNormalizer.ToExtended(x));
            Assert.True(ShellActions.ExistsExactly(target));
            shell.RemoveFromStore(shell.Resolve([nX, nXDot]));
            Assert.True(SpinWait.SpinUntil(() => !store.IsLive(nX), 5000), "the recycled item stayed in the store");
            Assert.True(store.IsLive(nXDot), "the item that still exists was dropped from the store");
        }
        finally
        {
            scan.Dispose();
            lease.Release();
        }
    }

    // ---- safety-4: single-instance client trusts only a server of this user -------------------------------

    [Fact]
    public async Task Single_instance_client_allows_identification_only_and_trusts_only_a_server_of_this_user()
    {
        Assert.True(SingleInstance.IsTrustedServer((uint)Environment.ProcessId));
        Assert.False(SingleInstance.IsTrustedServer(4)); // System
        Assert.False(SingleInstance.IsTrustedServer(0));

        string name = "DiskLensTest-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1, 1);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync().ConfigureAwait(false);
            var head = new byte[16];
            int n = await server.ReadAsync(head).ConfigureAwait(false); // the client is still writing the rest
            TokenImpersonationLevel level = TokenImpersonationLevel.None;
            server.RunAsClient(() =>
            {
                using var id = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                level = id.ImpersonationLevel;
            });
            byte[]? rest = await SingleInstance.ReadPayloadAsync(server, CancellationToken.None).ConfigureAwait(false);
            return (level, n + (rest?.Length ?? -1_000_000));
        });
        string[] args = ["--lang", "en", new string('a', 60_000)];
        Assert.True(SingleInstance.TryForward(args, 5000, name));
        var (seen, total) = await serverTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TokenImpersonationLevel.Identification, seen);
        Assert.Equal(SingleInstance.Encode(args).Length, total);

        // The primary reads at most MaxPayloadBytes.
        using var huge = new MemoryStream(new byte[SingleInstance.MaxPayloadBytes + 1]);
        Assert.Null(await SingleInstance.ReadPayloadAsync(huge, CancellationToken.None));
        using var fits = new MemoryStream(new byte[SingleInstance.MaxPayloadBytes]);
        Assert.Equal(SingleInstance.MaxPayloadBytes, (await SingleInstance.ReadPayloadAsync(fits, CancellationToken.None))!.Length);
    }

    // ---- safety-5: the elevated instance gets the resolved path ------------------------------------------

    [Fact]
    public void Elevated_restart_resolves_subst_and_mapped_drives_before_handing_the_path_over()
    {
        Assert.Equal(@"C:\Data\x", ElevationService.PathForElevatedInstance(@"S:\x", p => string.Equals(p, @"S:\x", StringComparison.Ordinal) ? @"C:\Data\x" : p));
        Assert.Equal(@"\\server\share\x", ElevationService.PathForElevatedInstance(@"\\server\share\x", _ => throw new InvalidOperationException("UNC paths are not resolved")));
        Assert.Equal(@"S:\x", ElevationService.PathForElevatedInstance(@"S:\x", _ => throw new IOException("gone")));
        Assert.Null(ElevationService.PathForElevatedInstance(null, _ => "never"));
        using var dir = new TempDir();
        Assert.Equal(PathNormalizer.ResolveFinalPath(dir.Path), ElevationService.PathForElevatedInstance(dir.Path)); // the real resolver
    }

    // ---- ux-13: the crash dialog runs on an STA thread ----------------------------------------------------

    [Fact]
    public void Crash_dialog_work_from_a_background_thread_runs_on_an_sta_thread_and_copy_never_throws()
    {
        ApartmentState inside = ApartmentState.Unknown;
        bool copied = true;
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                CrashHandler.RunInSta(() => inside = Thread.CurrentThread.GetApartmentState());
                copied = CrashHandler.TryCopy("report"); // MTA: the clipboard refuses before it is touched
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(20)));
        Assert.Null(error);
        Assert.Equal(ApartmentState.STA, inside);
        Assert.False(copied);
    }

    // ---- ux-6: --inject-fault usn and invalid values ------------------------------------------------------

    [Fact]
    public void Inject_fault_accepts_scan_usn_render_only_and_usn_fails_the_live_attach()
    {
        Assert.Equal("usn", CommandLine.Parse(["--inject-fault", "USN"]).InjectFault);
        Assert.Equal("render", CommandLine.Parse(["--inject-fault", "render"]).InjectFault);
        var typo = CommandLine.Parse(["--inject-fault", "usm"]);
        Assert.Null(typo.InjectFault);
        Assert.Contains(typo.Errors, e => e.StartsWith("--inject-fault", StringComparison.Ordinal));

        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "a.bin"), new byte[100]);
        var ui = new QueueContext();
        var scan = new ScanController(ui);
        LiveHost.InjectLiveFault = true;
        try
        {
            scan.Start(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.True(Pump(ui, () => scan.Session?.Phase == ScanPhase.Complete && scan.LiveFallback == LiveFallbackReason.AttachFailed && scan.Live == LiveMode.Off),
                "live: " + scan.Live + " " + scan.LiveFallback);
            Assert.Contains("--inject-fault usn", scan.LiveNotice, StringComparison.Ordinal);
        }
        finally
        {
            LiveHost.InjectLiveFault = false;
            scan.Dispose();
            ui.RunAll();
        }
    }

    // ---- ux-7: English singular texts --------------------------------------------------------------------

    [Fact]
    public void English_texts_agree_with_a_count_of_one()
    {
        Loc.Initialize(Loc.English);
        try
        {
            var en = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("⚠ 1 error", Loc.Plural(1, S.StatusErrors, S.StatusErrorsOne, "1"));
            Assert.Equal("⚠ 2 errors", Loc.Plural(2, S.StatusErrors, S.StatusErrorsOne, "2"));
            Assert.Equal("1 file · 1 folder", Loc.F(S.StatusCounts, Loc.Plural(1, S.CountFiles, S.CountFilesOne, "1"), Loc.Plural(1, S.CountFolders, S.CountFoldersOne, "1")));
            Assert.Equal("[1 file]", CellFormatter.PseudoLabel(1, en));
            Assert.Equal("[2 files]", CellFormatter.PseudoLabel(2, en));
            Assert.Equal("1 small item", Loc.Plural(1, S.TmSmallItems, S.TmSmallItemsOne, "1"));
            Loc.Initialize(Loc.Turkish);
            Assert.Equal("⚠ 1 hata", Loc.Plural(1, S.StatusErrors, S.StatusErrorsOne, "1"));
            Assert.Equal("1 dosya · 3 klasör", Loc.F(S.StatusCounts, Loc.Plural(1, S.CountFiles, S.CountFilesOne, "1"), Loc.Plural(3, S.CountFolders, S.CountFoldersOne, "3")));
        }
        finally { Loc.Initialize(Loc.Turkish); }
    }

    // ---- ux-11: free space follows live changes -----------------------------------------------------------

    [Fact]
    public void Free_space_is_queried_again_after_the_scan_and_after_live_batches()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "a.bin"), new byte[100]);
        var ui = new QueueContext();
        var scan = new ScanController(ui) { FreeSpaceQuery = _ => 4242 };
        int changed = 0;
        scan.FreeSpaceChanged += () => changed++;
        try
        {
            scan.Start(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.True(Pump(ui, () => scan.Session?.Phase == ScanPhase.Complete && scan.Live == LiveMode.Watcher), "live: " + scan.Live);
            var volume = scan.Store!.Volume!;
            Assert.True(Pump(ui, () => changed > 0), "no query after the scan");
            Assert.Equal(4242, scan.FreeBytesOf(volume));
            Assert.Equal(4242, scan.FreeBytesOf(scan.Session!.Volume));

            scan.FreeSpaceQuery = _ => 5353; // the next live batch frees or takes space
            File.WriteAllBytes(Path.Combine(dir.Path, "b.bin"), new byte[70_000]);
            Assert.True(Pump(ui, () => scan.FreeBytesOf(volume) == 5353), "no query after a live batch");
            // Another volume keeps its own (scan-time) value.
            var other = new VolumeInfo { RootPath = @"Q:\", FileSystem = "NTFS", FreeBytes = 77, SerialNumber = 1 };
            Assert.Equal(77, scan.FreeBytesOf(other));
        }
        finally
        {
            scan.Dispose();
            ui.RunAll();
        }
    }

    [Fact]
    public void Treemap_free_space_tile_follows_the_owners_free_bytes()
    {
        TreemapControlTests.RunSta(() =>
        {
            Loc.Initialize(Loc.Turkish);
            ThemeManager.Initialize(ThemeMode.Light);
            using var t = new FixtureTree();
            var lease = new StoreLease(t.Store, initialRefs: 2);
            var selection = new SelectionService();
            using var form = OffscreenForm(new Size(640, 420));
            long free = 10_000;
            var tm = new TreemapControl(selection, new ViewOptions()) { Dock = DockStyle.Fill, FreeBytesOf = _ => free };
            form.Controls.Add(tm);
            form.Show();
            tm.SetStore(lease, new VolumeInfo { RootPath = @"X:\", FileSystem = "NTFS", FreeBytes = 8860 });
            selection.Reset(new StoreTopology(t.Store));
            Assert.True(TreemapControlTests.PumpUntil(() => !tm.IsRenderBusy && tm.CurrentFrame?.Layout?.Options.FreeSpaceWeight == 10_000), "first frame");
            free = 30_000; // live updates: the volume's free space grew
            tm.OnFreeSpaceChanged();
            Assert.True(TreemapControlTests.PumpUntil(() => !tm.IsRenderBusy && tm.CurrentFrame?.Layout?.Options.FreeSpaceWeight == 30_000), "the tile kept the old size");
            Assert.Equal(8860 + 30_000, tm.CurrentFrame!.Layout!.TotalWeight);
            tm.SetStore(null, null);
            form.Close();
        });
    }
}
