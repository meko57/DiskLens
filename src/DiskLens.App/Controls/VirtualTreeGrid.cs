using System.Drawing.Drawing2D;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Theming;
using DiskLens.Core.Format;
using DiskLens.Core.Model;

namespace DiskLens.App.Controls;

/// <summary>
/// The tree/list of the scanned store, owner-drawn over a <see cref="RowList"/>.
/// Painting snapshots the visible rows under <c>TryEnterReadLock(0)</c>; when the lock is busy (finalize swap,
/// live batch) the last snapshot is painted and a retry is scheduled, so the UI thread never blocks.
/// </summary>
internal sealed class VirtualTreeGrid : OwnerGridBase
{
    /// <summary>"Expand all" asks for confirmation above this many rows.</summary>
    public const int AllRowsWarningThreshold = 2_000_000;
    /// <summary>Expansions above this many rows are built on a background thread.</summary>
    public const int SyncExpandMaxRows = 150_000;
    /// <summary>The 1 Hz re-sort during a scan is skipped above this many rows (applied at completion instead).</summary>
    public const int ResortDuringScanMaxRows = 200_000;

    private readonly RowList _rows = new();
    private readonly ViewOptions _view;
    private readonly IconCache _icons;
    private readonly HashSet<uint> _selected = [];
    private readonly Dictionary<uint, TreeRowData> _snapshot = [];
    private readonly List<Action> _deferred = [];
    private readonly System.Windows.Forms.Timer _retryTimer = new() { Interval = 16 };
    private StoreLease? _lease;
    private NodeStore? _store;
    private uint _focusedKey = NodeStore.None;
    private uint _anchorKey = NodeStore.None;
    private Font? _bold, _italic, _boldItalic, _glyphFont;
    private string _typeAhead = "";
    private long _typeAheadAt;
    private bool _suppressEvents;
    private bool _lockMissed;
    private CancellationTokenSource? _bgCts;

    public VirtualTreeGrid(ViewOptions view, IconCache icons)
    {
        _view = view;
        _icons = icons;
        AccessibleName = Loc.T(S.AccTree);
        _retryTimer.Tick += (_, _) => RunDeferred();
        _icons.Resolved += Invalidate;
        AddColumn(new GridColumn { Id = (int)TreeColumn.Name, Key = "Name", Header = () => Loc.T(S.ColName), DefaultWidth = 300, CanHide = false });
        AddColumn(new GridColumn { Id = (int)TreeColumn.Size, Key = "Size", Header = () => Loc.T(S.ColSize), DefaultWidth = 90, RightAlign = true });
        AddColumn(new GridColumn { Id = (int)TreeColumn.Allocated, Key = "Allocated", Header = () => Loc.T(S.ColAllocated), DefaultWidth = 90, RightAlign = true });
        AddColumn(new GridColumn { Id = (int)TreeColumn.PercentParent, Key = "PercentParent", Header = () => Loc.T(S.ColPercentParent), DefaultWidth = 110, RightAlign = true });
        AddColumn(new GridColumn { Id = (int)TreeColumn.Files, Key = "Files", Header = () => Loc.T(S.ColFiles), DefaultWidth = 80, RightAlign = true });
        AddColumn(new GridColumn { Id = (int)TreeColumn.Folders, Key = "Folders", Header = () => Loc.T(S.ColFolders), DefaultWidth = 72, RightAlign = true });
        AddColumn(new GridColumn { Id = (int)TreeColumn.LastModified, Key = "LastModified", Header = () => Loc.T(S.ColLastModified), DefaultWidth = 130 });
        AddColumn(new GridColumn { Id = (int)TreeColumn.Attributes, Key = "Attributes", Header = () => Loc.T(S.ColAttributes), DefaultWidth = 80, DefaultVisible = false, Visible = false });
        AddColumn(new GridColumn { Id = (int)TreeColumn.Extension, Key = "Extension", Header = () => Loc.T(S.ColExtension), DefaultWidth = 70, DefaultVisible = false, Visible = false });
        AddColumn(new GridColumn { Id = (int)TreeColumn.LinkCount, Key = "LinkCount", Header = () => Loc.T(S.ColLinkCount), DefaultWidth = 70, RightAlign = true, DefaultVisible = false, Visible = false });
        AddColumn(new GridColumn { Id = (int)TreeColumn.FullPath, Key = "FullPath", Header = () => Loc.T(S.ColFullPath), DefaultWidth = 320, DefaultVisible = false, Visible = false });
        HeaderClicked += OnHeaderClicked;
        SortColumnId = (int)TreeColumn.Size;
        SortDescending = true;
    }

    // ---- events ------------------------------------------------------------------------------

    /// <summary>The focused row changed (node; pseudo rows report their directory; bool = via keyboard).</summary>
    public event Action<uint, bool>? FocusedNodeChanged;
    /// <summary>Enter: drill the treemap into the focused node.</summary>
    public event Action<uint>? DrillRequested;
    public event Action? RefreshRequested;
    /// <summary>Right-click / Apps key: screen location + selected nodes.</summary>
    public event Action<Point, IReadOnlyList<uint>>? ContextMenuRequested;
    /// <summary>Ctrl+C (Keys.C), Del (Keys.Delete), Shift+Del (Keys.Shift | Keys.Delete), Alt+Enter (Keys.Enter) on the selection.</summary>
    public event Action<Keys, IReadOnlyList<uint>>? ShellKeyRequested;
    public event Action? SortChanged;
    /// <summary>A background expansion started (true) or finished (false).</summary>
    public event Action<bool>? BusyChanged;
    /// <summary>Asked before applying a background build with more than <see cref="AllRowsWarningThreshold"/> rows.</summary>
    public Func<int, bool>? ConfirmLargeExpansion { get; set; }

    // ---- state -------------------------------------------------------------------------------

    public RowList Rows => _rows;
    public NodeStore? Store => _store;
    public override int RowCount => _rows.Count;
    public uint FocusedKey => _focusedKey;
    public uint FocusedNode => _focusedKey == NodeStore.None ? NodeStore.None : _rows.NodeOf(_focusedKey);
    public bool IsScanActive { get; set; }

    public TreeSort Sort => _rows.Sort;

    /// <summary>Selected nodes ("[N files]" rows are skipped: they are not shell items).</summary>
    public IReadOnlyList<uint> SelectedNodes
    {
        get
        {
            var list = new List<uint>(_selected.Count);
            foreach (uint k in _selected)
                if (!RowList.IsPseudo(k)) list.Add(k);
            if (list.Count == 0 && _focusedKey != NodeStore.None && !RowList.IsPseudo(_focusedKey)) list.Add(_focusedKey);
            return list;
        }
    }

    protected override string? EmptyText => null;

    public static MetricKind MetricFor(ViewMode mode) => mode switch
    {
        ViewMode.Allocated => MetricKind.Allocated,
        ViewMode.FileCount => MetricKind.Files,
        _ => MetricKind.Size,
    };

    /// <summary>Attaches a new store (or detaches with null). The root row is shown expanded and focused.</summary>
    public void SetStore(StoreLease? lease)
    {
        _bgCts?.Cancel();
        _lease = lease;
        _store = lease?.Store;
        _snapshot.Clear();
        _selected.Clear();
        _deferred.Clear();
        _focusedKey = _anchorKey = NodeStore.None;
        _rows.Reset(null, NodeStore.None);
        _rows.FilesInTree = _view.FilesInTree;
        _rows.PercentMetric = MetricFor(_view.Mode);
        TopRow = 0;
        var store = _store;
        if (store != null)
        {
            TryRun(() =>
            {
                if (!ReferenceEquals(store, _store)) return;
                _rows.Reset(store, store.ScanRoot);
                if (_rows.Count > 0) SelectRowInternal(0, raise: false);
                AfterRowsChanged();
            });
        }
        AfterRowsChanged();
    }

    public void SetSort(TreeColumn column, bool descending)
    {
        SortColumnId = (int)column;
        SortDescending = descending;
        _rows.Sort = new TreeSort(column, descending);
        RebuildPreservingView();
        SortChanged?.Invoke();
    }

    private void OnHeaderClicked(GridColumn col)
    {
        var c = (TreeColumn)col.Id;
        bool desc = c == _rows.Sort.Column ? !_rows.Sort.Descending : TreeSort.DefaultDescending(c);
        SetSort(c, desc);
    }

    /// <summary>Applies view-option changes (files in tree, mode metric) or just repaints for formatting changes.</summary>
    public void OnViewOptionsChanged(bool formattingOnly)
    {
        if (formattingOnly) { Invalidate(); return; }
        bool changed = _rows.FilesInTree != _view.FilesInTree || _rows.PercentMetric != MetricFor(_view.Mode);
        _rows.FilesInTree = _view.FilesInTree;
        _rows.PercentMetric = MetricFor(_view.Mode);
        if (changed) RebuildPreservingView();
        else Invalidate();
    }

    /// <summary>Re-reads rows from the store; with <paramref name="resort"/> the sort cache is dropped (1 Hz during scans).</summary>
    public void RefreshRows(bool resort)
    {
        if (_store == null) return;
        if (resort)
        {
            if (IsScanActive && _rows.Count > ResortDuringScanMaxRows) { Invalidate(); return; }
            _rows.Epoch++;
        }
        RebuildPreservingView();
    }

    private void RebuildPreservingView()
    {
        TryRun(() =>
        {
            // Anchor: the focused row if it is on screen (kept at the same offset), otherwise the top row.
            int f = FocusedIndex;
            bool focusVisible = f >= TopRow && f < TopRow + FullyVisibleRows && f < _rows.Count;
            uint anchor = focusVisible ? _rows.KeyAt(f) : (TopRow < _rows.Count ? _rows.KeyAt(TopRow) : NodeStore.None);
            int offset = focusVisible ? f - TopRow : 0;
            _rows.Rebuild();
            int idx = anchor != NodeStore.None ? _rows.IndexOf(anchor) : -1;
            if (idx >= 0) SetTopRowSilently(idx - offset);
            AfterRowsChanged();
        });
    }

    private void SetTopRowSilently(int top)
    {
        UpdateScrollBars();
        TopRow = top;
    }

    private void AfterRowsChanged()
    {
        if (_focusedKey != NodeStore.None)
        {
            int idx = _rows.IndexOf(_focusedKey);
            if (idx < 0 && _rows.Count > 0)
            {
                // The focused node disappeared (deleted / collapsed away): fall back to the nearest row.
                idx = Math.Clamp(FocusedIndex, 0, _rows.Count - 1);
                _focusedKey = _rows.KeyAt(idx);
                _selected.Clear();
                _selected.Add(_focusedKey);
            }
            FocusedIndex = idx;
        }
        else FocusedIndex = _rows.Count > 0 ? Math.Min(FocusedIndex, _rows.Count - 1) : -1;
        UpdateScrollBars();
        Invalidate();
    }

    // ---- store access ------------------------------------------------------------------------

    /// <summary>Runs <paramref name="action"/> under the read lock now, or as soon as the lock is free (never blocks).</summary>
    private void TryRun(Action action)
    {
        var store = _store;
        if (store == null) return;
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired)
        {
            _deferred.Add(action);
            _retryTimer.Start();
            return;
        }
        action();
    }

    private void RunDeferred()
    {
        var store = _store;
        if (store == null) { _deferred.Clear(); _retryTimer.Stop(); return; }
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired) return; // try again on the next tick
        _retryTimer.Stop();
        var work = _deferred.ToArray();
        _deferred.Clear();
        foreach (var a in work) a();
        if (_lockMissed) { _lockMissed = false; Invalidate(); }
    }

    // ---- expand / collapse -------------------------------------------------------------------

    public void ExpandRow(int row)
    {
        if (row < 0 || row >= _rows.Count) return;
        TryRun(() =>
        {
            if (row >= _rows.Count) return;
            uint key = _rows.KeyAt(row);
            if (RowList.IsPseudo(key) && _rows.GetPseudoInfo(RowList.DirOfPseudo(key)).FileCount > SyncExpandMaxRows)
            {
                // Sorting a huge "[N files]" group happens off the UI thread; the sorted block is then seeded.
                uint[] sorted = [];
                long version = 0, epoch = 0;
                RunBackgroundBuild(clone =>
                {
                    sorted = clone.GetDisplayChildren(key);
                    (version, epoch) = (clone.CacheVersion, clone.Epoch);
                    return true;
                }, apply: _ =>
                {
                    _rows.Seed(key, sorted, version, epoch);
                    int r = _rows.IndexOf(key);
                    if (r >= 0) _rows.Expand(r);
                });
                return;
            }
            _rows.Expand(row);
            AfterRowsChanged();
        });
    }

    public void CollapseRow(int row)
    {
        if (row < 0 || row >= _rows.Count) return;
        _rows.Collapse(row); // no store access
        AfterRowsChanged();
    }

    public void ToggleRow(int row)
    {
        if (row < 0 || row >= _rows.Count) return;
        if (_rows.IsExpanded(_rows.KeyAt(row))) CollapseRow(row);
        else ExpandRow(row);
    }

    /// <summary>'*': every folder below the row.</summary>
    public void ExpandSubtree(int row)
    {
        if (row < 0 || row >= _rows.Count) return;
        TryRun(() =>
        {
            if (_rows.ExpandSubtree(row, SyncExpandMaxRows)) { AfterRowsChanged(); return; }
            uint key = _rows.KeyAt(row);
            var expanded = new HashSet<uint>(_rows.Expanded);
            RunBackgroundBuild(clone =>
            {
                CopyExpanded(clone, expanded);
                int r = clone.IndexOf(key);
                return r < 0 || clone.ExpandSubtree(r, int.MaxValue);
            }, apply: AdoptLarge);
        });
    }

    /// <summary>Toolbar "Expand": level 1–6, or <see cref="int.MaxValue"/> for all.</summary>
    public void ExpandToLevel(int level)
    {
        if (_store == null) return;
        TryRun(() =>
        {
            if (level != int.MaxValue && _rows.ExpandToLevel(level, SyncExpandMaxRows)) { AfterRowsChanged(); return; }
            RunBackgroundBuild(clone => clone.ExpandToLevel(level), apply: AdoptLarge);
        });
    }

    /// <summary>Adopts a background-built row list, asking first above <see cref="AllRowsWarningThreshold"/> rows.</summary>
    private void AdoptLarge(RowList clone)
    {
        if (clone.Count > AllRowsWarningThreshold && ConfirmLargeExpansion != null && !ConfirmLargeExpansion(clone.Count)) return;
        uint top = TopRow < _rows.Count ? _rows.KeyAt(TopRow) : NodeStore.None;
        _rows.Adopt(clone);
        AfterRowsChanged();
        int idx = top != NodeStore.None ? _rows.IndexOf(top) : -1;
        if (idx >= 0) SetTopRowSilently(idx);
    }

    private static void CopyExpanded(RowList target, HashSet<uint> expanded)
    {
        // Rebuild the clone with the same expanded set by expanding from the root downwards.
        target.Reset(target.Store, target.Root);
        for (int i = 0; i < target.Count; i++)
        {
            uint k = target.KeyAt(i);
            if (expanded.Contains(k) && !target.IsExpanded(k)) target.Expand(i);
        }
    }

    /// <summary>
    /// Builds rows on a background thread (blocking read lock is fine there) and adopts them on the UI thread.
    /// </summary>
    private void RunBackgroundBuild(Func<RowList, bool> build, Action<RowList> apply)
    {
        var lease = _lease;
        var store = _store;
        if (lease == null || store == null || !lease.TryAddRef()) return;
        _bgCts?.Cancel();
        var cts = new CancellationTokenSource();
        _bgCts = cts;
        var clone = _rows.CloneConfiguration();
        BusyChanged?.Invoke(true);
        Task.Run(() =>
        {
            bool ok = false;
            try
            {
                if (store.Lock.TryEnterReadLock(TimeSpan.FromSeconds(30)))
                {
                    try { ok = build(clone); }
                    finally { store.Lock.ExitReadLock(); }
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InsufficientMemoryException or OutOfMemoryException)
            {
                ok = false;
            }
            finally
            {
                lease.Release();
            }
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (ReferenceEquals(cts, _bgCts)) BusyChanged?.Invoke(false); // a superseded job does not end "busy"
                    if (!ok || cts.IsCancellationRequested || !ReferenceEquals(store, _store)) return;
                    TryRun(() => { apply(clone); AfterRowsChanged(); });
                });
            }
            catch (InvalidOperationException) { } // handle destroyed meanwhile (window closing)
        });
    }

    // ---- selection ---------------------------------------------------------------------------

    /// <summary>Reveals and selects <paramref name="node"/> without raising <see cref="FocusedNodeChanged"/>.</summary>
    public void RevealNode(uint node)
    {
        if (_store == null || node == NodeStore.None) return;
        TryRun(() =>
        {
            int row = _rows.Reveal(node);
            if (row < 0) return;
            SelectRowInternal(row, raise: false);
            AfterRowsChanged();
            if (row < TopRow || row >= TopRow + FullyVisibleRows) SetTopRowSilently(row - FullyVisibleRows / 3);
        });
    }

    private void SelectRowInternal(int row, bool raise)
    {
        uint key = _rows.KeyAt(row);
        _selected.Clear();
        _selected.Add(key);
        _anchorKey = key;
        _focusedKey = key;
        bool old = _suppressEvents;
        _suppressEvents = !raise;
        base.SetFocusedIndex(row, Keys.None, keyboard: false);
        _suppressEvents = old;
        FocusedIndex = row;
        Invalidate();
    }

    protected override bool IsRowSelected(int row) => row >= 0 && row < _rows.Count && _selected.Contains(_rows.KeyAt(row));

    protected override void SetFocusedIndex(int index, Keys modifiers, bool keyboard)
    {
        if (index < 0 || index >= _rows.Count) return;
        uint key = _rows.KeyAt(index);
        if ((modifiers & Keys.Shift) != 0 && _anchorKey != NodeStore.None && _rows.IndexOf(_anchorKey) is int a && a >= 0)
        {
            _selected.Clear();
            int lo = Math.Min(a, index), hi = Math.Max(a, index);
            for (int i = lo; i <= hi; i++) _selected.Add(_rows.KeyAt(i));
        }
        else if ((modifiers & Keys.Control) != 0)
        {
            if (!keyboard)
            {
                if (!_selected.Remove(key)) _selected.Add(key);
                _anchorKey = key;
            }
        }
        else
        {
            _selected.Clear();
            _selected.Add(key);
            _anchorKey = key;
        }
        bool changed = key != _focusedKey;
        _focusedKey = key;
        base.SetFocusedIndex(index, modifiers, keyboard);
        Invalidate();
        if (changed && FocusedIndex == index) RaiseFocused(keyboard);
    }

    protected override void OnFocusedIndexChanged(bool keyboard) { }

    private void RaiseFocused(bool keyboard)
    {
        if (_suppressEvents) return;
        FocusedNodeChanged?.Invoke(_rows.NodeOf(_focusedKey), keyboard);
    }

    // ---- mouse -------------------------------------------------------------------------------

    private bool IsOnExpander(int row, int x)
    {
        var nameCol = Columns[(int)TreeColumn.Name];
        if (!nameCol.Visible) return false;
        int left = ColumnLeft(nameCol);
        int indent = LogicalToDeviceUnits(16);
        int expLeft = left + CellPadding / 2 + _rows.DepthAt(row) * indent;
        return x >= expLeft && x < expLeft + indent;
    }

    protected override void OnRowMouseDown(int row, MouseEventArgs e)
    {
        if (row < 0) return;
        if (e.Button == MouseButtons.Left)
        {
            if (IsOnExpander(row, e.X)) { ToggleRow(row); return; }
            SetFocusedIndex(row, ModifierKeys, keyboard: false);
        }
        else if (e.Button == MouseButtons.Right && !IsRowSelected(row))
        {
            SetFocusedIndex(row, Keys.None, keyboard: false);
        }
    }

    protected override void OnRowMouseUp(int row, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right && row >= 0) ContextMenuRequested?.Invoke(PointToScreen(e.Location), SelectedNodes);
    }

    protected override void OnRowDoubleClick(int row, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && !IsOnExpander(row, e.X)) ToggleRow(row);
    }

    // ---- keyboard ----------------------------------------------------------------------------

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Alt | Keys.Enter)) { ShellKeyRequested?.Invoke(Keys.Enter, SelectedNodes); return true; }
        if (keyData == (Keys.Shift | Keys.F10) || keyData == Keys.Apps) { ShowContextMenuAtFocus(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void ShowContextMenuAtFocus()
    {
        int f = FocusedIndex;
        if (f < 0) return;
        var rb = RowBounds(f);
        ContextMenuRequested?.Invoke(PointToScreen(new Point(rb.X + LogicalToDeviceUnits(40), rb.Bottom)), SelectedNodes);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        int f = FocusedIndex;
        switch (e.KeyCode)
        {
            case Keys.Left when f >= 0 && !e.Control:
                if (_rows.IsExpanded(_rows.KeyAt(f))) CollapseRow(f);
                else
                {
                    int depth = _rows.DepthAt(f);
                    for (int i = f - 1; i >= 0; i--)
                        if (_rows.DepthAt(i) < depth) { SetFocusedIndex(i, Keys.None, keyboard: true); break; }
                }
                e.Handled = true;
                return;
            case Keys.Right when f >= 0 && !e.Control:
                if (!_rows.IsExpanded(_rows.KeyAt(f))) ExpandRow(f);
                else if (f + 1 < _rows.Count && _rows.DepthAt(f + 1) > _rows.DepthAt(f)) SetFocusedIndex(f + 1, Keys.None, keyboard: true);
                e.Handled = true;
                return;
            case Keys.Enter when !e.Alt:
                if (f >= 0) DrillRequested?.Invoke(_rows.NodeOf(_rows.KeyAt(f)));
                e.Handled = true;
                return;
            case Keys.F5:
                RefreshRequested?.Invoke();
                e.Handled = true;
                return;
            case Keys.C when e.Control:
                ShellKeyRequested?.Invoke(Keys.C, SelectedNodes);
                e.Handled = true;
                return;
            case Keys.Delete when e.Modifiers is Keys.None or Keys.Shift:
                // Del recycles, Shift+Del deletes permanently (the key goes with its modifier).
                ShellKeyRequested?.Invoke(e.KeyData, SelectedNodes);
                e.Handled = true;
                return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        int f = FocusedIndex;
        char ch = e.KeyChar;
        if (ch is '*' or '+' or '-')
        {
            if (f >= 0)
            {
                if (ch == '*') ExpandSubtree(f);
                else if (ch == '+') ExpandRow(f);
                else CollapseRow(f);
            }
            e.Handled = true;
            return;
        }
        if (char.IsControl(ch) || ModifierKeys.HasFlag(Keys.Control) || ModifierKeys.HasFlag(Keys.Alt)) return;
        long now = Environment.TickCount64;
        if (now - _typeAheadAt > 1000) _typeAhead = "";
        _typeAheadAt = now;
        _typeAhead += ch;
        string prefix = _typeAhead;
        e.Handled = true;
        TryRun(() =>
        {
            var s = _store!;
            int n = _rows.Count;
            if (n == 0) return;
            int start = prefix.Length == 1 ? Math.Max(0, f) + 1 : Math.Max(0, f);
            for (int k = 0; k < n; k++)
            {
                int i = (start + k) % n;
                uint key = _rows.KeyAt(i);
                if (RowList.IsPseudo(key)) continue;
                if (s.GetName(key).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    SetFocusedIndex(i, Keys.None, keyboard: true);
                    return;
                }
            }
        });
    }

    // ---- painting ----------------------------------------------------------------------------

    protected override void UpdateMetrics()
    {
        base.UpdateMetrics();
        _bold?.Dispose(); _italic?.Dispose(); _boldItalic?.Dispose(); _glyphFont?.Dispose();
        _bold = new Font(Font, FontStyle.Bold);
        _italic = new Font(Font, FontStyle.Italic);
        _boldItalic = new Font(Font, FontStyle.Bold | FontStyle.Italic);
        _glyphFont = new Font(Glyphs.FamilyName, Math.Max(6f, Font.SizeInPoints * 0.75f), FontStyle.Regular, GraphicsUnit.Point);
    }

    protected override void BeginPaintRows(int first, int last)
    {
        var store = _store;
        if (store == null) return;
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired)
        {
            // Finalize/live batch holds the write lock: paint the last snapshot, retry shortly.
            _lockMissed = true;
            if (!_deferred.Contains(InvalidateAction)) _deferred.Add(InvalidateAction);
            _retryTimer.Start();
            return;
        }
        var metric = MetricFor(_view.Mode);
        long rootMetric = _rows.Root != NodeStore.None ? _rows.MetricOf(_rows.Root, metric) : 0;
        bool wantPath = Columns[(int)TreeColumn.FullPath].Visible;
        _snapshot.Clear();
        for (int r = first; r <= last && r < _rows.Count; r++)
        {
            var d = TreeRowReader.Read(store, _rows, r, metric, rootMetric, wantPath);
            d.Icon = d.IsDir ? _icons.FolderIcon : d.IsPseudo ? _icons.FileIcon : _icons.GetFileIcon(d.ExtName);
            _snapshot[d.Key] = d;
        }
    }

    private void InvalidateAction() => Invalidate();

    private int IconSizePx => Math.Max(LogicalToDeviceUnits(16), _icons.IconSize);

    protected override void PaintRowsOverlay(Graphics g, int first, int last)
    {
        var nameCol = Columns[(int)TreeColumn.Name];
        if (!nameCol.Visible || !_icons.HasIcons) return;
        int left = ColumnLeft(nameCol);
        int width = WidthPx(nameCol);
        int indent = LogicalToDeviceUnits(16);
        int iconSize = _icons.IconSize;
        nint hdc = g.GetHdc();
        try
        {
            for (int r = first; r <= last && r < _rows.Count; r++)
            {
                if (!_snapshot.TryGetValue(_rows.KeyAt(r), out var d) || d.Icon < 0) continue;
                int x = left + CellPadding / 2 + (d.Depth + 1) * indent;
                if (x + iconSize > left + width || x + iconSize < 0) continue;
                var rb = RowBounds(r);
                _icons.Draw(hdc, d.Icon, x, rb.Y + (rb.Height - iconSize) / 2);
            }
        }
        finally
        {
            g.ReleaseHdc(hdc);
        }
    }

    private Font FontOf(in TreeRowData d)
    {
        bool bold = _view.BoldLargeItems && !d.IsPseudo && d.TotalFraction >= 0.15;
        if (d.Secondary) return bold ? _boldItalic! : _italic!;
        return bold ? _bold! : Font;
    }

    protected override Font FontOf(int row) =>
        row < _rows.Count && _snapshot.TryGetValue(_rows.KeyAt(row), out var d) ? FontOf(d) : Font;

    protected override void PaintCell(Graphics g, int row, GridColumn col, Rectangle cell, bool selected)
    {
        if (!_snapshot.TryGetValue(_rows.KeyAt(row), out var d))
        {
            if (col.Id == (int)TreeColumn.Name) DrawCellText(g, "…", Font, cell, P.TextDim, false);
            return;
        }
        Color fore = selected ? P.SelText : P.Text;
        if (d.Secondary) fore = P.Secondary;
        else if (d.Inaccessible) fore = P.Error;
        else if (d.Compressed && _view.CompressedInBlue) fore = P.Compressed;
        if (d.IsPseudo && !selected) fore = P.TextDim;
        var font = FontOf(d);
        var column = (TreeColumn)col.Id;
        switch (column)
        {
            case TreeColumn.Name:
                PaintNameCell(g, d, cell, fore, font);
                return;
            case TreeColumn.PercentParent:
                if (_view.ShowSizeBars && d.ParentFraction > 0)
                {
                    int pad = LogicalToDeviceUnits(3);
                    var bar = new Rectangle(cell.X + pad, cell.Y + pad, Math.Max(1, (int)((cell.Width - 2 * pad) * d.ParentFraction)), cell.Height - 2 * pad);
                    using var b = new SolidBrush(Color.FromArgb(P.IsDark ? 110 : 90, P.BarTo));
                    g.FillRectangle(b, bar);
                }
                break;
        }
        string text = CellFormatter.Format(d, column, _view.Unit, _view.Decimals, Loc.Culture);
        DrawCellText(g, text, font, cell, column is TreeColumn.LastModified or TreeColumn.Attributes ? (selected ? P.SelText : P.TextDim) : fore, col.RightAlign);
    }

    /// <remarks>
    /// Every piece is drawn into a rectangle clipped to the cell (text is clipped to its own rectangle), so the
    /// Graphics clip is never changed: saving and restoring it allocated a Region per row and made every following
    /// TextRenderer call apply a complex clip to the HDC.
    /// </remarks>
    private void PaintNameCell(Graphics g, in TreeRowData d, Rectangle cell, Color fore, Font font)
    {
        int indent = LogicalToDeviceUnits(16);
        int x = cell.X + CellPadding / 2 + d.Depth * indent;
        if (d.Expandable)
        {
            var exp = Rectangle.Intersect(new Rectangle(x, cell.Y, indent, cell.Height), cell);
            if (exp.Width >= indent / 2)
                TextRenderer.DrawText(g, (d.Expanded ? Glyphs.ChevronDown : Glyphs.ChevronRight).ToString(), _glyphFont, exp, P.TextDim,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }
        x += indent + IconSizePx + LogicalToDeviceUnits(4);
        int right = cell.Right - CellPadding;
        if (right <= x) return; // indented past the column: nothing else fits
        if (_view.ShowSizeBars && !d.IsRoot && d.ParentFraction > 0)
        {
            int w = Math.Max(1, (int)((right - x) * d.ParentFraction));
            var bar = new Rectangle(x, cell.Y + LogicalToDeviceUnits(3), w, cell.Height - LogicalToDeviceUnits(6));
            if (bar.Width > 0 && bar.Height > 0)
            {
                using var lg = new LinearGradientBrush(new Rectangle(x, bar.Y, Math.Max(2, right - x), bar.Height),
                    Color.FromArgb(P.IsDark ? 150 : 120, P.BarFrom), Color.FromArgb(P.IsDark ? 150 : 120, P.BarTo), LinearGradientMode.Horizontal);
                g.FillRectangle(lg, bar);
            }
        }
        string name = d.IsPseudo ? CellFormatter.PseudoLabel(d.PseudoRows, Loc.Culture) : d.Name;
        int glyphW = d.Pending ? Math.Min(LogicalToDeviceUnits(16), right - x) : 0;
        string? pct = _view.Mode == ViewMode.Percent && !d.IsRoot ? SizeFormatter.FormatPercent(d.ParentFraction, Loc.Culture) : null;
        int pctW = pct != null ? Math.Min(TextRenderer.MeasureText(pct, Font).Width + LogicalToDeviceUnits(4), right - x - glyphW) : 0;
        var textRect = new Rectangle(x + LogicalToDeviceUnits(2), cell.Y, Math.Max(0, right - x - glyphW - pctW - LogicalToDeviceUnits(2)), cell.Height);
        if (textRect.Width > 0)
            TextRenderer.DrawText(g, name, font, textRect, fore,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        if (pct != null && pctW > 0)
            TextRenderer.DrawText(g, pct, Font, new Rectangle(right - glyphW - pctW, cell.Y, pctW, cell.Height), P.TextDim,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPadding);
        if (d.Pending && glyphW > 0)
            TextRenderer.DrawText(g, Glyphs.Sync.ToString(), _glyphFont, new Rectangle(right - glyphW, cell.Y, glyphW, cell.Height), P.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
    }

    protected override int TextWidthOf(int row, GridColumn col, int cellWidth)
    {
        if (col.Id != (int)TreeColumn.Name) return base.TextWidthOf(row, col, cellWidth);
        int indent = LogicalToDeviceUnits(16);
        int depth = row < _rows.Count ? _rows.DepthAt(row) : 0;
        return cellWidth - CellPadding / 2 - (depth + 1) * indent - IconSizePx - LogicalToDeviceUnits(8) - CellPadding;
    }

    protected override string? GetCellText(int row, GridColumn col)
    {
        if (row >= _rows.Count || !_snapshot.TryGetValue(_rows.KeyAt(row), out var d)) return null;
        return CellFormatter.Format(d, (TreeColumn)col.Id, _view.Unit, _view.Decimals, Loc.Culture);
    }

    // ---- accessibility -----------------------------------------------------------------------

    protected override AccessibleRole RowRole => AccessibleRole.OutlineItem;

    protected override AccessibleStates RowStates(int row)
    {
        if (row >= _rows.Count) return AccessibleStates.None;
        uint key = _rows.KeyAt(row);
        if (_rows.IsExpanded(key)) return AccessibleStates.Expanded;
        bool expandable = _snapshot.TryGetValue(key, out var d) ? d.Expandable : RowList.IsPseudo(key);
        return expandable ? AccessibleStates.Collapsed : AccessibleStates.None;
    }

    protected override string GetRowAccessibleName(int row)
    {
        if (row >= _rows.Count) return "";
        uint key = _rows.KeyAt(row);
        if (_snapshot.TryGetValue(key, out var d)) return d.IsPseudo ? CellFormatter.PseudoLabel(d.PseudoRows, Loc.Culture) : d.Name;
        var store = _store;
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired || store == null || RowList.IsPseudo(key)) return "";
        return store.GetNameString(key);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _bgCts?.Cancel();
            _retryTimer.Dispose();
            _icons.Resolved -= Invalidate;
            _bold?.Dispose(); _italic?.Dispose(); _boldItalic?.Dispose(); _glyphFont?.Dispose();
        }
        base.Dispose(disposing);
    }
}
