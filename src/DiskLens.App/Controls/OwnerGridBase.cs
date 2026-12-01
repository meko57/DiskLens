using DiskLens.App.Interop;
using DiskLens.App.Localization;
using DiskLens.App.Startup;
using DiskLens.App.Theming;

namespace DiskLens.App.Controls;

/// <summary>A column of an <see cref="OwnerGridBase"/>. Widths are logical (96 DPI) pixels.</summary>
internal sealed class GridColumn
{
    public required int Id { get; init; }
    public required string Key { get; init; }
    public required Func<string> Header { get; init; }
    public int Width { get; set; }
    public int DefaultWidth { get; init; }
    public bool Visible { get; set; } = true;
    public bool DefaultVisible { get; init; } = true;
    public int Order { get; set; }
    public bool RightAlign { get; init; }
    public bool CanHide { get; init; } = true;
    public bool Sortable { get; init; } = true;
}

/// <summary>
/// Owner-drawn, virtual grid base: header (click = sort, drag edge = resize, drag = reorder, right-click = column
/// picker), native scroll bars via WS_VSCROLL/WS_HSCROLL + SetScrollInfo (thumb tracking through
/// GetScrollInfo(SIF_TRACKPOS), so more than 65,535 rows scroll correctly), keyboard navigation, tooltips for
/// truncated cells only, and a UI Automation provider exposing rows. Every metric comes from DeviceDpi.
/// </summary>
internal abstract class OwnerGridBase : Control, IThemedControl
{
    private readonly List<GridColumn> _columns = [];
    private List<GridColumn> _visible = [];
    private int _topRow;
    private int _hOffset;
    private int _focused = -1;
    private int _hoverRow = -1;

    // header interaction
    private int _resizeIndex = -1;
    private int _resizeStartX, _resizeStartW;
    private int _pressIndex = -1;
    private Point _pressPoint;
    private bool _dragging;
    private int _dropIndex = -1;

    // tooltips
    private readonly ToolTip _tip = new() { ShowAlways = false, UseAnimation = false, UseFading = false };
    private readonly System.Windows.Forms.Timer _tipTimer = new() { Interval = 500 };
    private (int Row, int Col) _tipCell = (-1, -1);
    private bool _tipShown;

    protected OwnerGridBase()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.StandardDoubleClick, true);
        TabStop = true;
        P = ThemeManager.Current;
        _tipTimer.Tick += (_, _) => { _tipTimer.Stop(); ShowTipIfTruncated(); };
        UpdateMetrics();
    }

    protected Palette P { get; private set; }
    protected int RowHeight { get; private set; } = 20;
    protected int HeaderHeight { get; private set; } = 24;
    protected int CellPadding => LogicalToDeviceUnits(5);

    public abstract int RowCount { get; }

    public IReadOnlyList<GridColumn> Columns => _columns;
    protected IReadOnlyList<GridColumn> VisibleColumns => _visible;

    public int SortColumnId { get; protected set; } = -1;
    public bool SortDescending { get; protected set; }

    /// <summary>The header was clicked (sortable column). Derived classes or owners decide the new order.</summary>
    public event Action<GridColumn>? HeaderClicked;

    /// <summary>Widths, visibility or order changed (persist them).</summary>
    public event Action? ColumnsChanged;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= User32.WS_VSCROLL | User32.WS_HSCROLL;
            return cp;
        }
    }

    // ---- columns -----------------------------------------------------------------------------

    protected void AddColumn(GridColumn c)
    {
        if (c.Width <= 0) c.Width = c.DefaultWidth;
        c.Order = _columns.Count;
        _columns.Add(c);
        RebuildVisible();
    }

    protected void RebuildVisible()
    {
        _visible = _columns.Where(c => c.Visible).OrderBy(c => c.Order).ToList();
        UpdateScrollBars();
        Invalidate();
    }

    public void ResetColumns()
    {
        for (int i = 0; i < _columns.Count; i++)
        {
            _columns[i].Width = _columns[i].DefaultWidth;
            _columns[i].Visible = _columns[i].DefaultVisible;
            _columns[i].Order = i;
        }
        RebuildVisible();
        ColumnsChanged?.Invoke();
    }

    public void SetColumnState(string key, int width, bool visible, int order)
    {
        var c = _columns.Find(x => string.Equals(x.Key, key, StringComparison.Ordinal));
        if (c == null) return;
        if (width > 8) c.Width = Math.Min(width, 4000);
        c.Visible = visible || !c.CanHide;
        c.Order = order;
    }

    public void ApplyColumnStates() => RebuildVisible();

    protected int WidthPx(GridColumn c) => LogicalToDeviceUnits(c.Width);

    protected int TotalWidth
    {
        get
        {
            int w = 0;
            foreach (var c in _visible) w += WidthPx(c);
            return w;
        }
    }

    /// <summary>Visible column at client x, and its left edge in client coordinates.</summary>
    protected GridColumn? ColumnAt(int x, out int left, out int index)
    {
        int cur = -_hOffset;
        for (int i = 0; i < _visible.Count; i++)
        {
            int w = WidthPx(_visible[i]);
            if (x >= cur && x < cur + w) { left = cur; index = i; return _visible[i]; }
            cur += w;
        }
        left = 0;
        index = -1;
        return null;
    }

    protected int ColumnLeft(GridColumn col)
    {
        int cur = -_hOffset;
        foreach (var c in _visible)
        {
            if (ReferenceEquals(c, col)) return cur;
            cur += WidthPx(c);
        }
        return int.MinValue;
    }

    // ---- rows & scrolling --------------------------------------------------------------------

    public int TopRow
    {
        get => _topRow;
        set
        {
            int max = Math.Max(0, RowCount - FullyVisibleRows);
            int v = Math.Clamp(value, 0, max);
            if (v == _topRow) return;
            _topRow = v;
            UpdateScrollBars();
            HideTip();
            Invalidate();
        }
    }

    public int FocusedIndex
    {
        get => _focused;
        protected set => _focused = value < RowCount ? value : RowCount - 1;
    }

    protected int FullyVisibleRows => Math.Max(1, (ClientSize.Height - HeaderHeight) / Math.Max(1, RowHeight));

    protected int RowAt(int y)
    {
        if (y < HeaderHeight) return -1;
        int r = _topRow + (y - HeaderHeight) / RowHeight;
        return r < RowCount ? r : -1;
    }

    protected Rectangle RowBounds(int row) =>
        new(0, HeaderHeight + (row - _topRow) * RowHeight, ClientSize.Width, RowHeight);

    public void EnsureVisible(int row)
    {
        if (row < 0) return;
        if (row < _topRow) TopRow = row;
        else if (row >= _topRow + FullyVisibleRows) TopRow = row - FullyVisibleRows + 1;
    }

    /// <summary>Call after the row count changed.</summary>
    public void UpdateScrollBars()
    {
        if (!IsHandleCreated) return;
        int maxTop = Math.Max(0, RowCount - FullyVisibleRows);
        if (_topRow > maxTop) _topRow = maxTop;
        SetBar(User32.SB_VERT, RowCount, FullyVisibleRows, _topRow, disableNoScroll: true);
        int total = TotalWidth;
        int maxH = Math.Max(0, total - ClientSize.Width);
        if (_hOffset > maxH) _hOffset = maxH;
        SetBar(User32.SB_HORZ, total, ClientSize.Width, _hOffset, disableNoScroll: false);
    }

    private unsafe void SetBar(int bar, int count, int page, int pos, bool disableNoScroll)
    {
        var si = new SCROLLINFO
        {
            cbSize = (uint)sizeof(SCROLLINFO),
            fMask = User32.SIF_RANGE | User32.SIF_PAGE | User32.SIF_POS | (disableNoScroll ? User32.SIF_DISABLENOSCROLL : 0),
            nMin = 0,
            nMax = Math.Max(0, count - 1),
            nPage = (uint)Math.Max(0, page),
            nPos = pos,
        };
        User32.SetScrollInfo(Handle, bar, &si, 1);
    }

    private unsafe int TrackPos(int bar)
    {
        var si = new SCROLLINFO { cbSize = (uint)sizeof(SCROLLINFO), fMask = User32.SIF_TRACKPOS };
        return User32.GetScrollInfo(Handle, bar, &si) != 0 ? si.nTrackPos : 0;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == User32.WM_VSCROLL)
        {
            int code = (int)(m.WParam & 0xFFFF);
            int page = FullyVisibleRows;
            switch (code)
            {
                case User32.SB_LINEUP: TopRow--; break;
                case User32.SB_LINEDOWN: TopRow++; break;
                case User32.SB_PAGEUP: TopRow -= page; break;
                case User32.SB_PAGEDOWN: TopRow += page; break;
                case User32.SB_TOP: TopRow = 0; break;
                case User32.SB_BOTTOM: TopRow = RowCount; break;
                case User32.SB_THUMBTRACK:
                case User32.SB_THUMBPOSITION: TopRow = TrackPos(User32.SB_VERT); break; // 32-bit position
            }
            m.Result = 0;
            return;
        }
        if (m.Msg == User32.WM_HSCROLL)
        {
            int code = (int)(m.WParam & 0xFFFF);
            int line = LogicalToDeviceUnits(20);
            int v = _hOffset;
            switch (code)
            {
                case User32.SB_LINEUP: v -= line; break;
                case User32.SB_LINEDOWN: v += line; break;
                case User32.SB_PAGEUP: v -= ClientSize.Width; break;
                case User32.SB_PAGEDOWN: v += ClientSize.Width; break;
                case User32.SB_TOP: v = 0; break;
                case User32.SB_BOTTOM: v = TotalWidth; break;
                case User32.SB_THUMBTRACK:
                case User32.SB_THUMBPOSITION: v = TrackPos(User32.SB_HORZ); break;
            }
            SetHOffset(v);
            m.Result = 0;
            return;
        }
        if (m.Msg == User32.WM_MOUSEHWHEEL)
        {
            int delta = (short)((m.WParam >> 16) & 0xFFFF);
            SetHOffset(_hOffset + delta * LogicalToDeviceUnits(40) / 120);
            m.Result = 0;
            return;
        }
        base.WndProc(ref m);
    }

    private void SetHOffset(int v)
    {
        int max = Math.Max(0, TotalWidth - ClientSize.Width);
        v = Math.Clamp(v, 0, max);
        if (v == _hOffset) return;
        _hOffset = v;
        UpdateScrollBars();
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        int lines = SystemInformation.MouseWheelScrollLines;
        if (lines < 0) lines = FullyVisibleRows; // "one screen at a time"
        TopRow -= e.Delta * Math.Max(1, lines) / 120;
    }

    // ---- metrics, theme, DPI -----------------------------------------------------------------

    protected virtual void UpdateMetrics()
    {
        RowHeight = Math.Max(Font.Height + LogicalToDeviceUnits(6), LogicalToDeviceUnits(20));
        HeaderHeight = RowHeight + LogicalToDeviceUnits(4);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        UpdateMetrics();
        UpdateScrollBars();
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateMetrics();
        UpdateScrollBars();
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ThemeManager.ApplyScrollBarTheme(this);
        UpdateScrollBars();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateScrollBars();
    }

    public virtual void ApplyTheme(Palette palette)
    {
        P = palette;
        BackColor = palette.Back;
        ForeColor = palette.Text;
        ThemeManager.ApplyScrollBarTheme(this);
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    // ---- painting ----------------------------------------------------------------------------

    /// <summary>Called before rows are painted; take the store lock and snapshot rows here.</summary>
    protected virtual void BeginPaintRows(int first, int last) { }

    /// <summary>Called after backgrounds, before cells (e.g. icons through one HDC).</summary>
    protected virtual void PaintRowsOverlay(Graphics g, int first, int last) { }

    protected abstract void PaintCell(Graphics g, int row, GridColumn col, Rectangle cell, bool selected);

    protected virtual bool IsRowSelected(int row) => row == _focused;

    /// <summary>Text for a cell (tooltips and accessibility). Null when unknown.</summary>
    protected abstract string? GetCellText(int row, GridColumn col);

    /// <summary>Available width for a cell's text (the Name column subtracts indentation and icon).</summary>
    protected virtual int TextWidthOf(int row, GridColumn col, int cellWidth) => cellWidth - 2 * CellPadding;

    protected virtual Font FontOf(int row) => Font;

    /// <summary>A paint at least this long (ms) records its phases in the --trace-timing spans.</summary>
    private const double SlowPaintMs = 12;
    private const int PhaseRows = 0, PhaseOverlay = 1, PhaseHeader = 2, PhaseCells = 3, MaxPhaseColumns = 16;
    private readonly long[] _phaseTicks = new long[PhaseCells + MaxPhaseColumns];

    protected override void OnPaint(PaintEventArgs e)
    {
        double t0 = TraceTiming.NowMs;
        bool trace = TraceTiming.Enabled;
        long cpu0 = 0;
        uint faults0 = 0;
        if (trace)
        {
            Array.Clear(_phaseTicks);
            cpu0 = Interop.Kernel32Ex.CurrentThreadCycles();
            faults0 = Interop.Kernel32Ex.ProcessPageFaults();
        }
        try { PaintGrid(e, trace); }
        finally
        {
            TraceTiming.Span(GetType().Name + ".paint", t0);
            if (trace && TraceTiming.NowMs - t0 >= SlowPaintMs)
            {
                TracePhases(t0);
                // CPU the UI thread used during the paint, in millions of cycles (the rest of the wall time it waited:
                // preempted or blocked), and the page faults of the whole process meanwhile, in thousands.
                TraceTiming.Span(GetType().Name + ".mcycles", t0, (Interop.Kernel32Ex.CurrentThreadCycles() - cpu0) / 1e6);
                TraceTiming.Span(GetType().Name + ".faultsK", t0, (Interop.Kernel32Ex.ProcessPageFaults() - faults0) / 1000.0);
            }
        }
    }

    private void TracePhases(double t0)
    {
        string name = GetType().Name;
        double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        TraceTiming.Span(name + ".rows", t0, _phaseTicks[PhaseRows] * f);
        TraceTiming.Span(name + ".overlay", t0, _phaseTicks[PhaseOverlay] * f);
        TraceTiming.Span(name + ".header", t0, _phaseTicks[PhaseHeader] * f);
        for (int i = 0; i < _visible.Count && i < MaxPhaseColumns; i++)
            TraceTiming.Span(name + ".col." + _visible[i].Key, t0, _phaseTicks[PhaseCells + i] * f);
    }

    private void PaintGrid(PaintEventArgs e, bool trace)
    {
        TraceTiming.MarkFirstPaint();
        var g = e.Graphics;
        g.Clear(P.Back);
        int first = _topRow;
        int last = Math.Min(RowCount - 1, _topRow + FullyVisibleRows);
        long ts = trace ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (last >= first) BeginPaintRows(first, last);
        if (trace) ts = Phase(PhaseRows, ts);

        bool focused = Focused || ContainsFocus;
        using (var selBrush = new SolidBrush(focused ? P.Sel : P.SelInactive))
        using (var hoverBrush = new SolidBrush(P.Hover))
        {
            for (int r = first; r <= last; r++)
            {
                var rb = RowBounds(r);
                if (!rb.IntersectsWith(e.ClipRectangle)) continue;
                if (IsRowSelected(r)) g.FillRectangle(selBrush, rb);
                else if (r == _hoverRow) g.FillRectangle(hoverBrush, rb);
            }
        }
        if (trace) ts = System.Diagnostics.Stopwatch.GetTimestamp();
        if (last >= first) PaintRowsOverlay(g, first, last);
        if (trace) ts = Phase(PhaseOverlay, ts);

        for (int r = first; r <= last; r++)
        {
            var rb = RowBounds(r);
            if (!rb.IntersectsWith(e.ClipRectangle)) continue;
            bool sel = IsRowSelected(r);
            int x = -_hOffset;
            for (int ci = 0; ci < _visible.Count; ci++)
            {
                var c = _visible[ci];
                int w = WidthPx(c);
                var cell = new Rectangle(x, rb.Y, w, rb.Height);
                if (cell.Right > 0 && cell.Left < ClientSize.Width)
                {
                    PaintCell(g, r, c, cell, sel);
                    if (trace && ci < MaxPhaseColumns) ts = Phase(PhaseCells + ci, ts);
                }
                x += w;
            }
            if (r == _focused && focused)
            {
                using var pen = new Pen(P.Focus);
                g.DrawRectangle(pen, rb.X, rb.Y, rb.Width - 1, rb.Height - 1);
            }
        }
        if (trace) ts = System.Diagnostics.Stopwatch.GetTimestamp();
        PaintHeader(g);
        PaintEmpty(g);
        if (trace) Phase(PhaseHeader, ts);
    }

    private long Phase(int index, long since)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        _phaseTicks[index] += now - since;
        return now;
    }

    /// <summary>Optional message when there are no rows.</summary>
    protected virtual string? EmptyText => null;

    private void PaintEmpty(Graphics g)
    {
        if (RowCount > 0 || EmptyText is not string text) return;
        var r = new Rectangle(0, HeaderHeight, ClientSize.Width, Math.Max(RowHeight * 3, ClientSize.Height - HeaderHeight));
        TextRenderer.DrawText(g, text, Font, r, P.TextDim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
    }

    private void PaintHeader(Graphics g)
    {
        var hb = new Rectangle(0, 0, ClientSize.Width, HeaderHeight);
        using (var b = new SolidBrush(P.Header)) g.FillRectangle(b, hb);
        using var line = new Pen(P.Border);
        g.DrawLine(line, 0, HeaderHeight - 1, ClientSize.Width, HeaderHeight - 1);
        int x = -_hOffset;
        for (int i = 0; i < _visible.Count; i++)
        {
            var c = _visible[i];
            int w = WidthPx(c);
            var cell = new Rectangle(x, 0, w, HeaderHeight - 1);
            if (cell.Right > 0 && cell.Left < ClientSize.Width)
            {
                var textRect = Rectangle.Inflate(cell, -CellPadding, 0);
                bool sorted = c.Id == SortColumnId;
                if (sorted) textRect.Width -= LogicalToDeviceUnits(12);
                var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                            TextFormatFlags.NoPrefix | (c.RightAlign ? TextFormatFlags.Right : TextFormatFlags.Left);
                TextRenderer.DrawText(g, c.Header(), Font, textRect, P.HeaderText, flags);
                if (sorted) DrawSortArrow(g, new Rectangle(cell.Right - LogicalToDeviceUnits(14), 0, LogicalToDeviceUnits(10), HeaderHeight), SortDescending);
                g.DrawLine(line, cell.Right - 1, LogicalToDeviceUnits(4), cell.Right - 1, HeaderHeight - LogicalToDeviceUnits(5));
                if (_dragging && i == _dropIndex)
                {
                    using var acc = new Pen(P.Accent, LogicalToDeviceUnits(2));
                    g.DrawLine(acc, cell.Left + 1, 0, cell.Left + 1, HeaderHeight);
                }
            }
            x += w;
        }
    }

    private void DrawSortArrow(Graphics g, Rectangle r, bool descending)
    {
        int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
        int s = LogicalToDeviceUnits(3);
        Point[] pts = descending
            ? [new(cx - s, cy - s / 2), new(cx + s, cy - s / 2), new(cx, cy + s)]
            : [new(cx - s, cy + s / 2), new(cx + s, cy + s / 2), new(cx, cy - s)];
        using var b = new SolidBrush(P.TextDim);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.FillPolygon(b, pts);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.Default;
    }

    protected void DrawCellText(Graphics g, string text, Font font, Rectangle cell, Color color, bool rightAlign)
    {
        if (text.Length == 0) return;
        var r = Rectangle.Inflate(cell, -CellPadding, 0);
        if (r.Width <= 2) return;
        var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | (rightAlign ? TextFormatFlags.Right : TextFormatFlags.Left);
        TextRenderer.DrawText(g, text, font, r, color, flags);
    }

    // ---- mouse -------------------------------------------------------------------------------

    private int EdgeAt(int x)
    {
        int tol = LogicalToDeviceUnits(4);
        int cur = -_hOffset;
        for (int i = 0; i < _visible.Count; i++)
        {
            cur += WidthPx(_visible[i]);
            if (Math.Abs(x - cur) <= tol) return i;
        }
        return -1;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Focused) Focus();
        HideTip();
        if (e.Y < HeaderHeight)
        {
            if (e.Button == MouseButtons.Left)
            {
                int edge = EdgeAt(e.X);
                if (edge >= 0)
                {
                    _resizeIndex = edge;
                    _resizeStartX = e.X;
                    _resizeStartW = WidthPx(_visible[edge]);
                    Capture = true;
                    return;
                }
                ColumnAt(e.X, out _, out int idx);
                _pressIndex = idx;
                _pressPoint = e.Location;
                _dragging = false;
                Capture = true;
            }
            else if (e.Button == MouseButtons.Right)
            {
                ShowColumnPicker(e.Location);
            }
            return;
        }
        int row = RowAt(e.Y);
        OnRowMouseDown(row, e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_resizeIndex >= 0)
        {
            int px = Math.Max(LogicalToDeviceUnits(24), _resizeStartW + e.X - _resizeStartX);
            _visible[_resizeIndex].Width = Math.Max(24, (int)Math.Round(px * 96.0 / DeviceDpi));
            UpdateScrollBars();
            Invalidate();
            return;
        }
        if (_pressIndex >= 0)
        {
            if (!_dragging && Math.Abs(e.X - _pressPoint.X) > LogicalToDeviceUnits(6)) _dragging = true;
            if (_dragging)
            {
                ColumnAt(Math.Clamp(e.X, 0, Math.Max(0, ClientSize.Width - 1)), out int left, out int idx);
                if (idx >= 0 && e.X > left + WidthPx(_visible[idx]) / 2) idx++;
                _dropIndex = idx < 0 ? _visible.Count : idx;
                Invalidate(new Rectangle(0, 0, ClientSize.Width, HeaderHeight));
            }
            return;
        }
        if (e.Y < HeaderHeight)
        {
            Cursor = EdgeAt(e.X) >= 0 ? Cursors.VSplit : Cursors.Default;
            SetHover(-1);
            HideTip();
            return;
        }
        Cursor = Cursors.Default;
        int row = RowAt(e.Y);
        SetHover(row);
        var col = ColumnAt(e.X, out _, out int ci);
        var cell = (row, col == null ? -1 : ci);
        if (cell != _tipCell)
        {
            HideTip();
            _tipCell = cell;
            if (row >= 0 && col != null) _tipTimer.Start();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_resizeIndex >= 0)
        {
            _resizeIndex = -1;
            Capture = false;
            ColumnsChanged?.Invoke();
            return;
        }
        if (_pressIndex >= 0)
        {
            int press = _pressIndex;
            _pressIndex = -1;
            Capture = false;
            if (_dragging)
            {
                _dragging = false;
                MoveColumn(press, _dropIndex);
                _dropIndex = -1;
                Invalidate();
                return;
            }
            if (press < _visible.Count && _visible[press].Sortable) HeaderClicked?.Invoke(_visible[press]);
            return;
        }
        if (e.Y >= HeaderHeight) OnRowMouseUp(RowAt(e.Y), e);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Y < HeaderHeight) return;
        int row = RowAt(e.Y);
        if (row >= 0) OnRowDoubleClick(row, e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetHover(-1);
        HideTip();
        _tipCell = (-1, -1);
    }

    private void SetHover(int row)
    {
        if (row == _hoverRow) return;
        int old = _hoverRow;
        _hoverRow = row;
        if (old >= 0) Invalidate(RowBounds(old));
        if (row >= 0) Invalidate(RowBounds(row));
    }

    private void MoveColumn(int from, int to)
    {
        if (from < 0 || from >= _visible.Count || to < 0) return;
        var list = _visible.ToList();
        var c = list[from];
        list.RemoveAt(from);
        if (to > from) to--;
        list.Insert(Math.Clamp(to, 0, list.Count), c);
        for (int i = 0; i < list.Count; i++) list[i].Order = i;
        int next = list.Count;
        foreach (var hidden in _columns.Where(x => !x.Visible).OrderBy(x => x.Order)) hidden.Order = next++;
        RebuildVisible();
        ColumnsChanged?.Invoke();
    }

    protected virtual void OnRowMouseDown(int row, MouseEventArgs e)
    {
        if (row >= 0) SetFocusedIndex(row, Control.ModifierKeys, keyboard: false);
    }

    protected virtual void OnRowMouseUp(int row, MouseEventArgs e) { }

    protected virtual void OnRowDoubleClick(int row, MouseEventArgs e) { }

    private void ShowColumnPicker(Point location)
    {
        var menu = new ContextMenuStrip { Renderer = new ThemedToolStripRenderer(P) };
        foreach (var c in _columns.OrderBy(c => c.Order))
        {
            var item = new ToolStripMenuItem(c.Header()) { Checked = c.Visible, Enabled = c.CanHide, CheckOnClick = true };
            var col = c;
            item.CheckedChanged += (_, _) =>
            {
                col.Visible = item.Checked;
                RebuildVisible();
                ColumnsChanged?.Invoke();
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Loc.T(S.ColumnsReset), null, (_, _) => ResetColumns());
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(this, location);
    }

    // ---- keyboard ----------------------------------------------------------------------------

    protected override bool IsInputKey(Keys keyData)
    {
        switch (keyData & Keys.KeyCode)
        {
            case Keys.Up: case Keys.Down: case Keys.Left: case Keys.Right:
            case Keys.PageUp: case Keys.PageDown: case Keys.Home: case Keys.End:
            case Keys.Enter:
                return true;
        }
        return base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || RowCount == 0) return;
        int cur = Math.Max(0, _focused);
        int target = e.KeyCode switch
        {
            Keys.Up => cur - 1,
            Keys.Down => _focused < 0 ? 0 : cur + 1,
            Keys.PageUp => cur - Math.Max(1, FullyVisibleRows - 1),
            Keys.PageDown => cur + Math.Max(1, FullyVisibleRows - 1),
            Keys.Home => 0,
            Keys.End => RowCount - 1,
            _ => int.MinValue,
        };
        if (target == int.MinValue) return;
        e.Handled = true;
        SetFocusedIndex(Math.Clamp(target, 0, RowCount - 1), e.Modifiers, keyboard: true);
    }

    /// <summary>Moves the focus; derived classes extend selection semantics.</summary>
    protected virtual void SetFocusedIndex(int index, Keys modifiers, bool keyboard)
    {
        if (index < 0 || index >= RowCount) return;
        int old = _focused;
        _focused = index;
        EnsureVisible(index);
        if (old >= 0 && old < RowCount) Invalidate(RowBounds(old));
        Invalidate(RowBounds(index));
        if (old != index) OnFocusedIndexChanged(keyboard);
    }

    protected virtual void OnFocusedIndexChanged(bool keyboard) { }

    // ---- tooltips ----------------------------------------------------------------------------

    private void ShowTipIfTruncated()
    {
        var (row, ci) = _tipCell;
        if (row < 0 || ci < 0 || ci >= _visible.Count || row >= RowCount) return;
        var col = _visible[ci];
        string? text = GetCellText(row, col);
        if (string.IsNullOrEmpty(text)) return;
        int avail = TextWidthOf(row, col, WidthPx(col));
        int need = TextRenderer.MeasureText(text, FontOf(row), new Size(int.MaxValue, RowHeight), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
        if (need <= avail) return;
        var rb = RowBounds(row);
        int left = ColumnLeft(col);
        _tip.Show(text, this, Math.Max(0, left), rb.Bottom + LogicalToDeviceUnits(2), 5000);
        _tipShown = true;
    }

    protected void HideTip()
    {
        _tipTimer.Stop();
        if (_tipShown)
        {
            _tip.Hide(this);
            _tipShown = false;
        }
    }

    // ---- accessibility -----------------------------------------------------------------------

    protected override AccessibleObject CreateAccessibilityInstance() => new GridAccessibleObject(this);

    /// <summary>Accessible name of a row (default: first visible column text).</summary>
    protected virtual string GetRowAccessibleName(int row) => _visible.Count > 0 ? GetCellText(row, _visible[0]) ?? "" : "";

    protected virtual string GetRowAccessibleValue(int row)
    {
        var parts = new List<string>();
        for (int i = 1; i < _visible.Count; i++)
        {
            string? t = GetCellText(row, _visible[i]);
            if (!string.IsNullOrEmpty(t)) parts.Add(_visible[i].Header() + ": " + t);
        }
        return string.Join("; ", parts);
    }

    protected virtual AccessibleRole RowRole => AccessibleRole.ListItem;
    protected virtual AccessibleStates RowStates(int row) => AccessibleStates.None;

    internal sealed class GridAccessibleObject : ControlAccessibleObject
    {
        private readonly OwnerGridBase _grid;
        public GridAccessibleObject(OwnerGridBase grid) : base(grid) => _grid = grid;
        public override AccessibleRole Role => _grid.RowRole == AccessibleRole.OutlineItem ? AccessibleRole.Outline : AccessibleRole.Table;
        public override int GetChildCount() => _grid.RowCount;
        public override AccessibleObject? GetChild(int index) => index >= 0 && index < _grid.RowCount ? new RowAccessibleObject(_grid, this, index) : null;
        public override AccessibleObject? GetFocused() => _grid._focused >= 0 && _grid._focused < _grid.RowCount ? new RowAccessibleObject(_grid, this, _grid._focused) : null;
        public override AccessibleObject? GetSelected() => GetFocused();
        public override AccessibleObject? HitTest(int x, int y)
        {
            var pt = _grid.PointToClient(new Point(x, y));
            int row = _grid.RowAt(pt.Y);
            return row >= 0 ? new RowAccessibleObject(_grid, this, row) : base.HitTest(x, y);
        }
    }

    internal sealed class RowAccessibleObject : AccessibleObject
    {
        private readonly OwnerGridBase _grid;
        private readonly AccessibleObject _parent;
        private readonly int _row;

        public RowAccessibleObject(OwnerGridBase grid, AccessibleObject parent, int row)
        {
            _grid = grid;
            _parent = parent;
            _row = row;
        }

        public override string? Name => _row < _grid.RowCount ? _grid.GetRowAccessibleName(_row) : null;
        public override string? Value => _row < _grid.RowCount ? _grid.GetRowAccessibleValue(_row) : null;
        public override AccessibleRole Role => _grid.RowRole;
        public override AccessibleObject? Parent => _parent;

        public override AccessibleStates State
        {
            get
            {
                var s = AccessibleStates.Selectable | AccessibleStates.Focusable | _grid.RowStates(_row);
                if (_grid.IsRowSelected(_row)) s |= AccessibleStates.Selected;
                if (_row == _grid._focused) s |= AccessibleStates.Focused;
                int first = _grid._topRow, last = _grid._topRow + _grid.FullyVisibleRows;
                if (_row < first || _row > last) s |= AccessibleStates.Offscreen | AccessibleStates.Invisible;
                return s;
            }
        }

        public override Rectangle Bounds
        {
            get
            {
                if (!_grid.IsHandleCreated) return Rectangle.Empty;
                var rb = _grid.RowBounds(_row);
                return _grid.RectangleToScreen(rb);
            }
        }

        public override void Select(AccessibleSelection flags)
        {
            if ((flags & (AccessibleSelection.TakeSelection | AccessibleSelection.TakeFocus)) != 0)
                _grid.SetFocusedIndex(_row, Keys.None, keyboard: true);
        }

        public override void DoDefaultAction() => Select(AccessibleSelection.TakeFocus);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tip.Dispose();
            _tipTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
