using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Startup;
using DiskLens.App.Theming;
using DiskLens.Core.Format;

namespace DiskLens.App.Controls;

/// <summary>
/// Shown when DiskLens starts without a path: drive cards (label, used/free bar, file system, a "Fast scan" shield
/// button on local NTFS drives when not elevated) and the 10 most recent paths. Drive data is read off the UI thread.
/// </summary>
internal sealed class StartScreen : Panel, IThemedControl
{
    private readonly Label _title = new() { AutoSize = true };
    private readonly Label _drivesHeader = new() { AutoSize = true };
    private readonly FlowLayoutPanel _cards = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true };
    private readonly Label _recentHeader = new() { AutoSize = true };
    private readonly FlowLayoutPanel _recent = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false };
    private readonly FlowLayoutPanel _stack = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false };
    private Palette _p = ThemeManager.Current;
    private IReadOnlyList<DriveEntry> _drives = [];
    private IReadOnlyList<string> _recentPaths = [];
    private bool _loading = true;

    public StartScreen()
    {
        AutoScroll = true;
        Dock = DockStyle.Fill;
        _stack.Controls.Add(_title);
        _stack.Controls.Add(_drivesHeader);
        _stack.Controls.Add(_cards);
        _stack.Controls.Add(_recentHeader);
        _stack.Controls.Add(_recent);
        Controls.Add(_stack);
        ApplyStrings();
        ApplyTheme(_p);
    }

    /// <summary>A drive card or a recent path was clicked.</summary>
    public event Action<string>? ScanRequested;

    /// <summary>The shield ("Fast scan") of a drive card was clicked.</summary>
    public event Action<string>? FastScanRequested;

    public void ApplyStrings()
    {
        _title.Text = Loc.T(S.StartTitle);
        _drivesHeader.Text = Loc.T(S.StartDrives);
        _recentHeader.Text = Loc.T(S.StartRecent);
        RebuildCards();
        RebuildRecent();
    }

    public void SetDrives(IReadOnlyList<DriveEntry> drives)
    {
        _drives = drives;
        _loading = false;
        RebuildCards();
    }

    public void SetRecent(IReadOnlyList<string> paths)
    {
        _recentPaths = paths;
        RebuildRecent();
    }

    /// <summary>
    /// Disposes every child. <c>foreach (Control c in p.Controls) c.Dispose()</c> skipped every other child (each
    /// Dispose removes it from the collection being enumerated) and the following Clear() only unparented the rest, so
    /// half the drive cards / recent links (and their window handles) leaked on every rebuild — one per scan start.
    /// </summary>
    internal static void DisposeChildren(Control parent)
    {
        for (int i = parent.Controls.Count - 1; i >= 0; i--) parent.Controls[i].Dispose();
        parent.Controls.Clear();
    }

    private void RebuildCards()
    {
        _cards.SuspendLayout();
        DisposeChildren(_cards);
        if (_loading && _drives.Count == 0)
        {
            _cards.Controls.Add(new Label { Text = Loc.T(S.DriveLoading), AutoSize = true, ForeColor = _p.TextDim, Margin = new Padding(4) });
        }
        foreach (var d in _drives)
        {
            var card = new DriveCard(d);
            card.ApplyTheme(_p);
            card.ScanClicked += root => ScanRequested?.Invoke(root);
            card.FastScanClicked += root => FastScanRequested?.Invoke(root);
            _cards.Controls.Add(card);
        }
        _cards.ResumeLayout();
    }

    private void RebuildRecent()
    {
        _recent.SuspendLayout();
        DisposeChildren(_recent);
        if (_recentPaths.Count == 0)
            _recent.Controls.Add(new Label { Text = Loc.T(S.StartNoRecent), AutoSize = true, ForeColor = _p.TextDim, Margin = new Padding(4) });
        foreach (string p in _recentPaths)
        {
            var link = new LinkLabel { Text = p, AutoSize = true, Margin = new Padding(4, 2, 4, 2), LinkBehavior = LinkBehavior.HoverUnderline };
            link.LinkColor = link.ActiveLinkColor = link.VisitedLinkColor = _p.Accent;
            string path = p;
            link.LinkClicked += (_, _) => ScanRequested?.Invoke(path);
            _recent.Controls.Add(link);
        }
        _recent.ResumeLayout();
    }

    public void ApplyTheme(Palette palette)
    {
        _p = palette;
        BackColor = palette.Back;
        foreach (var l in new[] { _title, _drivesHeader, _recentHeader }) l.ForeColor = palette.Text;
        foreach (Control c in _cards.Controls)
        {
            if (c is DriveCard dc) dc.ApplyTheme(palette);
            else c.ForeColor = palette.TextDim;
        }
        foreach (Control c in _recent.Controls)
        {
            if (c is LinkLabel l) l.LinkColor = l.ActiveLinkColor = l.VisitedLinkColor = palette.Accent;
            else c.ForeColor = palette.TextDim;
        }
        Invalidate(true);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        UpdateFonts();
    }

    protected override void OnCreateControl()
    {
        base.OnCreateControl();
        UpdateFonts();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateFonts();
    }

    private Font? _titleFont, _headerFont;

    private void UpdateFonts()
    {
        // The fonts created here are owned: the replaced ones are disposed (every DPI change creates new ones).
        var oldTitle = _titleFont;
        var oldHeader = _headerFont;
        _titleFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.6f, FontStyle.Regular);
        _headerFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.15f, FontStyle.Bold);
        _title.Font = _titleFont;
        _drivesHeader.Font = _headerFont;
        _recentHeader.Font = _headerFont;
        oldTitle?.Dispose();
        oldHeader?.Dispose();
        int m = LogicalToDeviceUnits(16);
        _stack.Padding = new Padding(m);
        _title.Margin = new Padding(4, 4, 4, LogicalToDeviceUnits(16));
        _drivesHeader.Margin = new Padding(4, 4, 4, 6);
        _recentHeader.Margin = new Padding(4, LogicalToDeviceUnits(20), 4, 6);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        TraceTiming.MarkFirstPaint();
        base.OnPaint(e);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _titleFont?.Dispose();
            _headerFont?.Dispose();
            _titleFont = _headerFont = null;
        }
    }
}

/// <summary>One drive on the start screen.</summary>
internal sealed class DriveCard : Control
{
    private readonly DriveEntry _drive;
    private Palette _p = ThemeManager.Current;
    private bool _hover, _hoverShield;
    private Rectangle _shield;
    private Bitmap? _shieldBmp;
    private readonly ToolTip _tip = new();

    public DriveCard(DriveEntry drive)
    {
        _drive = drive;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        Cursor = Cursors.Hand;
        Margin = new Padding(4);
        AccessibleRole = AccessibleRole.PushButton;
        AccessibleName = drive.Root + " " + drive.Label;
        Size = new Size(LogicalToDeviceUnits(260), LogicalToDeviceUnits(92));
        if (ShowsShield) _tip.SetToolTip(this, Loc.T(S.DriveFastScanTip));
    }

    public event Action<string>? ScanClicked;
    public event Action<string>? FastScanClicked;

    private bool ShowsShield => _drive.IsReady && _drive.IsLocalNtfs && !ElevationService.IsElevated;

    public void ApplyTheme(Palette p)
    {
        _p = p;
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Size = new Size(LogicalToDeviceUnits(260), LogicalToDeviceUnits(92));
        _shieldBmp?.Dispose();
        _shieldBmp = null;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(_p.Back);
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var b = new SolidBrush(_hover || Focused ? _p.Hover : _p.Surface)) g.FillRectangle(b, r);
        using (var pen = new Pen(Focused ? _p.Focus : _p.Border)) g.DrawRectangle(pen, r);
        int pad = LogicalToDeviceUnits(10);
        int icon = LogicalToDeviceUnits(32);
        using (var gf = new Font(Glyphs.FamilyName, icon * 0.6f, FontStyle.Regular, GraphicsUnit.Pixel))
            TextRenderer.DrawText(g, Glyphs.Drive.ToString(), gf, new Rectangle(pad, pad, icon, icon), _p.Accent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        int x = pad + icon + pad;
        int w = Width - x - pad;
        string label = string.IsNullOrEmpty(_drive.Label) ? Loc.T(S.DriveLocalDisk) : _drive.Label;
        string title = label + " (" + _drive.Root.TrimEnd('\\') + ")";
        using var bold = new Font(Font, FontStyle.Bold);
        int lineH = Font.Height;
        TextRenderer.DrawText(g, title, bold, new Rectangle(x, pad, w - (ShowsShield ? LogicalToDeviceUnits(24) : 0), lineH), _p.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        int barY = pad + lineH + LogicalToDeviceUnits(6);
        var bar = new Rectangle(x, barY, w, LogicalToDeviceUnits(10));
        using (var bb = new SolidBrush(_p.Grid)) g.FillRectangle(bb, bar);
        if (_drive.IsReady)
        {
            var used = bar with { Width = (int)(bar.Width * _drive.UsedFraction) };
            using var ub = new SolidBrush(_drive.UsedFraction > 0.9 ? _p.Error : _p.Accent);
            if (used.Width > 0) g.FillRectangle(ub, used);
        }
        string info = _drive.IsReady
            ? Loc.F(S.DriveFreeOf, SizeFormatter.Format(_drive.FreeBytes, SizeUnit.Auto, 1, Loc.Culture), SizeFormatter.Format(_drive.TotalBytes, SizeUnit.Auto, 1, Loc.Culture)) + "  ·  " + _drive.FileSystem
            : Loc.T(S.DriveNotReady);
        TextRenderer.DrawText(g, info, Font, new Rectangle(x, bar.Bottom + LogicalToDeviceUnits(6), w, lineH), _p.TextDim, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        _shield = Rectangle.Empty;
        if (ShowsShield)
        {
            string fast = Loc.T(S.DriveFastScan);
            int s = LogicalToDeviceUnits(16);
            int tw = TextRenderer.MeasureText(fast, Font).Width;
            _shield = new Rectangle(Width - pad - s - tw - LogicalToDeviceUnits(10), Height - pad - lineH - LogicalToDeviceUnits(2), s + tw + LogicalToDeviceUnits(10), lineH + LogicalToDeviceUnits(4));
            if (_hoverShield) using (var hb = new SolidBrush(_p.Sel)) g.FillRectangle(hb, _shield);
            _shieldBmp ??= Glyphs.Shield(s, _p.Accent);
            g.DrawImage(_shieldBmp, _shield.X + LogicalToDeviceUnits(3), _shield.Y + (_shield.Height - s) / 2, s, s);
            TextRenderer.DrawText(g, fast, Font, new Rectangle(_shield.X + s + LogicalToDeviceUnits(6), _shield.Y, tw + 4, _shield.Height), _p.Accent, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = _hoverShield = false; Invalidate(); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool hs = _shield.Contains(e.Location);
        if (hs != _hoverShield) { _hoverShield = hs; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        if (!_shield.IsEmpty && _shield.Contains(e.Location)) FastScanClicked?.Invoke(_drive.Root);
        else if (_drive.IsReady) ScanClicked?.Invoke(_drive.Root);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Enter or Keys.Space && _drive.IsReady) ScanClicked?.Invoke(_drive.Root);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _shieldBmp?.Dispose(); _tip.Dispose(); }
        base.Dispose(disposing);
    }
}
