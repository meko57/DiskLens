using DiskLens.App.Controls;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.Core.Format;
using DiskLens.Core.Model;
using DiskLens.Core.Stats;

namespace DiskLens.App.Views;

/// <summary>One row of the File Types view.</summary>
internal readonly record struct ExtensionRow(ushort ExtId, string Extension, long Size, long Alloc, long Count);

/// <summary>
/// "Dosya Türleri": per-extension totals below the treemap root (Core <see cref="ExtensionStats"/>). Clicking a row
/// raises <see cref="ExtensionHighlightRequested"/> so the treemap (in its own pane) can highlight that extension.
/// </summary>
internal sealed class ExtensionStatsView : StatsViewBase
{
    private const int ColSwatch = 0, ColExt = 1, ColType = 2, ColSize = 3, ColAlloc = 4, ColPercent = 5, ColFiles = 6;

    private static readonly Color NeutralSwatch = Color.FromArgb(0x9A, 0x9A, 0x9A);

    private readonly ViewOptions _view;
    private readonly IconCache _icons;
    private ExtensionRow[] _rows = [];
    private long _totalSize, _totalAlloc, _totalCount;
    private int _sortCol = ColSize;
    private bool _sortDesc = true;
    private bool _suppressHighlight;
    /// <summary>The highlight last announced through <see cref="SyncHighlight"/> (-1 = none): rows computed later select it.</summary>
    private int _syncedExt = -1;

    public ExtensionStatsView(ViewOptions view, IconCache icons)
    {
        _view = view;
        _icons = icons;
        _icons.Resolved += Grid.Invalidate;
        Grid.AccessibleName = Loc.T(S.TabFileTypes);
        Grid.AddGridColumn(new GridColumn { Id = ColSwatch, Key = "Swatch", Header = () => "", DefaultWidth = 26, Sortable = false, CanHide = false });
        Grid.AddGridColumn(new GridColumn { Id = ColExt, Key = "Ext", Header = () => Loc.T(S.ColExtension), DefaultWidth = 90, CanHide = false });
        Grid.AddGridColumn(new GridColumn { Id = ColType, Key = "Type", Header = () => Loc.T(S.ColType), DefaultWidth = 170 });
        Grid.AddGridColumn(new GridColumn { Id = ColSize, Key = "Size", Header = () => Loc.T(S.ColSize), DefaultWidth = 90, RightAlign = true });
        Grid.AddGridColumn(new GridColumn { Id = ColAlloc, Key = "Alloc", Header = () => Loc.T(S.ColAllocated), DefaultWidth = 90, RightAlign = true });
        Grid.AddGridColumn(new GridColumn { Id = ColPercent, Key = "Percent", Header = () => Loc.T(S.ColPercent), DefaultWidth = 64, RightAlign = true });
        Grid.AddGridColumn(new GridColumn { Id = ColFiles, Key = "Files", Header = () => Loc.T(S.ColFiles), DefaultWidth = 80, RightAlign = true });
        Grid.SetSortIndicator(_sortCol, _sortDesc);
        Grid.CellText = CellText;
        Grid.CustomPaint = PaintSwatch;
        Grid.SortRequested += c => SortBy(c.Id, c.Id == _sortCol ? !_sortDesc : c.Id is not (ColExt or ColType));
        Grid.FocusedRowChanged += r =>
        {
            if (_suppressHighlight) return;
            ExtensionHighlightRequested?.Invoke(r >= 0 && r < _rows.Length ? _rows[r].ExtId : -1);
        };
        // A click on the row that is already focused changes no focus: ask again, so a highlight cleared in the
        // treemap (Esc, legend) comes back (the service ignores a request for the extension already highlighted).
        Grid.RowClicked += r =>
        {
            if (_suppressHighlight || r < 0 || r >= _rows.Length) return;
            ExtensionHighlightRequested?.Invoke(_rows[r].ExtId);
        };
        Grid.EmptyMessage = Loc.T(S.ViewsEmpty);
    }

    /// <summary>
    /// The highlight changed elsewhere (treemap Esc, legend click, a new store): the focused row follows it, the row of
    /// <paramref name="extId"/> or none for -1 (or an extension this view does not list). Raises no request.
    /// </summary>
    public void SyncHighlight(int extId)
    {
        _syncedExt = extId;
        int focused = Grid.FocusedIndex;
        int current = focused >= 0 && focused < _rows.Length ? _rows[focused].ExtId : -1;
        if (current == extId) return;
        int idx = extId < 0 ? -1 : Array.FindIndex(_rows, r => r.ExtId == extId);
        _suppressHighlight = true;
        try
        {
            if (idx >= 0) Grid.SelectRow(idx);
            else Grid.ClearFocus();
        }
        finally
        {
            _suppressHighlight = false;
        }
    }

    /// <summary>Extension id to highlight in the treemap (-1 = clear).</summary>
    public event Action<int>? ExtensionHighlightRequested;

    public IReadOnlyList<ExtensionRow> Rows => _rows;

    /// <summary>
    /// Swatch color per extension id: the treemap's <c>ColorMap</c>, so the swatches always match the tiles (and the
    /// legend). Null = neutral gray.
    /// </summary>
    public Func<ushort, Color>? SwatchColor { get; set; }

    /// <summary>The treemap's colors changed: repaint the swatch column.</summary>
    public void InvalidateSwatches() => Grid.Invalidate();

    /// <summary>The share shown in the "%" column, by the view mode (Size / Allocated / file count; Percent uses Size).</summary>
    internal double ShareOf(in ExtensionRow r) => _view.Mode switch
    {
        Settings.ViewMode.Allocated => _totalAlloc > 0 ? r.Alloc / (double)_totalAlloc : 0,
        Settings.ViewMode.FileCount => _totalCount > 0 ? r.Count / (double)_totalCount : 0,
        _ => _totalSize > 0 ? r.Size / (double)_totalSize : 0,
    };

    protected override object Compute(NodeStore store, uint root, object? input, CancellationToken ct)
    {
        var stats = ExtensionStatsCache.Get(store, root, ct);
        var rows = new ExtensionRow[stats.Length];
        for (int i = 0; i < stats.Length; i++)
        {
            var s = stats[i];
            rows[i] = new ExtensionRow(s.ExtId, store.Extensions.GetName(s.ExtId), s.Size, s.Alloc, s.Count);
        }
        return rows;
    }

    protected override void Apply(object result)
    {
        // Recomputes happen every few seconds during a scan: keep the user's row (by extension), not its index.
        int focused = Grid.FocusedIndex;
        // Otherwise the highlighted extension (set from the legend before these rows existed, or kept across a
        // recompute that started without a focused row).
        int keepExt = SameStoreAsPrevious && focused >= 0 && focused < _rows.Length ? _rows[focused].ExtId : _syncedExt;
        _rows = (ExtensionRow[])result;
        _totalSize = _totalAlloc = _totalCount = 0;
        foreach (var r in _rows)
        {
            _totalSize += r.Size;
            _totalAlloc += r.Alloc;
            _totalCount += r.Count;
        }
        Sort();
        _suppressHighlight = true;
        Grid.SetRowCount(_rows.Length);
        if (keepExt >= 0)
        {
            int idx = Array.FindIndex(_rows, r => r.ExtId == keepExt);
            if (idx >= 0) Grid.SelectRow(idx);
        }
        _suppressHighlight = false;
        Grid.EmptyMessage = Loc.T(S.ViewsEmpty);
    }

    protected override void Clear()
    {
        _rows = [];
        _totalSize = _totalAlloc = _totalCount = 0;
        Grid.SetRowCount(0);
    }

    protected override void OnComputingChanged()
    {
        Grid.EmptyMessage = Computing && _rows.Length == 0 ? Loc.T(S.ViewsComputing) : Loc.T(S.ViewsEmpty);
        Grid.Invalidate();
    }

    public override void ApplyStrings()
    {
        Grid.EmptyMessage = Loc.T(S.ViewsEmpty);
        Grid.AccessibleName = Loc.T(S.TabFileTypes);
        base.ApplyStrings();
    }

    private void SortBy(int col, bool desc)
    {
        int focused = Grid.FocusedIndex;
        int keepExt = focused >= 0 && focused < _rows.Length ? _rows[focused].ExtId : -1;
        _sortCol = col;
        _sortDesc = desc;
        Grid.SetSortIndicator(col, desc);
        Sort();
        if (keepExt >= 0)
        {
            // The focus follows its extension, so the focused row and the treemap highlight keep matching.
            _suppressHighlight = true;
            Grid.SelectRow(Array.FindIndex(_rows, r => r.ExtId == keepExt));
            _suppressHighlight = false;
        }
        Grid.Invalidate();
    }

    private void Sort()
    {
        Comparison<ExtensionRow> cmp = _sortCol switch
        {
            ColExt => (a, b) => string.CompareOrdinal(a.Extension, b.Extension),
            ColType => (a, b) => string.Compare(_icons.GetTypeName(a.Extension), _icons.GetTypeName(b.Extension), StringComparison.OrdinalIgnoreCase),
            ColAlloc => (a, b) => a.Alloc.CompareTo(b.Alloc),
            ColFiles => (a, b) => a.Count.CompareTo(b.Count),
            _ => (a, b) => a.Size.CompareTo(b.Size),
        };
        bool desc = _sortDesc;
        Array.Sort(_rows, (a, b) =>
        {
            int c = cmp(a, b);
            if (desc) c = -c;
            return c != 0 ? c : a.ExtId.CompareTo(b.ExtId);
        });
    }

    private string CellText(int row, int col)
    {
        if (row >= _rows.Length) return "";
        var r = _rows[row];
        var c = Loc.Culture;
        return col switch
        {
            ColExt => r.Extension.Length == 0 ? Loc.T(S.NoExtension) : "." + r.Extension,
            ColType => _icons.GetTypeName(r.Extension),
            ColSize => SizeFormatter.Format(r.Size, _view.Unit, _view.Decimals, c),
            ColAlloc => SizeFormatter.Format(r.Alloc, _view.Unit, _view.Decimals, c),
            ColPercent => SizeFormatter.FormatPercent(ShareOf(in r), c),
            ColFiles => SizeFormatter.FormatCount(r.Count, c),
            _ => "",
        };
    }

    private bool PaintSwatch(Graphics g, int row, int col, Rectangle cell, bool selected)
    {
        if (col != ColSwatch || row >= _rows.Length) return false;
        int s = Math.Min(cell.Height, cell.Width) - LogicalToDeviceUnits(10);
        var r = new Rectangle(cell.X + (cell.Width - s) / 2, cell.Y + (cell.Height - s) / 2, s, s);
        using var b = new SolidBrush(SwatchColor?.Invoke(_rows[row].ExtId) ?? NeutralSwatch);
        g.FillRectangle(b, r);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _icons.Resolved -= Grid.Invalidate;
        base.Dispose(disposing);
    }
}
