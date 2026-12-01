using DiskLens.App.Localization;
using DiskLens.App.Startup;
using DiskLens.App.Theming;

namespace DiskLens.App.Controls;

/// <summary>Owner-drawn, clickable path segments (store root → treemap root). Leading segments collapse to "…".</summary>
internal sealed class BreadcrumbBar : Control, IThemedControl
{
    private readonly List<(uint Node, string Text)> _segments = [];
    private readonly List<(Rectangle Bounds, int Index)> _layout = [];
    private int _hover = -1;
    private Palette _p = ThemeManager.Current;
    private Font? _glyphFont;

    public BreadcrumbBar()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        AccessibleRole = AccessibleRole.ToolBar;
        AccessibleName = Loc.T(S.AccBreadcrumb);
        UpdateFonts();
    }

    /// <summary>The UI language changed: the accessible name follows it.</summary>
    public void ApplyStrings() => AccessibleName = Loc.T(S.AccBreadcrumb);

    /// <summary>A segment was clicked (its node).</summary>
    public event Action<uint>? SegmentClicked;

    public void SetSegments(IEnumerable<(uint Node, string Text)> segments)
    {
        _segments.Clear();
        _segments.AddRange(segments);
        AccessibleDescription = string.Join(" › ", _segments.Select(s => s.Text));
        _hover = -1;
        Invalidate();
    }

    public void ApplyTheme(Palette palette)
    {
        _p = palette;
        BackColor = palette.Surface;
        Invalidate();
    }

    private void UpdateFonts()
    {
        _glyphFont?.Dispose();
        _glyphFont = new Font(Glyphs.FamilyName, Math.Max(6f, Font.SizeInPoints * 0.7f), FontStyle.Regular, GraphicsUnit.Point);
    }

    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); UpdateFonts(); Invalidate(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); UpdateFonts(); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        TraceTiming.MarkFirstPaint();
        var g = e.Graphics;
        g.Clear(_p.Surface);
        _layout.Clear();
        if (_segments.Count == 0) return;
        int pad = LogicalToDeviceUnits(6);
        int sepW = LogicalToDeviceUnits(14);
        var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var widths = _segments.Select(s => TextRenderer.MeasureText(g, s.Text, Font, Size.Empty, flags).Width + 2 * pad).ToArray();
        int ellipsisW = TextRenderer.MeasureText(g, "…", Font, Size.Empty, flags).Width + 2 * pad;
        // Drop leading segments until the rest fits (always keep the last one).
        int first = 0;
        int total = widths.Sum() + sepW * (_segments.Count - 1);
        while (first < _segments.Count - 1 && total > ClientSize.Width - LogicalToDeviceUnits(4))
        {
            total -= widths[first] + sepW;
            if (first == 0) total += ellipsisW + sepW;
            first++;
        }
        int x = LogicalToDeviceUnits(2);
        int h = ClientSize.Height;
        if (first > 0)
        {
            var r = new Rectangle(x, 0, ellipsisW, h);
            _layout.Add((r, first - 1));
            DrawSegment(g, r, "…", first - 1, flags);
            x += ellipsisW;
            DrawSeparator(g, new Rectangle(x, 0, sepW, h));
            x += sepW;
        }
        for (int i = first; i < _segments.Count; i++)
        {
            int w = Math.Min(widths[i], Math.Max(LogicalToDeviceUnits(30), ClientSize.Width - x));
            var r = new Rectangle(x, 0, w, h);
            _layout.Add((r, i));
            DrawSegment(g, r, _segments[i].Text, i, flags | TextFormatFlags.EndEllipsis);
            x += w;
            if (i < _segments.Count - 1)
            {
                DrawSeparator(g, new Rectangle(x, 0, sepW, h));
                x += sepW;
            }
        }
    }

    private void DrawSegment(Graphics g, Rectangle r, string text, int index, TextFormatFlags flags)
    {
        bool last = index == _segments.Count - 1;
        if (index == _hover && !last)
        {
            using var b = new SolidBrush(_p.Hover);
            g.FillRectangle(b, Rectangle.Inflate(r, 0, -LogicalToDeviceUnits(3)));
        }
        var tr = Rectangle.Inflate(r, -LogicalToDeviceUnits(6), 0);
        TextRenderer.DrawText(g, text, Font, tr, last ? _p.Text : _p.TextDim, flags);
    }

    private void DrawSeparator(Graphics g, Rectangle r) =>
        TextRenderer.DrawText(g, Glyphs.ChevronRight.ToString(), _glyphFont, r, _p.TextDim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

    private int HitTest(Point p)
    {
        foreach (var (b, i) in _layout)
            if (b.Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = HitTest(e.Location);
        if (h == _hover) return;
        _hover = h;
        Cursor = h >= 0 && h < _segments.Count - 1 ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        int h = HitTest(e.Location);
        if (h >= 0 && h < _segments.Count) SegmentClicked?.Invoke(_segments[h].Node);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _glyphFont?.Dispose();
        base.Dispose(disposing);
    }
}
