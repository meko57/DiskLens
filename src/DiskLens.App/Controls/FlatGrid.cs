namespace DiskLens.App.Controls;

/// <summary>Flat virtual grid fed by callbacks (File Types, Largest Files). Owners sort their own row arrays.</summary>
internal sealed class FlatGrid : OwnerGridBase
{
    private int _rowCount;

    public FlatGrid()
    {
        HeaderClicked += c => SortRequested?.Invoke(c);
    }

    public override int RowCount => _rowCount;

    /// <summary>Cell text (row, column id).</summary>
    public Func<int, int, string>? CellText { get; set; }

    /// <summary>Optional custom painter (graphics, row, column id, bounds, selected); return true when handled.</summary>
    public Func<Graphics, int, int, Rectangle, bool, bool>? CustomPaint { get; set; }

    /// <summary>Optional per-row text color.</summary>
    public Func<int, Color?>? RowColor { get; set; }

    public string? EmptyMessage { get; set; }

    protected override string? EmptyText => EmptyMessage;

    public event Action<GridColumn>? SortRequested;
    /// <summary>Double-click or Enter on a row.</summary>
    public event Action<int>? RowActivated;
    /// <summary>The focused row changed (row index; -1 = none).</summary>
    public event Action<int>? FocusedRowChanged;
    /// <summary>Right-click on a row (row, screen point).</summary>
    public event Action<int, Point>? RowContextMenu;
    /// <summary>Left click on a row, also on the row that is already focused (no <see cref="FocusedRowChanged"/> then).</summary>
    public event Action<int>? RowClicked;
    /// <summary>Del (Keys.Delete), Shift+Del (Keys.Shift | Keys.Delete), Ctrl+C (Keys.C) or Alt+Enter (Keys.Enter) on the focused row.</summary>
    public event Action<Keys, int>? ShellKeyRequested;

    /// <summary>No row focused (and none drawn selected).</summary>
    public void ClearFocus()
    {
        if (FocusedIndex < 0) return;
        FocusedIndex = -1;
        Invalidate();
    }

    public void AddGridColumn(GridColumn c) => AddColumn(c);

    public void SetRowCount(int count, bool keepFocus = false)
    {
        _rowCount = Math.Max(0, count);
        if (!keepFocus) FocusedIndex = -1;
        else if (FocusedIndex >= _rowCount) FocusedIndex = _rowCount - 1;
        if (TopRow > Math.Max(0, _rowCount - FullyVisibleRows)) TopRow = 0;
        UpdateScrollBars();
        Invalidate();
    }

    public void SetSortIndicator(int columnId, bool descending)
    {
        SortColumnId = columnId;
        SortDescending = descending;
        Invalidate();
    }

    public void SelectRow(int row)
    {
        if (row < 0 || row >= _rowCount) return;
        SetFocusedIndex(row, Keys.None, keyboard: false);
    }

    protected override void PaintCell(Graphics g, int row, GridColumn col, Rectangle cell, bool selected)
    {
        if (CustomPaint != null && CustomPaint(g, row, col.Id, cell, selected)) return;
        string text = CellText?.Invoke(row, col.Id) ?? "";
        Color color = selected ? P.SelText : (RowColor?.Invoke(row) ?? P.Text);
        DrawCellText(g, text, Font, cell, color, col.RightAlign);
    }

    protected override string? GetCellText(int row, GridColumn col) => CellText?.Invoke(row, col.Id);

    protected override void OnFocusedIndexChanged(bool keyboard) => FocusedRowChanged?.Invoke(FocusedIndex);

    protected override void OnRowDoubleClick(int row, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) RowActivated?.Invoke(row);
    }

    protected override void OnRowMouseUp(int row, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right && row >= 0)
        {
            if (row != FocusedIndex) SetFocusedIndex(row, Keys.None, keyboard: false);
            RowContextMenu?.Invoke(row, PointToScreen(e.Location));
        }
    }

    protected override void OnRowMouseDown(int row, MouseEventArgs e)
    {
        if (row >= 0 && e.Button is MouseButtons.Left or MouseButtons.Right) SetFocusedIndex(row, Keys.None, keyboard: false);
        if (row >= 0 && e.Button == MouseButtons.Left) RowClicked?.Invoke(row);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Alt | Keys.Enter) && FocusedIndex >= 0 && ShellKeyRequested != null)
        {
            ShellKeyRequested(Keys.Enter, FocusedIndex);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter && !e.Alt && FocusedIndex >= 0)
        {
            RowActivated?.Invoke(FocusedIndex);
            e.Handled = true;
            return;
        }
        if (FocusedIndex >= 0 && ShellKeyRequested != null && ((e.KeyCode == Keys.Delete && e.Modifiers is Keys.None or Keys.Shift) || (e.KeyCode == Keys.C && e.Modifiers == Keys.Control)))
        {
            // Shift+Del keeps its modifier (permanent delete); Del and Ctrl+C go as the bare key code.
            ShellKeyRequested(e.KeyCode == Keys.Delete ? e.KeyData : e.KeyCode, FocusedIndex);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
