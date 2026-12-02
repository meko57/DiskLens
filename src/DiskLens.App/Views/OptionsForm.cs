using DiskLens.App.Localization;
using DiskLens.App.Settings;
using DiskLens.App.Theming;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Views;

/// <summary>Options (Genel / Tarama / Görünüm / Ağaç harita). Edits a clone; <see cref="Result"/> holds it after OK.</summary>
internal sealed class OptionsForm : Form
{
    private readonly AppSettings _s;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };

    // general
    private readonly ComboBox _language = Combo();
    private readonly ComboBox _theme = Combo();
    private readonly CheckBox _explorer = Check(), _alwaysAdmin = Check(), _single = Check();
    // scan
    private readonly ComboBox _engine = Combo();
    private readonly NumericUpDown _threads = new() { Minimum = 0, Maximum = 64, Width = 80 };
    private readonly CheckBox _skipCloud = Check(), _hardLinks = Check(), _ntfsMeta = Check(), _dirIndex = Check(), _live = Check();
    // view
    private readonly CheckBox _filesInTree = Check(), _bars = Check(), _bold = Check(), _blue = Check();
    private readonly NumericUpDown _decimals = new() { Minimum = 0, Maximum = 3, Width = 80 };
    private readonly NumericUpDown _topN = new() { Minimum = 10, Maximum = 100_000, Increment = 100, Width = 100 };
    // treemap
    private readonly ComboBox _position = Combo(), _shading = Combo(), _layout = Combo();
    private readonly CheckBox _headers = Check(), _labels = Check(), _legend = Check(), _freeSpace = Check();
    private readonly NumericUpDown _minTile = new() { Minimum = 1, Maximum = 32, Width = 80 };

    public OptionsForm(AppSettings current)
    {
        _s = current.DeepCopy();
        Text = Loc.T(S.OptTitle);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        AppIcon.Apply(this);
        ClientSize = new Size(560, 470);

        _tabs.TabPages.Add(Page(S.OptTabGeneral,
            Row(S.OptLanguage, _language), Row(S.OptTheme, _theme), Labeled(_explorer, S.OptExplorerMenu), Labeled(_alwaysAdmin, S.OptAlwaysAdmin), Labeled(_single, S.OptSingleInstance)));
        _tabs.TabPages.Add(Page(S.OptTabScan,
            Row(S.OptEngine, _engine), Row(S.OptThreads, _threads), Labeled(_skipCloud, S.OptSkipCloud), Labeled(_hardLinks, S.OptHardLinksOnce),
            Labeled(_ntfsMeta, S.OptNtfsMetadata), Labeled(_dirIndex, S.OptDirIndex), Labeled(_live, S.OptLiveUpdates), Note(S.OptRestartNote)));
        _tabs.TabPages.Add(Page(S.OptTabView,
            Labeled(_filesInTree, S.OptFilesInTree), Labeled(_bars, S.OptSizeBars), Labeled(_bold, S.OptBoldLarge), Labeled(_blue, S.OptCompressedBlue),
            Row(S.OptDecimals, _decimals), Row(S.OptTopN, _topN)));
        _tabs.TabPages.Add(Page(S.OptTabTreemap,
            Row(S.OptTreemapPosition, _position), Row(S.OptShading, _shading), Row(S.OptLayout, _layout), Labeled(_headers, S.OptHeaders),
            Labeled(_labels, S.OptLabels), Labeled(_legend, S.OptLegend), Labeled(_freeSpace, S.OptFreeSpace), Row(S.OptMinTile, _minTile)));

        var ok = new Button { Text = Loc.T(S.Ok), DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = Loc.T(S.Cancel), DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange([cancel, ok]);
        Controls.Add(_tabs);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;
        ok.Click += (_, _) => Collect();

        Fill();
        ThemeManager.ApplyToForm(this);
    }

    /// <summary>The edited settings (valid after DialogResult.OK).</summary>
    public AppSettings Result => _s;

    private void Fill()
    {
        _language.Items.AddRange(Loc.Languages.Select(l => (object)l.NativeName).ToArray());
        _language.SelectedIndex = Math.Max(0, Loc.Languages.ToList().FindIndex(l => l.Code == Loc.Language));
        _theme.Items.AddRange([Loc.T(S.ThemeSystem), Loc.T(S.ThemeLight), Loc.T(S.ThemeDark)]);
        _theme.SelectedIndex = (int)_s.Theme;
        _explorer.Checked = _s.ExplorerContextMenu;
        _alwaysAdmin.Checked = _s.AlwaysElevated;
        _single.Checked = _s.SingleInstance;

        _engine.Items.AddRange([Loc.T(S.EngineAuto), Loc.T(S.EngineMft), Loc.T(S.EngineDir)]);
        _engine.SelectedIndex = _s.Engine switch { ScanEngineKind.Mft => 1, ScanEngineKind.Dir => 2, _ => 0 };
        _threads.Value = Math.Clamp(_s.Threads, 0, 64);
        _skipCloud.Checked = _s.SkipUnpopulatedCloudDirs;
        _hardLinks.Checked = _s.CountHardLinksOnce;
        _ntfsMeta.Checked = _s.ShowNtfsMetadata;
        _dirIndex.Checked = _s.IncludeDirIndexAllocation;
        _live.Checked = _s.LiveUpdates;

        _filesInTree.Checked = _s.FilesInTree;
        _bars.Checked = _s.ShowSizeBars;
        _bold.Checked = _s.BoldLargeItems;
        _blue.Checked = _s.CompressedInBlue;
        _decimals.Value = Math.Clamp(_s.Decimals, 0, 3);
        _topN.Value = Math.Clamp(_s.TopN, 10, 100_000);

        _position.Items.AddRange([Loc.T(S.PosRight), Loc.T(S.PosBottom)]);
        _position.SelectedIndex = (int)_s.TreemapPosition;
        _shading.Items.AddRange([Loc.T(S.ShadingCushion), Loc.T(S.ShadingFlat)]);
        _shading.SelectedIndex = (int)_s.TreemapShading;
        _layout.Items.AddRange([Loc.T(S.LayoutNested), Loc.T(S.LayoutLeaves)]);
        _layout.SelectedIndex = (int)_s.TreemapLayout;
        _headers.Checked = _s.TreemapHeaders;
        _labels.Checked = _s.TreemapLabels;
        _legend.Checked = _s.TreemapLegend;
        _freeSpace.Checked = _s.TreemapFreeSpace;
        _minTile.Value = Math.Clamp(_s.TreemapMinTilePx, 1, 32);
    }

    private void Collect()
    {
        _s.Language = Loc.Languages[Math.Clamp(_language.SelectedIndex, 0, Loc.Languages.Count - 1)].Code;
        _s.Theme = (ThemeMode)Math.Max(0, _theme.SelectedIndex);
        _s.ExplorerContextMenu = _explorer.Checked;
        _s.AlwaysElevated = _alwaysAdmin.Checked;
        _s.SingleInstance = _single.Checked;
        _s.Engine = _engine.SelectedIndex switch { 1 => ScanEngineKind.Mft, 2 => ScanEngineKind.Dir, _ => ScanEngineKind.Auto };
        _s.Threads = (int)_threads.Value;
        _s.SkipUnpopulatedCloudDirs = _skipCloud.Checked;
        _s.CountHardLinksOnce = _hardLinks.Checked;
        _s.ShowNtfsMetadata = _ntfsMeta.Checked;
        _s.IncludeDirIndexAllocation = _dirIndex.Checked;
        _s.LiveUpdates = _live.Checked;
        _s.FilesInTree = _filesInTree.Checked;
        _s.ShowSizeBars = _bars.Checked;
        _s.BoldLargeItems = _bold.Checked;
        _s.CompressedInBlue = _blue.Checked;
        _s.Decimals = (int)_decimals.Value;
        _s.TopN = (int)_topN.Value;
        _s.TreemapPosition = (TreemapPosition)Math.Max(0, _position.SelectedIndex);
        _s.TreemapShading = (TreemapShading)Math.Max(0, _shading.SelectedIndex);
        _s.TreemapLayout = (TreemapLayoutKind)Math.Max(0, _layout.SelectedIndex);
        _s.TreemapHeaders = _headers.Checked;
        _s.TreemapLabels = _labels.Checked;
        _s.TreemapLegend = _legend.Checked;
        _s.TreemapFreeSpace = _freeSpace.Checked;
        _s.TreemapMinTilePx = (int)_minTile.Value;
        _s.Sanitize();
    }

    private static ComboBox Combo() => new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
    private static CheckBox Check() => new() { AutoSize = true };

    private static TabPage Page(S title, params Control[] rows)
    {
        var page = new TabPage(Loc.T(title)) { Padding = new Padding(10), UseVisualStyleBackColor = false };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        foreach (var r in rows) flow.Controls.Add(r);
        page.Controls.Add(flow);
        return page;
    }

    private static Control Row(S label, Control editor)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        panel.Controls.Add(new Label { Text = Loc.T(label), AutoSize = true, Width = 240, Padding = new Padding(0, 6, 8, 0), MinimumSize = new Size(240, 0) });
        panel.Controls.Add(editor);
        return panel;
    }

    private static Control Labeled(CheckBox box, S text)
    {
        box.Text = Loc.T(text);
        box.Margin = new Padding(0, 4, 0, 4);
        return box;
    }

    private static Control Note(S text) =>
        new Label { Text = Loc.T(text), AutoSize = true, Margin = new Padding(0, 12, 0, 0), ForeColor = ThemeManager.Current.TextDim };
}
