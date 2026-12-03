using DiskLens.App.Controls;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Theming;
using DiskLens.App.Views;
using DiskLens.Core.Format;
using DiskLens.Core.Model;
using DiskLens.Core.Stats;

namespace DiskLens.App;

internal sealed partial class MainForm
{
    private readonly ToolStripDropDownButton _tbDrives = new();
    private readonly ToolStripButton _tbFolder = new();
    private readonly ToolStripButton _tbScan = new();
    private readonly ToolStripButton _tbStop = new();
    private readonly ToolStripButton _tbRefresh = new();
    private readonly ToolStripDropDownButton _tbMode = new();
    private readonly ToolStripDropDownButton _tbUnit = new();
    private readonly ToolStripMenuItem _tbDecimals = new();
    private readonly ToolStripDropDownButton _tbExpand = new();
    private readonly ToolStripTextBox _tbSearch = new();
    private readonly ToolStripButton _tbSearchGo = new();
    private readonly ToolStripButton _tbAdmin = new();
    private readonly ToolStripDropDownButton _tbLang = new();
    private readonly ToolStripDropDownButton _tbTheme = new();
    private readonly ToolStripButton _tbOptions = new();
    private readonly ToolStripButton _tbAbout = new();
    private readonly ToolStripButton _navBack = new();
    private readonly ToolStripButton _navForward = new();
    private readonly ToolStripButton _navUp = new();

    private readonly ToolStripMenuItem[] _modeItems = [new(), new(), new(), new()];
    private readonly ToolStripMenuItem[] _unitItems = [new(), new(), new(), new(), new(), new()];
    private readonly ToolStripMenuItem[] _decimalItems = [new(), new(), new(), new()];
    private readonly ToolStripMenuItem[] _expandItems = [new(), new(), new(), new(), new(), new(), new()];
    private readonly ToolStripMenuItem[] _langItems = Loc.Languages.Select(_ => new ToolStripMenuItem()).ToArray();
    private readonly ToolStripMenuItem[] _themeItems = [new(), new(), new()];

    private uint[] _searchResults = [];
    private int _searchIndex = -1;
    private string _searchQuery = "";
    private long _searchVersion = -1;
    private NodeStore? _searchStore;
    private bool _searchRunning;

    /// <summary>Toolbar and navigation glyph size in device-independent pixels.</summary>
    private const int ToolbarIconDip = 22;

    private void BuildToolbar()
    {
        _toolbar.ImageScalingSize = new Size(LogicalToDeviceUnits(ToolbarIconDip), LogicalToDeviceUnits(ToolbarIconDip));
        _navStrip.ImageScalingSize = _toolbar.ImageScalingSize;

        _tbDrives.DropDownOpening += (_, _) => { _drives.Refresh(); FillDriveMenu(); };
        FillDriveMenu();
        _drives.Updated += () => { if (_tbDrives.DropDown.Visible) FillDriveMenu(); };
        _tbFolder.Click += (_, _) => ChooseFolder();
        _tbScan.Click += (_, _) => { if (_scan.CurrentPath != null) Rescan(_scan.CurrentPath); else ChooseFolder(); };
        _tbStop.Click += (_, _) => _scan.Stop();
        _tbRefresh.Click += (_, _) => RefreshScan();

        var modes = new[] { ViewMode.Size, ViewMode.Allocated, ViewMode.FileCount, ViewMode.Percent };
        for (int i = 0; i < modes.Length; i++)
        {
            var m = modes[i];
            _modeItems[i].Click += (_, _) => SetMode(m);
            _tbMode.DropDownItems.Add(_modeItems[i]);
        }
        var units = new[] { SizeUnit.Auto, SizeUnit.B, SizeUnit.KB, SizeUnit.MB, SizeUnit.GB, SizeUnit.TB };
        for (int i = 0; i < units.Length; i++)
        {
            var u = units[i];
            _unitItems[i].Click += (_, _) => _view.SetUnit(u);
            _tbUnit.DropDownItems.Add(_unitItems[i]);
        }
        _tbUnit.DropDownItems.Add(new ToolStripSeparator());
        for (int d = 0; d < _decimalItems.Length; d++)
        {
            int dec = d;
            _decimalItems[d].Text = d.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _decimalItems[d].Click += (_, _) => _view.SetDecimals(dec);
            _tbDecimals.DropDownItems.Add(_decimalItems[d]);
        }
        _tbUnit.DropDownItems.Add(_tbDecimals);
        for (int i = 0; i < _expandItems.Length; i++)
        {
            int level = i < 6 ? i + 1 : int.MaxValue;
            _expandItems[i].Click += (_, _) => _tree.ExpandToLevel(level);
            _tbExpand.DropDownItems.Add(_expandItems[i]);
        }

        _tbSearch.AutoSize = false;
        _tbSearch.Width = LogicalToDeviceUnits(200);
        _tbSearch.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; RunSearch(forward: !e.Shift); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; _tbSearch.Text = ""; _tree.Focus(); }
        };
        _tbSearchGo.DisplayStyle = ToolStripItemDisplayStyle.Image;
        _tbSearchGo.Click += (_, _) => RunSearch(forward: true);

        _tbAdmin.Visible = !ElevationService.IsElevated;
        _tbAdmin.Click += (_, _) => RestartElevated(null);

        for (int i = 0; i < _langItems.Length; i++)
        {
            string code = Loc.Languages[i].Code;
            _langItems[i].Text = Loc.Languages[i].NativeName; // each language is named in its own script, whatever the UI language
            _langItems[i].Click += (_, _) => SetLanguage(code);
            _tbLang.DropDownItems.Add(_langItems[i]);
        }
        var themes = new[] { ThemeMode.System, ThemeMode.Light, ThemeMode.Dark };
        for (int i = 0; i < themes.Length; i++)
        {
            var t = themes[i];
            _themeItems[i].Click += (_, _) => { _settings.Theme = t; ThemeManager.SetMode(t); SyncToolbarChecks(); };
            _tbTheme.DropDownItems.Add(_themeItems[i]);
        }
        _tbOptions.Click += (_, _) => ShowOptions();
        _tbAbout.Click += (_, _) => { using var f = new AboutForm(); f.ShowDialog(this); };

        foreach (var b in new ToolStripItem[] { _tbDrives, _tbFolder, _tbScan, _tbStop, _tbRefresh })
            b.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
        foreach (var b in new ToolStripItem[] { _tbMode, _tbUnit, _tbExpand, _tbLang, _tbTheme })
            b.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
        foreach (var b in new ToolStripItem[] { _tbOptions, _tbAbout, _tbAdmin })
            b.DisplayStyle = ToolStripItemDisplayStyle.Image;

        foreach (var b in new ToolStripItem[] { _tbAbout, _tbOptions, _tbTheme, _tbLang }) b.Alignment = ToolStripItemAlignment.Right;

        _toolbar.Items.AddRange(
        [
            _tbDrives, _tbFolder, new ToolStripSeparator(), _tbScan, _tbStop, _tbRefresh, new ToolStripSeparator(),
            _tbMode, _tbUnit, _tbExpand, new ToolStripSeparator(), _tbSearch, _tbSearchGo, new ToolStripSeparator(), _tbAdmin,
            _tbAbout, _tbOptions, _tbTheme, _tbLang,
        ]);
        SyncToolbarChecks();
        UpdateToolbarState();
    }

    private void ApplyToolbarStrings()
    {
        _tbDrives.Text = Loc.T(S.TbDrives);
        _tbFolder.Text = Loc.T(S.TbChooseFolder);
        _tbScan.Text = Loc.T(S.TbScan);
        _tbStop.Text = Loc.T(S.TbStop);
        _tbRefresh.Text = Loc.T(S.TbRefresh);
        _tbRefresh.ToolTipText = Loc.T(S.TbRefresh) + " (F5)";
        _tbMode.Text = Loc.T(S.TbMode);
        _modeItems[0].Text = Loc.T(S.ModeSize);
        _modeItems[1].Text = Loc.T(S.ModeAllocated);
        _modeItems[2].Text = Loc.T(S.ModeFileCount);
        _modeItems[3].Text = Loc.T(S.ModePercent);
        _tbUnit.Text = Loc.T(S.TbUnit);
        _unitItems[0].Text = Loc.T(S.UnitAuto);
        string[] names = ["B", "KB", "MB", "GB", "TB"];
        for (int i = 0; i < names.Length; i++) _unitItems[i + 1].Text = names[i];
        _tbDecimals.Text = Loc.T(S.TbDecimals);
        _tbExpand.Text = Loc.T(S.TbExpand);
        for (int i = 0; i < 6; i++) _expandItems[i].Text = Loc.F(S.ExpandLevel, i + 1);
        _expandItems[6].Text = Loc.T(S.ExpandAll);
        _tbSearch.ToolTipText = Loc.T(S.TbSearchCue);
        if (_tbSearch.TextBox != null) _tbSearch.TextBox.PlaceholderText = Loc.T(S.TbSearchCue);
        _tbSearchGo.Text = _tbSearchGo.ToolTipText = Loc.T(S.TbSearchCue);
        _tbAdmin.Text = _tbAdmin.ToolTipText = Loc.T(S.TbRestartAdmin);
        _tbLang.Text = Loc.T(S.TbLanguage);
        _tbTheme.Text = Loc.T(S.TbTheme);
        _themeItems[0].Text = Loc.T(S.ThemeSystem);
        _themeItems[1].Text = Loc.T(S.ThemeLight);
        _themeItems[2].Text = Loc.T(S.ThemeDark);
        _tbOptions.Text = _tbOptions.ToolTipText = Loc.T(S.TbOptions);
        _tbAbout.Text = _tbAbout.ToolTipText = Loc.T(S.TbAbout);
        FillDriveMenu();
    }

    /// <summary>Re-renders every toolbar glyph for the current DPI and theme.</summary>
    private void RefreshGlyphs()
    {
        int px = LogicalToDeviceUnits(ToolbarIconDip);
        _toolbar.ImageScalingSize = new Size(px, px);
        _navStrip.ImageScalingSize = new Size(px, px);
        var color = ThemeManager.Current.Text;
        using var font = Glyphs.CreateFont(px);
        void Set(ToolStripItem item, char glyph)
        {
            var old = item.Image;
            item.Image = Glyphs.Render(glyph, px, color, font);
            old?.Dispose();
        }
        Set(_tbDrives, Glyphs.Drive);
        Set(_tbFolder, Glyphs.Folder);
        Set(_tbScan, Glyphs.Play);
        Set(_tbStop, Glyphs.Stop);
        Set(_tbRefresh, Glyphs.Refresh);
        Set(_tbMode, Glyphs.Mode);
        Set(_tbUnit, Glyphs.Unit);
        Set(_tbExpand, Glyphs.Expand);
        Set(_tbSearchGo, Glyphs.Search);
        Set(_tbLang, Glyphs.Globe);
        Set(_tbTheme, Glyphs.Theme);
        Set(_tbOptions, Glyphs.Settings);
        Set(_tbAbout, Glyphs.Info);
        Set(_navBack, Glyphs.Back);
        Set(_navForward, Glyphs.Forward);
        Set(_navUp, Glyphs.Up);
        var oldShield = _tbAdmin.Image;
        _tbAdmin.Image = Glyphs.Shield(px, ThemeManager.Current.Accent);
        oldShield?.Dispose();
        _tbSearch.Width = LogicalToDeviceUnits(200);
    }

    private void SyncToolbarChecks()
    {
        for (int i = 0; i < _modeItems.Length; i++) _modeItems[i].Checked = (int)_view.Mode == i;
        for (int i = 0; i < _unitItems.Length; i++) _unitItems[i].Checked = (int)_view.Unit == i;
        for (int i = 0; i < _decimalItems.Length; i++) _decimalItems[i].Checked = _view.Decimals == i;
        for (int i = 0; i < _langItems.Length; i++)
            _langItems[i].Checked = string.Equals(Loc.Language, Loc.Languages[i].Code, StringComparison.Ordinal);
        for (int i = 0; i < _themeItems.Length; i++) _themeItems[i].Checked = (int)ThemeManager.Mode == i;
    }

    private void UpdateToolbarState()
    {
        bool scanning = _scan.IsScanning;
        bool hasStore = _scan.Store != null;
        _tbStop.Enabled = scanning;
        _tbScan.Enabled = !scanning;
        _tbRefresh.Enabled = !scanning && _scan.CurrentPath != null;
        _tbExpand.Enabled = hasStore;
        _tbSearch.Enabled = hasStore;
        _tbSearchGo.Enabled = hasStore;
    }

    private void FillDriveMenu()
    {
        var items = _tbDrives.DropDownItems;
        items.Clear();
        var entries = _drives.Entries;
        if (entries.Count == 0)
        {
            items.Add(new ToolStripMenuItem(Loc.T(S.DriveLoading)) { Enabled = false });
            return;
        }
        foreach (var d in entries)
        {
            string label = string.IsNullOrEmpty(d.Label) ? Loc.T(S.DriveLocalDisk) : d.Label;
            string text = d.IsReady
                ? d.Root + "  " + label + " — " + Loc.F(S.DriveFreeOf, SizeFormatter.Format(d.FreeBytes, SizeUnit.Auto, 1, Loc.Culture),
                    SizeFormatter.Format(d.TotalBytes, SizeUnit.Auto, 1, Loc.Culture)) + " · " + d.FileSystem
                : d.Root + "  " + Loc.T(S.DriveNotReady);
            string root = d.Root;
            var item = new ToolStripMenuItem(text) { Enabled = d.IsReady };
            item.Click += (_, _) => StartScan(root);
            items.Add(item);
        }
    }

    private void ChooseFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = Loc.T(S.ChooseFolderDescription),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            InitialDirectory = _scan.CurrentPath ?? "",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath)) StartScan(dlg.SelectedPath);
    }

    private void SetMode(ViewMode mode)
    {
        _view.SetMode(mode);
        // Mode also chooses the default sort (bars, % column, treemap weight follow the mode).
        var col = mode switch
        {
            ViewMode.Allocated => TreeColumn.Allocated,
            ViewMode.FileCount => TreeColumn.Files,
            _ => TreeColumn.Size,
        };
        _tree.SetSort(col, descending: true);
    }

    private void SetLanguage(string lang)
    {
        _settings.Language = lang;
        Loc.SetLanguage(lang);
        SyncToolbarChecks();
    }

    private void ShowOptions()
    {
        _view.SaveTo(_settings);
        using var dlg = new OptionsForm(_settings);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var n = dlg.Result;
        bool positionChanged = n.TreemapPosition != _settings.TreemapPosition;
        bool liveWas = _settings.LiveUpdates;
        string? oldLang = _settings.Language;
        CopySettings(n, _settings);
        _view.LoadFrom(_settings);
        _topView.TopN = _settings.TopN;
        _topView.MarkDirty();
        if (positionChanged) ApplyTreemapPosition();
        if (ThemeManager.Mode != _settings.Theme) ThemeManager.SetMode(_settings.Theme);
        if (!string.Equals(oldLang, _settings.Language, StringComparison.Ordinal) && _settings.Language != null) Loc.SetLanguage(_settings.Language);
        ApplyIntegrationSettings(liveWas);
        SyncShellIntegration();
        SyncToolbarChecks();
        _settingsService.Save(_settings);
    }

    /// <summary>Copies option values (not window/tree layout state) from the dialog result.</summary>
    private static void CopySettings(AppSettings from, AppSettings to)
    {
        to.Language = from.Language;
        to.Theme = from.Theme;
        to.ExplorerContextMenu = from.ExplorerContextMenu;
        to.AlwaysElevated = from.AlwaysElevated;
        to.SingleInstance = from.SingleInstance;
        to.Engine = from.Engine;
        to.Threads = from.Threads;
        to.SkipUnpopulatedCloudDirs = from.SkipUnpopulatedCloudDirs;
        to.CountHardLinksOnce = from.CountHardLinksOnce;
        to.ShowNtfsMetadata = from.ShowNtfsMetadata;
        to.IncludeDirIndexAllocation = from.IncludeDirIndexAllocation;
        to.LiveUpdates = from.LiveUpdates;
        to.FilesInTree = from.FilesInTree;
        to.ShowSizeBars = from.ShowSizeBars;
        to.BoldLargeItems = from.BoldLargeItems;
        to.CompressedInBlue = from.CompressedInBlue;
        to.Decimals = from.Decimals;
        to.TopN = from.TopN;
        to.TreemapPosition = from.TreemapPosition;
        to.TreemapShading = from.TreemapShading;
        to.TreemapLayout = from.TreemapLayout;
        to.TreemapHeaders = from.TreemapHeaders;
        to.TreemapLabels = from.TreemapLabels;
        to.TreemapLegend = from.TreemapLegend;
        to.TreemapFreeSpace = from.TreemapFreeSpace;
        to.TreemapMinTilePx = from.TreemapMinTilePx;
        to.Mode = from.Mode;
        to.Unit = from.Unit;
    }

    // ---- search ------------------------------------------------------------------------------

    /// <summary>Enter/F3: next match (Shift: previous). A new query runs Core NameSearch off the UI thread.</summary>
    private void RunSearch(bool forward)
    {
        string q = _tbSearch.Text.Trim();
        var lease = _scan.Current;
        if (q.Length == 0 || lease == null || _searchRunning) return;
        long version = lease.Store.Version;
        bool fresh = !string.Equals(q, _searchQuery, StringComparison.Ordinal) || version != _searchVersion ||
                     !ReferenceEquals(lease.Store, _searchStore) || _scan.IsScanning;
        if (!fresh)
        {
            ShowSearchResult(forward);
            return;
        }
        if (!lease.TryAddRef()) return;
        _searchRunning = true;
        _stSearch.Text = Loc.T(S.SearchRunning);
        _stSearch.Visible = true;
        var store = lease.Store;
        Task.Run(() =>
        {
            uint[] result = [];
            try
            {
                if (store.Lock.TryEnterReadLock(TimeSpan.FromSeconds(10)))
                {
                    try { result = NameSearch.Find(store, store.ScanRoot, q); }
                    finally { store.Lock.ExitReadLock(); }
                }
            }
            catch (ObjectDisposedException) { }
            finally { lease.Release(); }
            BeginInvokeSafe(() =>
            {
                _searchRunning = false;
                if (!ReferenceEquals(lease, _scan.Current)) return;
                // The same query re-runs on every F3 while scanning (and after live updates): continue from the match
                // shown last instead of jumping back to the first one.
                bool sameQuery = string.Equals(q, _searchQuery, StringComparison.Ordinal) && ReferenceEquals(store, _searchStore);
                uint last = sameQuery && _searchIndex >= 0 && _searchIndex < _searchResults.Length ? _searchResults[_searchIndex] : NodeStore.None;
                _searchQuery = q;
                _searchVersion = version;
                _searchStore = store;
                _searchResults = result;
                _searchIndex = SearchResumeIndex(result, last, forward);
                ShowSearchResult(forward);
            });
        });
    }

    /// <summary>
    /// The index <see cref="ShowSearchResult"/> steps from, for a fresh result list (ascending node ids):
    /// the first step shows the first match (backwards: the last one), or continues from <paramref name="last"/>
    /// (or from where it was, if it no longer matches).
    /// </summary>
    internal static int SearchResumeIndex(uint[] results, uint last, bool forward)
    {
        int n = results.Length;
        if (n == 0) return -1;
        if (last == NodeStore.None) return forward ? -1 : 0;
        int i = Array.BinarySearch(results, last);
        if (i >= 0) return i;
        int insert = ~i;
        return forward ? insert - 1 : insert;
    }

    /// <summary>The search status text for the current state (running, no match, "match i / n"), or null when none is shown.</summary>
    private string? SearchLabelText()
    {
        if (_searchRunning) return Loc.T(S.SearchRunning);
        if (_searchQuery.Length == 0) return null;
        int n = _searchResults.Length;
        if (n == 0) return Loc.F(S.SearchNoMatch, _searchQuery);
        if (_searchIndex < 0 || _searchIndex >= n) return null;
        return Loc.F(S.StatusSearch, (_searchIndex + 1).ToString("N0", Loc.Culture), n.ToString("N0", Loc.Culture));
    }

    /// <summary>The UI language changed: the shown search status is formatted again.</summary>
    private void RefreshSearchLabel()
    {
        if (SearchLabelText() is string text) _stSearch.Text = text;
    }

    private void ShowSearchResult(bool forward)
    {
        int n = _searchResults.Length;
        if (n == 0)
        {
            _stSearch.Text = SearchLabelText();
            _stSearch.Visible = true;
            return;
        }
        _searchIndex = forward ? (_searchIndex + 1) % n : (_searchIndex - 1 + n) % n;
        uint node = _searchResults[_searchIndex];
        _stSearch.Text = SearchLabelText();
        _stSearch.Visible = true;
        var store = _scan.Store;
        if (store != null && node < store.ReadableNodeCount && store.IsLive(node))
        {
            _selection.SelectFrom(node, SelectionSource.Search);
            _tree.RevealNode(node);
        }
    }
}
