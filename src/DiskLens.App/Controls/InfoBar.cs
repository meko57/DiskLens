using DiskLens.App.Localization;
using DiskLens.App.Theming;

namespace DiskLens.App.Controls;

/// <summary>
/// Non-modal notice (MFT unavailable, scan notes, stale store, device removal…) with action links and a close glyph.
/// <para>It is an <b>overlay</b>: the owner positions it over the bottom edge of the client area (above the status
/// bar), so showing or hiding it never moves the workspace. One owner-drawn window (no child label/link/button
/// windows), so the first show costs one small paint instead of a relayout and repaint of the whole workspace
/// (app review: 48–90 ms stall on the first show of the docked version).</para>
/// </summary>
internal sealed class InfoBar : Control, IThemedControl
{
    private readonly List<(string Text, Action OnClick)> _actions = [];
    private readonly List<Func<string>> _actionSources = [];
    private Func<string>? _textSource;
    private readonly List<Rectangle> _actionBounds = [];
    private Rectangle _iconBounds, _textBounds, _closeBounds;
    private string _message = "";
    private bool _warning;
    private int _hover = -1; // action index, -2 = close
    private int _pressed = -1;
    private Font? _glyphFont;
    private Font? _linkFont;
    private Palette _p = ThemeManager.Current;

    public InfoBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
        SetStyle(ControlStyles.Selectable, false);
        Visible = false;
        TabStop = false;
        AccessibleRole = AccessibleRole.Alert;
        Height = LogicalToDeviceUnits(32);
    }

    /// <summary>Key of the notice currently shown (lets callers avoid re-showing or replace by kind).</summary>
    public string? CurrentKey { get; private set; }

    /// <summary>Text of the notice currently shown (tests, accessibility).</summary>
    public string Message => _message;

    public IReadOnlyList<string> ActionTexts => _actions.Select(a => a.Text).ToList();

    /// <summary>Height the owner should give the bar at the current DPI.</summary>
    public int BarHeight => LogicalToDeviceUnits(32);

    /// <summary>The bar became visible or its content changed: the owner (re)positions it.</summary>
    public event Action? LayoutRequested;

    /// <summary>Shows a notice with fixed texts (they stay as given when the UI language changes).</summary>
    public void ShowNotice(string key, string text, bool warning, params (string Text, Action OnClick)[] actions)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(actions);
        _textSource = null;
        _actionSources.Clear();
        Show(key, text, warning, actions);
    }

    /// <summary>
    /// Shows a notice whose texts are built by the given functions: <see cref="RefreshTexts"/> (a UI language switch)
    /// builds them again, so the bar follows the new language.
    /// </summary>
    public void ShowNotice(string key, Func<string> text, bool warning, params (Func<string> Text, Action OnClick)[] actions)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(actions);
        var built = new (string Text, Action OnClick)[actions.Length];
        for (int i = 0; i < actions.Length; i++) built[i] = (actions[i].Text(), actions[i].OnClick);
        string message = text();
        _textSource = text;
        _actionSources.Clear();
        foreach (var a in actions) _actionSources.Add(a.Text);
        Show(key, message, warning, built);
    }

    /// <summary>Rebuilds the texts of the shown notice (UI language changed); notices with fixed texts stay.</summary>
    public void RefreshTexts()
    {
        if (CurrentKey == null || _textSource == null) return;
        _message = _textSource();
        AccessibleName = _message;
        base.Text = _message;
        for (int i = 0; i < _actions.Count && i < _actionSources.Count; i++) _actions[i] = (_actionSources[i](), _actions[i].OnClick);
        LayoutParts();
        Invalidate();
    }

    private void Show(string key, string text, bool warning, (string Text, Action OnClick)[] actions)
    {
        CurrentKey = key;
        _message = text;
        _warning = warning;
        _actions.Clear();
        _actions.AddRange(actions);
        _hover = _pressed = -1;
        AccessibleName = text;
        base.Text = text;
        if (Height != BarHeight) Height = BarHeight;
        LayoutParts();
        if (!Visible) Visible = true;
        LayoutRequested?.Invoke(); // the owner positions it (and keeps it above the workspace in the z-order)
        Invalidate();
    }

    public void HideBar()
    {
        CurrentKey = null;
        _actions.Clear();
        _textSource = null;
        _actionSources.Clear();
        _hover = _pressed = -1;
        Visible = false;
    }

    public void HideIf(string key)
    {
        if (string.Equals(CurrentKey, key, StringComparison.Ordinal)) HideBar();
    }

    /// <summary>Creates the window and fonts ahead of the first notice (called once the main window is idle).</summary>
    public void Prewarm()
    {
        if (!IsHandleCreated) CreateHandle();
        EnsureFonts();
    }

    /// <summary>Invokes action <paramref name="index"/> as a click would (tests, keyboard).</summary>
    internal void InvokeAction(int index)
    {
        if ((uint)index < (uint)_actions.Count) _actions[index].OnClick();
    }

    public void ApplyTheme(Palette palette)
    {
        _p = palette;
        BackColor = palette.InfoBack;
        ForeColor = palette.InfoText;
        Invalidate();
    }

    private void EnsureFonts()
    {
        // Relative to the control's font, which WinForms rescales per monitor (PerMonitorV2): fixed point sizes kept the
        // system-DPI glyph size on a 150 % monitor.
        _glyphFont ??= new Font(Glyphs.FamilyName, Font.SizeInPoints * (10f / 9f));
        _closeFont ??= new Font(Glyphs.FamilyName, Font.SizeInPoints * (8f / 9f));
        if (_linkFont == null || !ReferenceEquals(_linkFontBase, Font))
        {
            _linkFont?.Dispose();
            _linkFont = new Font(Font, FontStyle.Underline);
            _linkFontBase = Font;
        }
    }

    private Font? _closeFont;
    private Font? _linkFontBase;

    /// <summary>Disposes the fonts this bar created (a DPI or font change creates new ones; the old ones never leak).</summary>
    private void DropFonts()
    {
        _glyphFont?.Dispose();
        _glyphFont = null;
        _closeFont?.Dispose();
        _closeFont = null;
        _linkFont?.Dispose();
        _linkFont = null;
        _linkFontBase = null;
    }

    private void LayoutParts()
    {
        _actionBounds.Clear();
        int h = ClientSize.Height, w = ClientSize.Width;
        int pad = LogicalToDeviceUnits(6);
        int iconW = LogicalToDeviceUnits(26), closeW = LogicalToDeviceUnits(30);
        _iconBounds = new Rectangle(pad, 0, iconW, h);
        _closeBounds = new Rectangle(w - closeW - pad / 2, 0, closeW, h);
        int right = _closeBounds.Left - pad;
        var widths = new int[_actions.Count];
        for (int i = 0; i < _actions.Count; i++)
            widths[i] = TextRenderer.MeasureText(_actions[i].Text, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width + LogicalToDeviceUnits(6);
        // Actions are right-aligned next to the close glyph; the message takes the rest (ellipsis).
        var bounds = new Rectangle[_actions.Count];
        for (int i = _actions.Count - 1; i >= 0; i--)
        {
            int x = right - widths[i];
            bounds[i] = new Rectangle(x, 0, widths[i], h);
            right = x - LogicalToDeviceUnits(14);
        }
        _actionBounds.AddRange(bounds);
        _textBounds = Rectangle.FromLTRB(_iconBounds.Right, 0, Math.Max(_iconBounds.Right, right), h);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutParts();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        EnsureFonts();
        var g = e.Graphics;
        using (var bg = new SolidBrush(_p.InfoBack)) g.FillRectangle(bg, ClientRectangle);
        using (var line = new Pen(_warning ? _p.Accent : _p.Border)) g.DrawLine(line, 0, 0, Width, 0);
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(g, (_warning ? Glyphs.Warning : Glyphs.Info).ToString(), _glyphFont, _iconBounds, _p.InfoText, flags | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, _message, Font, _textBounds, _p.InfoText, flags | TextFormatFlags.EndEllipsis);
        for (int i = 0; i < _actions.Count && i < _actionBounds.Count; i++)
        {
            var font = _hover == i ? _linkFont! : Font;
            TextRenderer.DrawText(g, _actions[i].Text, font, _actionBounds[i], _p.Accent, flags | TextFormatFlags.HorizontalCenter);
        }
        if (_hover == -2)
            using (var hb = new SolidBrush(_p.Hover)) g.FillRectangle(hb, Rectangle.Inflate(_closeBounds, 0, -LogicalToDeviceUnits(4)));
        TextRenderer.DrawText(g, Glyphs.Close.ToString(), _closeFont, _closeBounds, _p.InfoText, flags | TextFormatFlags.HorizontalCenter);
    }

    private int HitPart(Point p)
    {
        if (_closeBounds.Contains(p)) return -2;
        for (int i = 0; i < _actionBounds.Count; i++)
            if (_actionBounds[i].Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hit = HitPart(e.Location);
        if (hit == _hover) return;
        _hover = hit;
        Cursor = hit == -1 ? Cursors.Default : Cursors.Hand;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover == -1) return;
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _pressed = e.Button == MouseButtons.Left ? HitPart(e.Location) : -1;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = e.Button == MouseButtons.Left ? HitPart(e.Location) : -1;
        int pressed = _pressed;
        _pressed = -1;
        if (hit != pressed || hit == -1) return;
        if (hit == -2) { HideBar(); return; }
        if (hit < _actions.Count) _actions[hit].OnClick(); // may replace or hide this notice
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        DropFonts();
        Height = BarHeight;
        LayoutParts();
        LayoutRequested?.Invoke();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        DropFonts();
        LayoutParts();
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new InfoBarAccessibleObject(this);

    protected override void Dispose(bool disposing)
    {
        if (disposing) DropFonts();
        base.Dispose(disposing);
    }

    private sealed class InfoBarAccessibleObject(InfoBar owner) : ControlAccessibleObject(owner)
    {
        public override string? Name => owner.Message;
        public override string? Description => string.Join(" · ", owner.ActionTexts) + " · " + Loc.T(S.InfoClose);
        public override AccessibleRole Role => AccessibleRole.Alert;
    }
}
