using DiskLens.App.Controls;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.Core.Format;
using DiskLens.Core.Model;
using DiskLens.Core.Stats;

namespace DiskLens.App.Views;

/// <summary>One row of the Largest Files view (materialized off the UI thread).</summary>
internal readonly record struct TopFileRow(uint Node, string Name, long Size, long Alloc, long MTime, string Folder);

/// <summary>"En Büyük Dosyalar": the N largest files below the treemap root (Core <see cref="TopFiles"/>).</summary>
internal sealed class TopFilesView : StatsViewBase
{
    private const int ColName = 0, ColSize = 1, ColAlloc = 2, ColModified = 3, ColPath = 4;

    private readonly ViewOptions _view;
    private TopFileRow[] _rows = [];
    private int _sortCol = ColSize;
    private bool _sortDesc = true;

    public TopFilesView(ViewOptions view)
    {
        _view = view;
        Grid.AccessibleName = Loc.T(S.TabTopFiles);
        Grid.AddGridColumn(new GridColumn { Id = ColName, Key = "Name", Header = () => Loc.T(S.ColName), DefaultWidth = 220, CanHide = false });
        Grid.AddGridColumn(new GridColumn { Id = ColSize, Key = "Size", Header = () => Loc.T(S.ColSize), DefaultWidth = 90, RightAlign = true });
        Grid.AddGridColumn(new GridColumn { Id = ColAlloc, Key = "Alloc", Header = () => Loc.T(S.ColAllocated), DefaultWidth = 90, RightAlign = true });
        Grid.AddGridColumn(new GridColumn { Id = ColModified, Key = "Modified", Header = () => Loc.T(S.ColModified), DefaultWidth = 130 });
        Grid.AddGridColumn(new GridColumn { Id = ColPath, Key = "Path", Header = () => Loc.T(S.ColPath), DefaultWidth = 360 });
        Grid.SetSortIndicator(_sortCol, _sortDesc);
        Grid.CellText = CellText;
        Grid.SortRequested += c => SortBy(c.Id, c.Id == _sortCol ? !_sortDesc : c.Id is ColSize or ColAlloc or ColModified);
        Grid.RowActivated += r => { if (r >= 0 && r < _rows.Length) RevealRequested?.Invoke(_rows[r].Node); };
        Grid.RowContextMenu += (r, pt) => { if (r >= 0 && r < _rows.Length) ContextMenuRequested?.Invoke(pt, _rows[r].Node); };
        Grid.ShellKeyRequested += (key, r) => { if (r >= 0 && r < _rows.Length) ShellKeyRequested?.Invoke(key, _rows[r].Node); };
        Grid.EmptyMessage = Loc.T(S.ViewsEmpty);
    }

    /// <summary>Number of files to list (setting TopN).</summary>
    public int TopN { get; set; } = 1000;

    /// <summary>Double-click / Enter: reveal the file in the tree.</summary>
    public event Action<uint>? RevealRequested;

    public event Action<Point, uint>? ContextMenuRequested;

    /// <summary>Del / Ctrl+C / Alt+Enter on the focused file (the same keys the shared context menu shows).</summary>
    public event Action<Keys, uint>? ShellKeyRequested;

    public IReadOnlyList<TopFileRow> Rows => _rows;

    private sealed record Input(int N, bool ByAllocated);

    protected override object? CaptureInput() => new Input(TopN, _view.Mode == ViewMode.Allocated);

    protected override object Compute(NodeStore store, uint root, object? input, CancellationToken ct)
    {
        var i = (Input)input!;
        uint[] nodes = TopFiles.Compute(store, root, i.N, i.ByAllocated, ct);
        var rows = new TopFileRow[nodes.Length];
        for (int k = 0; k < nodes.Length; k++)
        {
            ct.ThrowIfCancellationRequested();
            uint n = nodes[k];
            uint parent = store.Parent[n];
            rows[k] = new TopFileRow(n, store.GetNameString(n), store.Size[n], store.Alloc[n], store.MTime[n],
                parent == NodeStore.None ? "" : PathBuilder.GetFullPath(store, parent));
        }
        return rows;
    }

    protected override void Apply(object result)
    {
        // Keep the focused file (by node) across the periodic recomputes during a scan.
        int focused = Grid.FocusedIndex;
        uint keep = SameStoreAsPrevious && focused >= 0 && focused < _rows.Length ? _rows[focused].Node : NodeStore.None;
        _rows = (TopFileRow[])result;
        Sort();
        Grid.SetRowCount(_rows.Length);
        if (keep != NodeStore.None)
        {
            int idx = Array.FindIndex(_rows, r => r.Node == keep);
            if (idx >= 0) Grid.SelectRow(idx);
        }
        Grid.EmptyMessage = Loc.T(S.ViewsEmpty);
    }

    protected override void Clear()
    {
        _rows = [];
        Grid.SetRowCount(0);
    }

    protected override void OnComputingChanged()
    {
        Grid.EmptyMessage = Computing && _rows.Length == 0 ? Loc.T(S.ViewsComputing) : Loc.T(S.ViewsEmpty);
        Grid.Invalidate();
    }

    public override void ApplyStrings()
    {
        Grid.EmptyMessage = Computing && _rows.Length == 0 ? Loc.T(S.ViewsComputing) : Loc.T(S.ViewsEmpty);
        Grid.AccessibleName = Loc.T(S.TabTopFiles);
        base.ApplyStrings();
    }

    private void SortBy(int col, bool desc)
    {
        _sortCol = col;
        _sortDesc = desc;
        Grid.SetSortIndicator(col, desc);
        Sort();
        Grid.Invalidate();
    }

    private void Sort()
    {
        Comparison<TopFileRow> cmp = _sortCol switch
        {
            ColName => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
            ColAlloc => (a, b) => a.Alloc.CompareTo(b.Alloc),
            ColModified => (a, b) => a.MTime.CompareTo(b.MTime),
            ColPath => (a, b) => string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase),
            _ => (a, b) => a.Size.CompareTo(b.Size),
        };
        bool desc = _sortDesc;
        Array.Sort(_rows, (a, b) =>
        {
            int c = cmp(a, b);
            if (desc) c = -c;
            return c != 0 ? c : a.Node.CompareTo(b.Node);
        });
    }

    private string CellText(int row, int col)
    {
        if (row >= _rows.Length) return "";
        var r = _rows[row];
        var c = Loc.Culture;
        return col switch
        {
            ColName => r.Name,
            ColSize => SizeFormatter.Format(r.Size, _view.Unit, _view.Decimals, c),
            ColAlloc => SizeFormatter.Format(r.Alloc, _view.Unit, _view.Decimals, c),
            ColModified => FileTimeFormatter.Format(r.MTime, c),
            ColPath => r.Folder,
            _ => "",
        };
    }
}
