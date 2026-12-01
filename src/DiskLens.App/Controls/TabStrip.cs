using DiskLens.App.Theming;

namespace DiskLens.App.Controls;

/// <summary>Minimal themed tab header strip (the bottom pane: File Types / Largest Files).</summary>
internal sealed class TabStrip : Control, IThemedControl
{
    private readonly List<Func<string>> _tabs = [];
    private readonly List<Rectangle> _bounds = [];
    private int _selected;
    private int _hover = -1;
    private Palette _p = ThemeManager.Current;

    public TabStrip()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        AccessibleRole = AccessibleRole.PageTabList;
        Height = LogicalToDeviceUnits(30);
    }

    public event Action<int>? SelectedIndexChanged;

    public int SelectedIndex
    {
        get => _selected;
        set
        {
            int v = Math.Clamp(value, 0, Math.Max(0, _tabs.Count - 1));
            if (v == _selected) return;
            _selected = v;
            Invalidate();
            SelectedIndexChanged?.Invoke(v);
        }
    }

    public void AddTab(Func<string> title)
    {
        _tabs.Add(title);
        Invalidate();
    }

    public void ApplyTheme(Palette palette)
    {
        _p = palette;
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Height = LogicalToDeviceUnits(30);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(_p.Surface);
        _bounds.Clear();
        int x = LogicalToDeviceUnits(4);
        int pad = LogicalToDeviceUnits(12);
        for (int i = 0; i < _tabs.Count; i++)
        {
            string t = _tabs[i]();
            int w = TextRenderer.MeasureText(g, t, Font).Width + 2 * pad;
            var r = new Rectangle(x, 0, w, Height);
            _bounds.Add(r);
            bool sel = i == _selected;
            if (sel || i == _hover)
            {
                using var b = new SolidBrush(sel ? _p.Back : _p.Hover);
                g.FillRectangle(b, r);
            }
            TextRenderer.DrawText(g, t, Font, r, sel ? _p.Text : _p.TextDim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            if (sel)
            {
                using var acc = new SolidBrush(_p.Accent);
                g.FillRectangle(acc, r.X, r.Bottom - LogicalToDeviceUnits(2), r.Width, LogicalToDeviceUnits(2));
                if (Focused) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(r, -2, -2));
            }
            x += w;
        }
        using var line = new Pen(_p.Border);
        g.DrawLine(line, 0, Height - 1, ClientSize.Width, Height - 1);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = _bounds.FindIndex(b => b.Contains(e.Location));
        if (h != _hover) { _hover = h; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int h = _bounds.FindIndex(b => b.Contains(e.Location));
        if (h >= 0) SelectedIndex = h;
    }

    protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) is Keys.Left or Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Left) SelectedIndex--;
        else if (e.KeyCode == Keys.Right) SelectedIndex++;
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}
