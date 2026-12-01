using System.Globalization;
using DiskLens.App.Controls;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Startup;
using DiskLens.App.Views;
using DiskLens.Core.Format;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.App;

internal sealed partial class MainForm
{
    private readonly ToolStripStatusLabel _stState = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _stSearch = new() { Visible = false };
    private readonly ToolStripStatusLabel _stFree = new();
    /// <summary>"Hesaplanmayan: X" (plan §7): Used − root Allocated, for a complete scan of a volume root.</summary>
    private readonly ToolStripStatusLabel _stUnaccounted = new() { Visible = false };
    private readonly ToolStripStatusLabel _stCounts = new();
    private readonly ToolStripStatusLabel _stCluster = new();
    private readonly ToolStripStatusLabel _stEngine = new();
    private readonly ToolStripStatusLabel _stLive = new();
    private readonly ToolStripStatusLabel _stErrors = new() { IsLink = true, Visible = false };

    private void BuildStatusBar()
    {
        foreach (var l in new[] { _stSearch, _stFree, _stUnaccounted, _stCounts, _stCluster, _stEngine, _stLive, _stErrors })
        {
            l.BorderSides = ToolStripStatusLabelBorderSides.Left;
            l.Padding = new Padding(4, 0, 4, 0);
        }
        _stErrors.Click += (_, _) => ShowErrors();
        _status.Items.AddRange([_stState, _stSearch, _stFree, _stUnaccounted, _stCounts, _stCluster, _stEngine, _stLive, _stErrors]);
    }

    /// <summary>The status texts (tests).</summary>
    internal string FreeStatusText => _stFree.Text ?? "";
    internal string? UnaccountedStatusText => _stUnaccounted.Available ? _stUnaccounted.Text : null;
    internal string SearchStatusText => _stSearch.Text ?? "";

    // ---- starting / stopping -----------------------------------------------------------------

    private ScanRequest BuildRequest(string path) => new()
    {
        RootPath = path,
        Engine = _cl.Engine ?? _settings.Engine,
        Options = new ScanOptions
        {
            ThreadCount = _cl.Threads ?? _settings.Threads,
            SkipUnpopulatedCloudDirs = _settings.SkipUnpopulatedCloudDirs,
            CountHardLinksOnce = _settings.CountHardLinksOnce,
            ShowNtfsMetadata = _settings.ShowNtfsMetadata,
            IncludeDirIndexAllocation = _settings.IncludeDirIndexAllocation,
        },
    };

    /// <summary>Scans <paramref name="path"/>, or re-roots the shown complete MFT store when it already contains it (no rescan).</summary>
    private void StartScan(string path) => StartScanCore(path, allowReRoot: true);

    /// <summary>Always rescans (Refresh / F5 / Tara on the current path).</summary>
    private void Rescan(string path) => StartScanCore(path, allowReRoot: false);

    private void StartScanCore(string path, bool allowReRoot)
    {
        string? normalized = CommandLine.TryNormalizePath(path, out string? err);
        if (normalized == null)
        {
            _infoBar.ShowNotice("start", () => Loc.F(S.ErrorPathNotFound, path) + (err != null ? " (" + err + ")" : ""), warning: true);
            if (TraceTiming.Enabled) WaitForIdleThenExit(scanned: false);
            return;
        }
        if (allowReRoot && TryReRoot(normalized)) return;
        _infoBar.HideIf("start");
        _infoBar.HideIf("notice");
        _infoBar.HideIf("fault");
        _infoBar.HideIf("mft");
        _infoBar.HideIf("stale");
        _infoBar.HideIf("live");
        _infoBar.HideIf("device");
        _infoBar.HideIf("render");
        // Synthetic MFT nodes are named in the UI language of the scan.
        DiskLens.Engines.Mft.MftSyntheticNames.Orphans = Loc.T(S.MftOrphans);
        DiskLens.Engines.Mft.MftSyntheticNames.NtfsMetadata = Loc.T(S.MftNtfsMetadata);
        _lastItems = 0;
        _lastItemsAtMs = Environment.TickCount64;
        _itemsPerSecond = 0;
        _searchResults = [];
        _searchQuery = "";
        _searchStore = null;
        _stSearch.Visible = false;
        TrimBeforeScan();
        WarmTreePaintOnce();
        _scan.Start(BuildRequest(normalized), live: LiveEnabled);
        // The path becomes a recent one once the scan actually started (OnEngineChosen), not before its folder was found.
        ShowWorkspace(true);
        Text = normalized + " — " + Loc.T(S.AppName);
        _progressTimer.Interval = 200;
        _progressTimer.Start();
        UpdateToolbarState();
        UpdateStatus();
    }

    private (long Before, long After, double Ms) _lastTrim = (-1, -1, -1);

    /// <summary>
    /// Releases the startup code and mapped pages before the scan's threads start (see <see cref="WorkingSetTrim"/>): the scan is
    /// about to grow the process by hundreds of MB, and those pages are never touched by it.
    /// </summary>
    private void TrimBeforeScan()
    {
        double t0 = TraceTiming.NowMs;
        _lastTrim = WorkingSetTrim.TrimSharedPages();
        TraceTiming.Span("trimSharedPages", t0);
    }

    private void RefreshScan()
    {
        if (_scan.IsScanning || _scan.CurrentPath == null) return;
        Rescan(_scan.CurrentPath);
    }

    // ---- scan controller events --------------------------------------------------------------

    private void OnScanStateChanged()
    {
        _tree.IsScanActive = _scan.IsScanning;
        SetUiPriority(_scan.IsScanning);
        UpdateToolbarState();
        UpdateStatus();
    }

    /// <summary>
    /// While a scan runs the UI thread runs above normal priority. The scan's own threads are below normal, but the
    /// treemap renderer, the stats passes and every other process on the machine compete at normal priority; on a busy
    /// machine a 8 ms paint was stretched to 60–110 ms of wall time by preemption. The UI thread is idle most of the
    /// time, so the boost costs nothing; it ends with the scan.
    /// </summary>
    private void SetUiPriority(bool scanning)
    {
        var target = scanning ? ThreadPriority.AboveNormal : ThreadPriority.Normal;
        try
        {
            if (Thread.CurrentThread.Priority != target) Thread.CurrentThread.Priority = target;
        }
        catch (ThreadStateException) { }
    }

    private void OnStoreAttached(NodeStore store)
    {
        double t0 = TraceTiming.NowMs;
        try { OnStoreAttachedCore(store); }
        finally { TraceTiming.Span("storeAttached", t0); }
    }

    private void OnStoreAttachedCore(NodeStore store)
    {
        var lease = _scan.Current;
        _tree.IsScanActive = _scan.IsScanning;
        _tree.SetStore(lease);
        // The treemap takes the store before the selection reset announces the new root.
        _treemap.SetStore(lease, _scan.Session?.Volume ?? store.Volume);
        _selection.Reset(new StoreTopology(store));
        _extView.SetContext(lease, store.ScanRoot);
        _topView.SetContext(lease, store.ScanRoot);
        _lastStoreVersion = store.Version;
        UpdateBreadcrumb();
        UpdateNavButtons();
        UpdateToolbarState();
        UpdateStatus();
        TrackDevices();
        MaybeShowAdminHint(store);
    }

    private void MaybeShowAdminHint(NodeStore store)
    {
        if (ElevationService.IsElevated) return;
        string path = store.RootPath;
        // A forced MFT request that cannot run gets its own notice (OnEngineChosen), even when this hint was dismissed.
        if (_scan.CurrentRequest?.Engine == ScanEngineKind.Mft) return;
        if (_settings.AdminHintDismissed) return;
        var volume = _scan.Session?.Volume ?? store.Volume;
        if (!DriveCatalog.BenefitsFromElevation(store.RootPath, volume)) return;
        if (_infoBar.CurrentKey is "mft") return;
        _infoBar.ShowNotice("admin", () => Loc.T(S.InfoAdminHint), warning: false,
            (() => Loc.T(S.InfoRestartAdmin), () => RestartElevated(path)),
            (() => Loc.T(S.InfoDontShowAgain), () => { _settings.AdminHintDismissed = true; _infoBar.HideBar(); }));
    }

    private void OnScanFinished(ScanSession session)
    {
        double t0 = TraceTiming.NowMs;
        try { OnScanFinishedCore(session); }
        finally { TraceTiming.Span("scanFinished", t0); }
    }

    private void OnScanFinishedCore(ScanSession session)
    {
        _tree.IsScanActive = false;
        _tree.RefreshRows(resort: true);
        _extView.MarkDirty();
        _topView.MarkDirty();
        _treemap.OnStoreChanged(); // final, sorted layout (cached) with exact colors
        var store = _scan.Store;
        if (store != null) _lastStoreVersion = store.Version;
        // Live updates switched on in the Options while this scan ran (it started without a watcher): start them now.
        if (LiveEnabled && _scan.LiveHost == null && session.Phase != ScanPhase.Failed && ReferenceEquals(session.Store, store))
            _scan.StartLiveForCurrent();
        UpdateBreadcrumb();
        UpdateToolbarState();
        UpdateStatus();
        _progressTimer.Interval = 1000; // keep watching for version bumps (live updates, recycle)

        if (session.Phase == ScanPhase.Failed)
        {
            string reason = session.Fault?.Message ?? session.PhaseDetail ?? "";
            _infoBar.ShowNotice("fault", () => Loc.F(S.InfoScanFault, reason), warning: true);
        }
        else if (!string.IsNullOrEmpty(session.Notice))
        {
            string notice = session.Notice;
            _infoBar.ShowNotice("notice", () => Loc.F(S.InfoScanNotice, EngineNotices.Localize(notice)), warning: true);
        }
        if (store?.Phase == StorePhase.Stale)
            _infoBar.ShowNotice("stale", () => Loc.T(S.InfoStale), warning: true, (() => Loc.T(S.InfoRescan), RefreshScan));

        TraceTiming.MarkScanComplete();
        if (_cl.ExpandLevel is int level) _tree.ExpandToLevel(level);
        ScheduleSettle();
        if (TraceTiming.Enabled) WaitForIdleThenExit(scanned: true);
        if (!TraceTiming.Enabled) _settingsService.Save(_settings);
    }

    /// <summary>--trace-timing: mark the first idle after the scan, write the JSON, exit with --exit-when-done.</summary>
    private void WaitForIdleThenExit(bool scanned)
    {
        void OnIdle(object? sender, EventArgs e)
        {
            Application.Idle -= OnIdle;
            TraceTiming.MarkIdle();
            WriteTrace(scanned);
            if (_cl.ScreenshotFile == null && _cl.TreemapScreenshotFile == null)
            {
                if (_cl.ExitWhenDone) BeginInvokeSafe(Close);
                return;
            }
            // Screenshot runs wait for the debounced File Types / Largest Files jobs and the final treemap frame.
            int waited = 0;
            var shotTimer = new System.Windows.Forms.Timer { Interval = 100 };
            shotTimer.Tick += (_, _) =>
            {
                waited += shotTimer.Interval;
                if (waited < 900 || (waited < 10_000 && !TreemapSettled)) return;
                shotTimer.Dispose();
                if (_cl.ScreenshotFile != null) SaveScreenshot(_cl.ScreenshotFile);
                if (_cl.TreemapScreenshotFile != null) SaveTreemapScreenshot(_cl.TreemapScreenshotFile);
                WriteTrace(scanned); // again, now with the treemap's settled frame
                if (_cl.ExitWhenDone) BeginInvokeSafe(Close);
            };
            shotTimer.Start();
        }
        // Let the completion repaint happen first; without a scan give the drive cards time to fill in.
        _tree.Invalidate();
        if (scanned) { Application.Idle += OnIdle; return; }
        var settle = new System.Windows.Forms.Timer { Interval = 1500 };
        settle.Tick += (_, _) => { settle.Dispose(); Application.Idle += OnIdle; };
        settle.Start();
    }

    private bool TreemapSettled =>
        _scan.Store == null || (!_treemap.IsRenderBusy && _treemap.CurrentFrameTag is { Complete: true } tag && tag.Root == _selection.TreemapRoot);

    private void WriteTrace(bool scanned)
    {
        var s = _scan.Session;
        var store = _scan.Store;
        var extra = new List<KeyValuePair<string, double>>
        {
            new("treemapFrames", _treemap.FramesShown),
        };
        if (_tmFirstFrameAtMs >= 0) extra.Add(new("treemapFirstFrameAtMs", _tmFirstFrameAtMs));
        if (_tmCompleteFrameAtMs >= 0) extra.Add(new("treemapCompleteFrameAtMs", _tmCompleteFrameAtMs));
        if (_treemap.CurrentFrame is { } f)
        {
            extra.Add(new("treemapLayoutMs", f.LayoutTime.TotalMilliseconds));
            extra.Add(new("treemapRasterMs", f.RasterTime.TotalMilliseconds));
            extra.Add(new("treemapRects", f.Layout?.Count ?? 0));
            extra.Add(new("treemapLabels", _treemap.LabelCount));
        }
        if (_tmMaxComposeMs >= 0) extra.Add(new("treemapMaxComposeMs", _tmMaxComposeMs));
        if (_lastTrim.Before >= 0)
        {
            extra.Add(new("trimWorkingSetBeforeBytes", _lastTrim.Before));
            extra.Add(new("trimWorkingSetAfterBytes", _lastTrim.After));
            extra.Add(new("trimMs", _lastTrim.Ms));
        }
        TraceTiming.Write(_scan.CurrentPath, s?.EngineName, s?.ItemsProcessed ?? 0, store?.NodeCount ?? 0,
            s?.Elapsed.Elapsed.TotalMilliseconds ?? 0, scanned ? (s?.Phase.ToString() ?? "None") : "NoScan", _heartbeat.MaxStallEverMs,
            _heartbeat.LongStalls, extra);
    }

    /// <summary>Diagnostics (--screenshot): the window as DWM composes it (PrintWindow: works while occluded), as PNG.</summary>
    private void SaveScreenshot(string file)
    {
        try
        {
            Refresh();
            var b = Bounds;
            using var bmp = new Bitmap(Math.Max(1, b.Width), Math.Max(1, b.Height));
            bool ok;
            using (var g = Graphics.FromImage(bmp))
            {
                nint hdc = g.GetHdc();
                try { ok = Interop.User32Ex.PrintWindow(Handle, hdc, Interop.User32Ex.PW_RENDERFULLCONTENT) != 0; }
                finally { g.ReleaseHdc(hdc); }
                if (!ok) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
            }
            bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException or IOException or ArgumentException) { }
    }

    /// <summary>Diagnostics (--treemap-screenshot): the treemap pane through its own paint path, as PNG.</summary>
    private void SaveTreemapScreenshot(string file)
    {
        try
        {
            using var bmp = _treemap.Snapshot();
            bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or IOException or ArgumentException) { }
    }

    private void OnProgressTick()
    {
        double t0 = TraceTiming.NowMs;
        try { OnProgressTickCore(); }
        finally { TraceTiming.Span("progressTick", t0); }
    }

    private void OnProgressTickCore()
    {
        _tick++;
        var store = _scan.Store;
        if (_scan.IsScanning)
        {
            if (_tick % 5 == 0) CollectScanGarbage();
            if (IsMinimized)
            {
                // Nothing is drawn: no re-sort, no relayout; the views are marked stale and catch up on restore.
                if (_tick % 10 == 0) { _extView.MarkDirty(); _topView.MarkDirty(); }
                return;
            }
            _tree.Invalidate();
            // While the store is finalized (sorting children, freeing scan buffers: the moment of peak memory) no
            // intermediate relayout or stats pass is started; completion recomputes everything a moment later.
            bool finalizing = _scan.Session?.Phase == ScanPhase.Finalizing;
            if (_tick % 5 == 0)
            {
                _tree.RefreshRows(resort: true);         // 1 Hz re-sort with a fixed anchor
                if (!finalizing) _treemap.OnScanProgress(); // and at most one relayout per second
            }
            if (_tick % 10 == 0 && !finalizing) { _extView.MarkDirty(); _topView.MarkDirty(); }
            UpdateStatus();
            return;
        }
        if (store != null && store.Version != _lastStoreVersion)
        {
            _lastStoreVersion = store.Version;
            _tree.RefreshRows(resort: false);
            _selection.Repair();
            _extView.MarkDirty();
            _topView.MarkDirty();
            if (!_scan.LiveWatcherActive) _treemap.OnStoreChanged(); // live batches drive the treemap themselves
            UpdateBreadcrumb();
            UpdateStatus();
        }
    }

    /// <summary>Quiet time after a scan (or after startup without one) before <see cref="Settle"/> runs.</summary>
    internal const int SettleDelayMs = 3000;

    /// <summary>Restarts the settle countdown.</summary>
    private void ScheduleSettle()
    {
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    /// <summary>Settle passes run so far (tests).</summary>
    internal int SettleCount { get; private set; }

    /// <summary>
    /// Once things are quiet after a scan: one compacting full collection gives back what the end of the scan left behind
    /// (live updates attach right after completion and build their hard-link index with ~9 MB of temporary copies, the
    /// final stats and treemap passes add more; nothing allocates afterwards, so no collection would otherwise run), then
    /// the shared pages touched by that burst are dropped from the working set (<see cref="WorkingSetTrim"/>). The pause
    /// is a few milliseconds, seconds after the last scan activity.
    /// </summary>
    private void Settle()
    {
        if (_closing || IsDisposed) return;
        if (_scan.IsScanning || _scan.IsPreparing || _treemap.IsRenderBusy) { ScheduleSettle(); return; }
        double t0 = TraceTiming.NowMs;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        WorkingSetTrim.TrimSharedPages();
        SettleCount++;
        TraceTiming.Span("settle", t0);
    }

    /// <summary>Managed bytes allocated since the last scan-time gen0 collection that trigger the next one.</summary>
    internal const long ScanGarbageBytes = 4L << 20;
    private long _allocAtLastCollect = -1;

    /// <summary>
    /// 1 Hz during a scan: a collection once 4 MB were allocated since the last one. The workstation GC's gen0 budget is
    /// sized from the CPU cache (tens of MB here), and nothing allocates enough during a scan to reach it, so every paint
    /// string, stats pass and treemap layout of the scan used to stay in the working set until the GC at the end of the
    /// scan (12–15 MB on C:\, much of it the File Types pass's large-object accumulators every 2 s). The scan threads are
    /// in kernel calls (preemptive mode) and do not delay the suspension.
    /// </summary>
    private void CollectScanGarbage()
    {
        long allocated = GC.GetTotalAllocatedBytes();
        if (_allocAtLastCollect < 0) { _allocAtLastCollect = allocated; return; }
        if (allocated - _allocAtLastCollect < ScanGarbageBytes) return;
        _allocAtLastCollect = allocated;
        double t0 = TraceTiming.NowMs;
        // A background (concurrent) full collection: the stats passes' accumulators are large objects, which a gen0
        // collection never frees. The UI thread is only paused for the short blocking phases.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
        TraceTiming.Span("scanGC", t0);
    }

    // ---- status bar --------------------------------------------------------------------------

    /// <summary>
    /// Refreshes the status bar. Texts are set only when they changed and the strip lays out once: every Text/Visible
    /// change of a ToolStripStatusLabel otherwise re-lays out the whole strip (13 ms on the first update).
    /// </summary>
    private void UpdateStatus()
    {
        var c = Loc.Culture;
        var session = _scan.Session;
        var store = _scan.Store;
        _status.SuspendLayout();
        try
        {
            SetLabel(_stState, StateText(session, c), true);

            var volume = session?.Volume ?? store?.Volume;
            // Free space follows live changes (re-queried after live batches and recycles), not only the scan-time value.
            long free = volume == null ? 0 : _scan.FreeBytesOf(volume);
            SetLabel(_stFree, volume == null ? null : Loc.F(S.StatusFree, SizeFormatter.Format(free, SizeUnit.Auto, 1, c), SizeFormatter.Format(volume.TotalBytes, SizeUnit.Auto, 1, c)), volume != null);
            SetLabel(_stCluster, volume == null ? null : Loc.F(S.StatusCluster, SizeFormatter.FormatCount(volume.ClusterSize, c), volume.FileSystem), volume != null);
            long? unaccounted = VolumeSummary.Unaccounted(store, session, store?.Volume ?? volume, free);
            SetLabel(_stUnaccounted, unaccounted is long u ? Loc.F(S.StatusUnaccounted, SizeFormatter.Format(u, SizeUnit.Auto, 1, c)) : null, unaccounted != null);
            string unaccountedTip = unaccounted != null ? Loc.T(S.StatusUnaccountedTip) : "";
            if (!string.Equals(_stUnaccounted.ToolTipText, unaccountedTip, StringComparison.Ordinal)) _stUnaccounted.ToolTipText = unaccountedTip;

            string? counts = null;
            if (store != null)
            {
                uint root = store.ScanRoot;
                long files = store.GetFileCount(root), dirs = store.GetDirCount(root);
                counts = Loc.F(S.StatusCounts, Loc.Plural(files, S.CountFiles, S.CountFilesOne, SizeFormatter.FormatCount(files, c)),
                    Loc.Plural(dirs, S.CountFolders, S.CountFoldersOne, SizeFormatter.FormatCount(dirs, c)));
            }
            SetLabel(_stCounts, counts, store != null);

            string engine = session?.EngineName ?? store?.EngineName ?? "";
            if (engine.Length == 0 && _scan.CurrentChoice is { } choice) engine = choice.Primary switch
            {
                ScanEngineKind.Mft => "MFT",
                ScanEngineKind.Dir => "Dir",
                _ => "Reference",
            };
            SetLabel(_stEngine, Loc.F(S.StatusEngine, EngineNotices.EngineDisplayName(engine)), session != null);
            SetLabel(_stLive, Loc.F(S.StatusLive, _scan.Live switch
            {
                LiveMode.Usn => Loc.T(S.LiveUsn),
                LiveMode.Watcher => Loc.T(S.LiveWatcher),
                LiveMode.Stale => Loc.T(S.LiveStale),
                _ => Loc.T(S.LiveOff),
            }), session != null);
            string tip = LiveFallbackText() ?? "";
            if (!string.Equals(_stLive.ToolTipText, tip, StringComparison.Ordinal)) _stLive.ToolTipText = tip;
            int errors = session?.ErrorCount ?? 0;
            SetLabel(_stErrors, errors > 0 ? Loc.Plural(errors, S.StatusErrors, S.StatusErrorsOne, SizeFormatter.FormatCount(errors, c)) : null, errors > 0);
        }
        finally
        {
            _status.ResumeLayout(true);
        }
    }

    /// <summary>
    /// Measures the texts the first scan will show (status fields, digits, the bullet) once on a pool thread: the
    /// first measurement of new glyph runs costs 10–20 ms of GDI/shaping initialization, which otherwise landed on the
    /// UI thread on top of the first store attach.
    /// </summary>
    private void WarmTextInBackground()
    {
        var font = _status.Font;
        var treeFont = Font;
        var c = Loc.Culture;
        string[] samples =
        [
            Loc.F(S.StatusFree, SizeFormatter.Format(123L << 30, SizeUnit.Auto, 1, c), SizeFormatter.Format(931L << 30, SizeUnit.Auto, 1, c)),
            Loc.F(S.StatusCounts, Loc.F(S.CountFiles, SizeFormatter.FormatCount(1_234_567, c)), Loc.F(S.CountFolders, SizeFormatter.FormatCount(98_765, c))),
            Loc.F(S.StatusUnaccounted, SizeFormatter.Format(87L << 30, SizeUnit.Auto, 1, c)),
            Loc.F(S.StatusCluster, SizeFormatter.FormatCount(4096, c), "NTFS"),
            Loc.F(S.StatusEngine, Loc.T(S.EngineDir)) + Loc.F(S.StatusEngine, Loc.T(S.EngineMft)),
            Loc.F(S.StatusLive, Loc.T(S.LiveWatcher)) + Loc.F(S.StatusLive, Loc.T(S.LiveUsn)) + Loc.F(S.StatusLive, Loc.T(S.LiveOff)),
            Loc.F(S.StatusErrors, SizeFormatter.FormatCount(12, c)),
            Loc.F(S.StatusScanning, "1.234.567", "245.000", "00:03"),
            "0123456789,. %·…—ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyzçğıöşüÇĞİÖŞÜ[]()\\:_-",
        ];
        Task.Run(() =>
        {
            double t0 = TraceTiming.NowMs;
            try
            {
                foreach (string s in samples)
                {
                    TextRenderer.MeasureText(s, font);
                    TextRenderer.MeasureText(s, treeFont);
                    using var bold = new Font(treeFont, FontStyle.Bold);
                    TextRenderer.MeasureText(s, bold);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            TraceTiming.Span("warmText(bg)", t0);
        });
    }

    private bool _treePaintWarmed;

    /// <summary>
    /// The first scan start (after the first frame) warms the tree's paint path on a pool thread (see
    /// <see cref="TreePaintWarmup"/>); the first paint with real rows comes about a second later. Started at OnShown
    /// it competed with the window's own first paint (JIT and GDI font locks) and delayed it by ~20 ms.
    /// </summary>
    private void WarmTreePaintOnce()
    {
        if (_treePaintWarmed) return;
        _treePaintWarmed = true;
        var fonts = new TreePaintWarmup.Fonts(_tree.Font.Name, _tree.Font.SizeInPoints, Theming.Glyphs.FamilyName,
            Math.Max(6f, _tree.Font.SizeInPoints * 0.75f));
        var culture = Loc.Culture;
        var icons = _icons;
        Task.Run(() =>
        {
            double t0 = TraceTiming.NowMs;
            TreePaintWarmup.Run(fonts, culture, icons);
            TraceTiming.Span("warmTreePaint(bg)", t0);
        });
    }

    private static void SetLabel(ToolStripStatusLabel label, string? text, bool visible)
    {
        if (text != null && !string.Equals(label.Text, text, StringComparison.Ordinal)) label.Text = text;
        if (label.Available != visible) label.Available = visible; // Visible would also depend on the strip's own state
    }

    private string StateText(ScanSession? session, CultureInfo c)
    {
        if (_scan.IsPreparing && (session == null || ScanController.IsTerminal(session.Phase))) return Loc.T(S.StatusPreparing);
        if (session == null) return Loc.T(S.StatusReady);
        double secs = session.Elapsed.Elapsed.TotalSeconds;
        switch (session.Phase)
        {
            case ScanPhase.Finalizing:
                return Loc.T(S.StatusFinalizing);
            case ScanPhase.Complete:
                return Loc.F(S.StatusComplete, FormatSeconds(secs, c));
            case ScanPhase.Cancelled:
                return Loc.F(S.StatusCancelled, FormatSeconds(secs, c));
            case ScanPhase.Failed:
                return Loc.F(S.StatusFailed, session.Fault?.Message ?? session.PhaseDetail ?? "");
            default:
                long items = session.ItemsProcessed;
                long now = Environment.TickCount64;
                long dt = now - _lastItemsAtMs;
                if (dt >= 900)
                {
                    _itemsPerSecond = Math.Max(0, (items - _lastItems) * 1000.0 / dt);
                    _lastItems = items;
                    _lastItemsAtMs = now;
                }
                var el = session.Elapsed.Elapsed;
                string elapsed = ((int)el.TotalMinutes).ToString("00", CultureInfo.InvariantCulture) + ":" + el.Seconds.ToString("00", CultureInfo.InvariantCulture);
                return Loc.F(S.StatusScanning, SizeFormatter.FormatCount(items, c), SizeFormatter.FormatCount((long)_itemsPerSecond, c), elapsed);
        }
    }

    /// <summary>"2,8" s; below one second two decimals ("0,03"), so a fast scan never reads "Tamamlandı 0,0 sn".</summary>
    internal static string FormatSeconds(double secs, CultureInfo c) =>
        secs < 0.995 ? Math.Max(secs, 0.01).ToString("0.00", c) : secs.ToString("0.0", c);

    private void ShowErrors()
    {
        var session = _scan.Session;
        if (session == null) return;
        if (_errorForm is { IsDisposed: false })
        {
            _errorForm.Activate();
            return;
        }
        _errorForm = new ErrorListForm(session, _scan.Current);
        _errorForm.RestartRequested += () => RestartElevated(_scan.CurrentPath);
        _errorForm.FormClosed += (_, _) => _errorForm = null;
        _errorForm.Show(this);
    }
}
