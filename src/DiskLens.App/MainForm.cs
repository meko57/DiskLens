using DiskLens.App.Controls;
using DiskLens.App.Controls.Treemap;
using DiskLens.App.Interop;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Startup;
using DiskLens.App.Theming;
using DiskLens.App.Views;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.App;

/// <summary>
/// Main window: toolbar, navigation row (Back/Forward/Up + breadcrumb), info bar, start screen, and the workspace
/// (tree on the left; treemap host on top of a File Types / Largest Files strip on the right), status bar.
/// </summary>
internal sealed partial class MainForm : Form, IMessageFilter
{
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly CommandLineOptions _cl;
    private readonly SingleInstance? _single;
    private readonly ScanController _scan;
    private readonly SelectionService _selection = new();
    private readonly ViewOptions _view = new();
    private readonly IconCache _icons;
    private readonly DriveCatalog _drives;
    private readonly ShellActions _shell;

    private readonly ToolStrip _toolbar = new() { GripStyle = ToolStripGripStyle.Hidden, Stretch = true, CanOverflow = true };
    private readonly Panel _navPanel = new() { Dock = DockStyle.Top };
    private readonly ToolStrip _navStrip = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Left, AutoSize = false, CanOverflow = false };
    private readonly BreadcrumbBar _breadcrumb = new() { Dock = DockStyle.Fill };
    private readonly InfoBar _infoBar = new();
    private readonly StatusStrip _status = new() { SizingGrip = true, ShowItemToolTips = true };
    private readonly StartScreen _start = new();
    private readonly SplitContainer _mainSplit = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.None };
    private readonly SplitContainer _rightSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly VirtualTreeGrid _tree;
    private readonly TreemapControl _treemap;
    private readonly DeviceRemovalNotifier _devices;
    private readonly TabStrip _tabs = new() { Dock = DockStyle.Top };
    private readonly Panel _tabContent = new() { Dock = DockStyle.Fill };
    private readonly ExtensionStatsView _extView;
    private readonly TopFilesView _topView;
    private readonly HeartbeatOverlay _heartbeat = new();

    private readonly System.Windows.Forms.Timer _progressTimer = new() { Interval = 200 };
    private readonly System.Windows.Forms.Timer _breadcrumbRetry = new() { Interval = 30 };
    private readonly System.Windows.Forms.Timer _settleTimer = new() { Interval = SettleDelayMs };
    private int _tick;
    private long _lastItems;
    private long _lastItemsAtMs;
    private double _itemsPerSecond;
    private long _lastStoreVersion = -1;
    private ErrorListForm? _errorForm;
    private bool _workspaceVisible;
    private bool _splitsApplied;
    private bool _closing;

    public MainForm(AppSettings settings, SettingsService settingsService, CommandLineOptions commandLine, SingleInstance? single)
    {
        _settings = settings;
        _settingsService = settingsService;
        _cl = commandLine;
        _single = single;
        var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _scan = new ScanController(ui);
        _icons = new IconCache(ui);
        _drives = new DriveCatalog(ui);
        _view.LoadFrom(settings);
        _shell = new ShellActions(_scan, () => (_view.Unit, _view.Decimals));
        _tree = new VirtualTreeGrid(_view, _icons) { Dock = DockStyle.Fill };
        _extView = new ExtensionStatsView(_view, _icons) { Dock = DockStyle.Fill };
        _topView = new TopFilesView(_view) { Dock = DockStyle.Fill, Visible = false, TopN = settings.TopN };
        _treemap = new TreemapControl(_selection, _view, _icons)
        {
            Dock = DockStyle.Fill,
            // --inject-fault render: the layout job throws on the render thread (the worker failure path).
            InjectRenderFault = string.Equals(commandLine.InjectFault, "render", StringComparison.Ordinal),
        };
        _treemap.ApplySettings(TreemapViewSettings.From(settings));
        _devices = new DeviceRemovalNotifier(() => IsHandleCreated ? Handle : 0);

        Text = Loc.T(S.AppName);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        Font = SystemFonts.MessageBoxFont ?? Font;
        MinimumSize = new Size(640, 420);
        Size = new Size(1280, 800);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = false;

        BuildToolbar();
        BuildNavigation();
        BuildStatusBar();
        BuildWorkspace();

        Controls.Add(_mainSplit);
        Controls.Add(_start);
        Controls.Add(_infoBar);
        Controls.Add(_navPanel);
        Controls.Add(_toolbar);
        Controls.Add(_status);
        Controls.Add(_heartbeat);
        _heartbeat.BringToFront();
        // With a path on the command line the workspace is part of the first frame (no start-screen flash).
        ShowWorkspace(commandLine.Path != null);

        WireEvents();
        RestoreTreeSettings();
        RestoreWindowBounds();
        ApplyStrings();
        ApplyTheme();
        Loc.Changed += OnLanguageChanged;
        ThemeManager.Changed += ApplyTheme;
        Application.AddMessageFilter(this);
        foreach (var c in new Control[] { _mainSplit, _start, _infoBar, _navPanel, _toolbar, _status })
            c.VisibleChanged += (_, _) => EnsureDockOrder();
        EnsureDockOrder();
    }

    /// <summary>
    /// Re-asserts the docking order. WinForms syncs the child collection with the native z-order when a child is
    /// shown (and once while the ToolStrip handle is created), which would otherwise reshuffle the docked rows.
    /// Docking runs from the highest index down: status bar, toolbar, navigation row, info bar, then the fill panes.
    /// </summary>
    private void EnsureDockOrder()
    {
        // The info bar is an overlay (not docked): it sits on top of the z-order and never reflows the workspace.
        Control[] order = [_heartbeat, _infoBar, _mainSplit, _start, _navPanel, _toolbar, _status];
        bool ok = true;
        for (int i = 0; i < order.Length && ok; i++) ok = Controls.GetChildIndex(order[i], false) == i;
        if (ok) return;
        SuspendLayout();
        for (int i = 0; i < order.Length; i++) Controls.SetChildIndex(order[i], i);
        ResumeLayout(true);
    }

    /// <summary>
    /// Treemap pane (top of the right side): hosts the <see cref="TreemapControl"/>, which is wired to
    /// <see cref="Selection"/> (SelectFromTreemap / DrillFromTreemap, TreemapRootChanged, SelectionChanged,
    /// ExtensionHighlightChanged) and shows <see cref="Shell"/>.Menu as its context menu.
    /// </summary>
    public Panel TreemapHost { get; } = new() { Dock = DockStyle.Fill };

    internal TreemapControl Treemap => _treemap;
    internal InfoBar Notices => _infoBar;

    /// <summary>Selection / treemap-root state machine (events for the future TreemapControl).</summary>
    internal SelectionService Selection => _selection;

    /// <summary>Shared item actions (same ContextMenuStrip for tree and treemap).</summary>
    internal ShellActions Shell => _shell;

    internal ViewOptions View => _view;

    internal ScanController Scan => _scan;

    /// <summary>For integration tests.</summary>
    internal VirtualTreeGrid Tree => _tree;
    internal ExtensionStatsView FileTypes => _extView;
    internal TopFilesView LargestFiles => _topView;

    // ---- layout ------------------------------------------------------------------------------

    private void BuildNavigation()
    {
        _navPanel.Height = LogicalToDeviceUnits(34);
        _navPanel.Padding = new Padding(2, 1, 4, 1);
        // Dock=Left would switch the strip to vertical; keep it horizontal with a fixed width for 3 buttons.
        _navStrip.LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow;
        _navStrip.Width = LogicalToDeviceUnits(108);
        _navPanel.Controls.Add(_breadcrumb);
        _navPanel.Controls.Add(_navStrip);
        _navStrip.Items.AddRange([_navBack, _navForward, _navUp]);
        foreach (var b in new[] { _navBack, _navForward, _navUp }) b.DisplayStyle = ToolStripItemDisplayStyle.Image;
        _navBack.Click += (_, _) => _selection.Back();
        _navForward.Click += (_, _) => _selection.Forward();
        _navUp.Click += (_, _) => _selection.Up();
    }

    private void BuildWorkspace()
    {
        _mainSplit.Panel1.Controls.Add(_tree);
        _mainSplit.Panel2.Controls.Add(_rightSplit);
        TreemapHost.Controls.Add(_treemap);
        _rightSplit.Panel1.Controls.Add(TreemapHost);
        _tabContent.Controls.Add(_extView);
        _tabContent.Controls.Add(_topView);
        _rightSplit.Panel2.Controls.Add(_tabContent);
        _rightSplit.Panel2.Controls.Add(_tabs);
        _tabs.AddTab(() => Loc.T(S.TabFileTypes));
        _tabs.AddTab(() => Loc.T(S.TabTopFiles));
        _tabs.SelectedIndexChanged += OnTabChanged;
        _tabs.SelectedIndex = _settings.BottomTab;
        OnTabChanged(_tabs.SelectedIndex);
        ApplyTreemapPosition();
    }

    private void ApplyTreemapPosition()
    {
        _mainSplit.Orientation = _settings.TreemapPosition == TreemapPosition.Bottom ? Orientation.Horizontal : Orientation.Vertical;
        _splitsApplied = false;
        if (IsHandleCreated) ApplySplitRatios();
    }

    private void ApplySplitRatios()
    {
        int main = _mainSplit.Orientation == Orientation.Vertical ? _mainSplit.Width : _mainSplit.Height;
        int right = _rightSplit.Height;
        if (main <= 100 || right <= 100) return;
        try
        {
            _mainSplit.SplitterDistance = Math.Clamp((int)(main * _settings.TreeSplitRatio), 80, main - 80);
            _rightSplit.SplitterDistance = Math.Clamp((int)(right * _settings.TreemapSplitRatio), 60, right - 60);
            _splitsApplied = true;
        }
        catch (InvalidOperationException) { }
    }

    private void SaveSplitRatios()
    {
        if (!_splitsApplied) return;
        int main = _mainSplit.Orientation == Orientation.Vertical ? _mainSplit.Width : _mainSplit.Height;
        if (main > 100) _settings.TreeSplitRatio = _mainSplit.SplitterDistance / (double)main;
        if (_rightSplit.Height > 100) _settings.TreemapSplitRatio = _rightSplit.SplitterDistance / (double)_rightSplit.Height;
    }

    private void OnTabChanged(int index)
    {
        _extView.Visible = index == 0;
        _topView.Visible = index == 1;
        _extView.IsActive = index == 0 && _workspaceVisible && !IsMinimized;
        _topView.IsActive = index == 1 && _workspaceVisible && !IsMinimized;
        _settings.BottomTab = index;
    }

    private void ShowWorkspace(bool show)
    {
        _workspaceVisible = show;
        _mainSplit.Visible = show;
        _start.Visible = !show;
        _navPanel.Visible = show;
        OnTabChanged(_tabs.SelectedIndex);
        UpdateNavButtons(); // a workspace without a store has nothing to navigate
        if (show && !_splitsApplied && IsHandleCreated) ApplySplitRatios();
    }

    /// <summary>
    /// Why a scan could not start: a missing folder says just that (the exception's message is the path itself), any
    /// other failure (access denied, the volume query) names the path and the reason.
    /// </summary>
    internal static string StartFailedText(string path, Exception ex) =>
        ex is DirectoryNotFoundException ? Loc.F(S.ErrorPathNotFound, path) : Loc.F(S.ErrorScanStartFailed, path, ex.Message);

    // ---- wiring ------------------------------------------------------------------------------

    private void WireEvents()
    {
        _scan.StateChanged += OnScanStateChanged;
        _scan.StoreAttached += OnStoreAttached;
        _scan.ScanFinished += OnScanFinished;
        _scan.StartFailed += (path, ex) =>
        {
            _infoBar.ShowNotice("start", () => StartFailedText(path, ex), warning: true);
            UpdateNavButtons();
            UpdateStatus();
            if (TraceTiming.Enabled) WaitForIdleThenExit(scanned: false); // benchmark scripts must never hang
        };

        _tree.FocusedNodeChanged += (node, keyboard) => _selection.SelectFromTree(node, keyboard);
        _tree.DrillRequested += node => _selection.Drill(node);
        _tree.RefreshRequested += RefreshScan;
        _tree.ContextMenuRequested += (pt, nodes) => _shell.Show(_tree, pt, nodes);
        _tree.ShellKeyRequested += (key, nodes) => _shell.Invoke(_tree, nodes, key);
        _tree.SortChanged += SaveTreeSettings;
        _tree.ColumnsChanged += SaveTreeSettings;
        _tree.BusyChanged += busy => Cursor = busy ? Cursors.AppStarting : Cursors.Default;
        _tree.ConfirmLargeExpansion = rows =>
            MessageBox.Show(this, Loc.F(S.InfoRowsWarning, rows.ToString("N0", Loc.Culture)), Loc.T(S.AppName),
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        _selection.SelectionChanged += (node, source) =>
        {
            if (source is not (SelectionSource.Tree or SelectionSource.TreeKeyboard)) _tree.RevealNode(node);
        };
        _selection.TreemapRootChanged += (root, _) =>
        {
            UpdateBreadcrumb();
            UpdateNavButtons();
            _extView.SetContext(_scan.Current, root);
            _topView.SetContext(_scan.Current, root);
        };

        _breadcrumb.SegmentClicked += node => _selection.NavigateTo(node);
        _breadcrumbRetry.Tick += (_, _) => { _breadcrumbRetry.Stop(); UpdateBreadcrumb(); };
        _settleTimer.Tick += (_, _) => { _settleTimer.Stop(); Settle(); };

        _extView.ExtensionHighlightRequested += ext => _selection.HighlightExtension(ext);
        // Both ways: a highlight set or cleared in the treemap (legend, Esc) or by a new store moves the File Types focus.
        _selection.ExtensionHighlightChanged += _extView.SyncHighlight;
        _topView.RevealRequested += node => _selection.SelectFrom(node, SelectionSource.TopFiles);
        _topView.ContextMenuRequested += (pt, node) => _shell.Show(_topView, pt, [node]);
        _topView.ShellKeyRequested += (key, node) => _shell.Invoke(_topView, [node], key);

        _shell.ScanFolderRequested += StartScan;
        _shell.ZoomRequested += node => _selection.Drill(node);
        _shell.NodesRemoved += () =>
        {
            _tree.RefreshRows(resort: false);
            _selection.Repair();
            _extView.MarkDirty();
            _topView.MarkDirty();
            UpdateBreadcrumb();
            UpdateStatus();
            _scan.RefreshFreeSpace(); // the recycled items' space moved to the Recycle Bin (or was freed)
        };
        _shell.Notice += text => _infoBar.ShowNotice("shell", text, warning: true);

        _start.ScanRequested += StartScan;
        _start.FastScanRequested += root => RestartElevated(root);
        _drives.Updated += () =>
        {
            _start.SetDrives(_drives.Entries);
        };

        _view.Changed += formattingOnly =>
        {
            _tree.OnViewOptionsChanged(formattingOnly);
            _extView.Invalidate(true);
            _topView.Invalidate(true);
            if (!formattingOnly) _topView.MarkDirty();
            UpdateStatus();
            SyncToolbarChecks();
        };

        _progressTimer.Tick += (_, _) => OnProgressTick();
        WireIntegration();
        if (_single != null) _single.ArgumentsReceived += args => BeginInvokeSafe(() => OnForwardedArguments(args));
    }

    private void BeginInvokeSafe(Action a)
    {
        if (_closing || IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); }
        catch (InvalidOperationException) { }
    }

    // ---- lifecycle ---------------------------------------------------------------------------

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ThemeManager.ApplyTitleBar(Handle, ThemeManager.IsDark);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        TraceTiming.MarkFirstPaint();
        base.OnPaint(e);
    }

    protected override void OnShown(EventArgs e)
    {
        EnsureDockOrder();
        base.OnShown(e);
        TraceTiming.MarkShown();
        TreemapWarmup.RunInBackground(); // JIT + TPL init off the UI thread before the first frame
        ApplySplitRatios();
        _start.SetRecent(_settings.RecentPaths);
        _drives.Refresh();
        _single?.Start();
        if (TraceTiming.Enabled) _heartbeat.StartSilent(); // records the max UI stall for the trace file
        if (_cl.Errors.Count > 0 && _cl.RawPath != null && _cl.Path == null)
        {
            string raw = _cl.RawPath;
            _infoBar.ShowNotice("cl", () => Loc.F(S.ErrorPathNotFound, raw), warning: true);
        }
        if (_cl.Path != null)
        {
            // Start after the first frame: WM_TIMER is only retrieved after WM_PAINT, so the first paint is not
            // delayed by scan callbacks competing for the UI thread.
            string path = _cl.Path;
            var kick = new System.Windows.Forms.Timer { Interval = 1 };
            kick.Tick += (_, _) =>
            {
                kick.Dispose();
                StartScan(path);
            };
            kick.Start();
        }
        else
        {
            ScheduleSettle(); // the start screen: give back the startup garbage and pages once the drive cards are in
            if (TraceTiming.Enabled && _cl.ExitWhenDone) WaitForIdleThenExit(scanned: false);
        }
        BeginInvoke(_infoBar.Prewarm); // window and fonts exist before the first notice (no first-show stall)
        WarmTextInBackground();
        BeginInvoke(SyncShellIntegration);
        BeginInvoke(ThemeManager.SubscribeSystemEvents);
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        if (!_splitsApplied) ApplySplitRatios();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel) return;
        _closing = true;
        Application.RemoveMessageFilter(this);
        SaveWindowBounds();
        SaveSplitRatios();
        SaveTreeSettings();
        _view.SaveTo(_settings);
        _settingsService.Save(_settings);
        _progressTimer.Stop();
        _settleTimer.Stop();
        // Detach every view before the store reference is dropped, so no late paint can touch a disposed store.
        _tree.SetStore(null);
        _extView.SetContext(null, NodeStore.None);
        _topView.SetContext(null, NodeStore.None);
        _treemap.SetStore(null, null); // releases its store reference once no layout reads it any more
        _devices.Dispose();
        _scan.Dispose();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Loc.Changed -= OnLanguageChanged;
        ThemeManager.Changed -= ApplyTheme;
        _icons.Dispose();
        _shell.Dispose();
        base.OnFormClosed(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        _navPanel.Height = LogicalToDeviceUnits(34);
        _navStrip.Width = LogicalToDeviceUnits(108);
        RefreshGlyphs();
    }

    private void RestoreWindowBounds()
    {
        var w = _settings.Window;
        if (w == null || w.Width < 200 || w.Height < 150) return;
        var rect = new Rectangle(w.X, w.Y, w.Width, w.Height);
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(rect))) return;
        StartPosition = FormStartPosition.Manual;
        Bounds = rect;
        if (w.Maximized) WindowState = FormWindowState.Maximized;
    }

    private void SaveWindowBounds()
    {
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _settings.Window = new WindowBounds { X = b.X, Y = b.Y, Width = b.Width, Height = b.Height, Maximized = WindowState == FormWindowState.Maximized };
    }

    private void RestoreTreeSettings()
    {
        foreach (var c in _settings.Columns) _tree.SetColumnState(c.Id, c.Width, c.Visible, c.Order);
        _tree.ApplyColumnStates();
        if (Enum.TryParse(_settings.SortColumn, ignoreCase: false, out TreeColumn col)) _tree.SetSort(col, _settings.SortDescending);
    }

    private void SaveTreeSettings()
    {
        _settings.Columns = _tree.Columns.Select(c => new ColumnSetting { Id = c.Key, Width = c.Width, Visible = c.Visible, Order = c.Order }).ToList();
        _settings.SortColumn = _tree.Sort.Column.ToString();
        _settings.SortDescending = _tree.Sort.Descending;
    }

    // ---- strings & theme ---------------------------------------------------------------------

    private void OnLanguageChanged()
    {
        ApplyStrings();
        SyncShellIntegration();
    }

    private void ApplyStrings()
    {
        Text = _scan.CurrentPath != null ? _scan.CurrentPath + " — " + Loc.T(S.AppName) : Loc.T(S.AppName);
        ApplyToolbarStrings();
        _navBack.Text = _navBack.ToolTipText = Loc.T(S.NavBack) + " (Alt+←)";
        _navForward.Text = _navForward.ToolTipText = Loc.T(S.NavForward) + " (Alt+→)";
        _navUp.Text = _navUp.ToolTipText = Loc.T(S.NavUp);
        _treemap.RefreshTexts();
        _start.ApplyStrings();
        _shell.ApplyStrings();
        _extView.ApplyStrings();
        _topView.ApplyStrings();
        _errorForm?.ApplyStrings();
        _infoBar.RefreshTexts();
        _breadcrumb.ApplyStrings();
        _tree.AccessibleName = Loc.T(S.AccTree);
        RefreshSearchLabel();
        _tabs.Invalidate();
        _tree.Invalidate();
        UpdateStatus();
    }

    private void ApplyTheme()
    {
        var p = ThemeManager.Current;
        ThemeManager.ApplyToForm(this);
        _mainSplit.BackColor = p.Border;
        _rightSplit.BackColor = p.Border;
        _mainSplit.Panel1.BackColor = _mainSplit.Panel2.BackColor = p.Back;
        _rightSplit.Panel1.BackColor = _rightSplit.Panel2.BackColor = p.Back;
        TreemapHost.BackColor = p.Back;
        _tabContent.BackColor = p.Back;
        _navPanel.BackColor = p.Surface;
        RefreshGlyphs();
        Invalidate(true);
    }

    // ---- shell integration / elevation -------------------------------------------------------

    /// <summary>
    /// When false the Explorer verb under HKCU is never written or removed (in-process tests: the default settings
    /// have the option off, so a sync would delete a verb the user registered with the real app, or register the
    /// test host as the command).
    /// </summary>
    internal bool ShellIntegrationSyncEnabled { get; init; } = true;

    private void SyncShellIntegration()
    {
        string? exe = Environment.ProcessPath;
        if (!ShellIntegrationSyncEnabled || string.IsNullOrEmpty(exe) || TraceTiming.Enabled) return;
        try { ShellIntegration.ForCurrentUser().Sync(_settings.ExplorerContextMenu, exe, Loc.T(S.ShellMenuText)); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }

    private void RestartElevated(string? path)
    {
        SaveWindowBounds();
        SaveSplitRatios();
        SaveTreeSettings();
        _view.SaveTo(_settings);
        _settingsService.Save(_settings);
        var result = ElevationService.RestartElevated(_cl, path ?? _scan.CurrentPath, _single, out string? error);
        switch (result)
        {
            case ElevationService.RestartResult.Started:
                Close();
                break;
            case ElevationService.RestartResult.Failed:
                MessageBox.Show(this, Loc.F(S.ErrorElevationFailed, error ?? ""), Loc.T(S.AppName), MessageBoxButtons.OK, MessageBoxIcon.Error);
                break;
        }
    }

    // ---- forwarded command lines (single instance) -------------------------------------------

    private void OnForwardedArguments(string[] args)
    {
        var cl = CommandLine.Parse(args);
        if (User32.IsIconic(Handle) != 0) User32.ShowWindow(Handle, User32.SW_RESTORE);
        Activate();
        User32.SetForegroundWindow(Handle);
        if (cl.Path != null) OpenPath(cl.Path);
    }

    /// <summary>
    /// Opens a path: inside the shown tree of the current, complete store it navigates there (no rescan); a complete MFT
    /// store of the same volume re-roots (no rescan, see <see cref="StartScan"/>); otherwise it scans.
    /// </summary>
    private void OpenPath(string path)
    {
        var store = _scan.Store;
        if (store != null && !_scan.IsScanning && store.Phase is StorePhase.Complete or StorePhase.Stale)
        {
            using var scope = ReadScope.TryEnter(store);
            if (scope.Acquired)
            {
                uint node = new PathResolver(store).Resolve(path);
                if (node != NodeStore.None && node < store.ReadableNodeCount && store.IsDir(node) && PathBuilder.IsUnder(store, node, store.ScanRoot))
                {
                    _selection.SelectFrom(node, SelectionSource.Program);
                    _selection.NavigateTo(node);
                    return;
                }
            }
        }
        StartScan(path);
    }

    // ---- message filter (mouse back/forward buttons) -----------------------------------------

    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != User32.WM_XBUTTONUP || _closing) return false;
        var c = Control.FromHandle(m.HWnd);
        if (c == null || c.FindForm() != this || !_workspaceVisible) return false;
        int button = (int)((m.WParam >> 16) & 0xFFFF);
        if (button == 1) _selection.Back();
        else if (button == 2) _selection.Forward();
        return false;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.F:
                _tbSearch.Focus();
                _tbSearch.SelectAll();
                return true;
            case Keys.F3:
                RunSearch(forward: true);
                return true;
            case Keys.Shift | Keys.F3:
                RunSearch(forward: false);
                return true;
            case Keys.F5:
                RefreshScan();
                return true;
            case Keys.Control | Keys.Shift | Keys.D:
                _heartbeat.Toggle();
                PositionHeartbeat();
                return true;
            case Keys.Alt | Keys.Left:
                _selection.Back();
                return true;
            case Keys.Alt | Keys.Right:
                _selection.Forward();
                return true;
            case Keys.Alt | Keys.Up:
                _selection.Up();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void PositionHeartbeat()
    {
        _heartbeat.Location = new Point(ClientSize.Width - _heartbeat.Width - LogicalToDeviceUnits(24), _toolbar.Bottom + _navPanel.Height + LogicalToDeviceUnits(6));
        _heartbeat.BringToFront();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_heartbeat.Visible) PositionHeartbeat();
        if (_infoBar.Visible) PositionInfoBar();
        SetMinimized(WindowState == FormWindowState.Minimized);
    }

    /// <summary>True while the window is minimized (the views neither recompute nor render).</summary>
    internal bool IsMinimized { get; private set; }

    /// <summary>
    /// Minimized: the treemap stops rendering and gives back its frames, the File Types / Largest Files views stop their
    /// periodic recomputes and the tree its 1 Hz re-sort. Restored: everything catches up once.
    /// </summary>
    internal void SetMinimized(bool minimized)
    {
        if (minimized == IsMinimized) return;
        IsMinimized = minimized;
        if (minimized)
        {
            _treemap.Suspend();
            _extView.IsActive = false;
            _topView.IsActive = false;
            return;
        }
        OnTabChanged(_tabs.SelectedIndex); // re-activates the visible view (recomputes if it went stale)
        _treemap.Resume();
        if (_scan.Store != null) _tree.RefreshRows(resort: true);
    }

    /// <summary>The info bar overlays the bottom edge of the client area, right above the status bar.</summary>
    private void PositionInfoBar()
    {
        int h = _infoBar.BarHeight;
        int bottom = _status.Visible ? _status.Top : ClientSize.Height;
        // Z-order: EnsureDockOrder keeps it right below the heartbeat overlay, above the workspace.
        _infoBar.SetBounds(0, Math.Max(0, bottom - h), ClientSize.Width, h);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Interop.User32Ex.WM_DEVICECHANGE && _devices.HandleMessage(ref m)) return;
        base.WndProc(ref m);
    }

    // ---- breadcrumb / nav --------------------------------------------------------------------

    private void UpdateBreadcrumb()
    {
        var store = _scan.Store;
        uint root = _selection.TreemapRoot;
        if (store == null || root == NodeStore.None) { _breadcrumb.SetSegments([]); return; }
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired) { _breadcrumbRetry.Start(); return; }
        var segs = new List<(uint, string)>();
        uint top = store.ScanRoot;
        for (uint n = root; n != NodeStore.None; n = n == top || n == NodeStore.RootNode ? NodeStore.None : store.Parent[n])
        {
            segs.Add((n, n == top ? PathBuilder.GetFullPath(store, n) : store.GetNameString(n)));
            if (segs.Count > 4096) break;
        }
        segs.Reverse();
        _breadcrumb.SetSegments(segs);
    }

    private void UpdateNavButtons()
    {
        bool hasStore = _scan.Store != null;
        _navBack.Enabled = hasStore && _selection.CanGoBack;
        _navForward.Enabled = hasStore && _selection.CanGoForward;
        _navUp.Enabled = hasStore && _selection.CanGoUp;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _progressTimer.Dispose();
            _breadcrumbRetry.Dispose();
            _settleTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
