using DiskLens.Core.Model;

namespace DiskLens.App.Services;

/// <summary>Where a selection or root change came from.</summary>
internal enum SelectionSource
{
    Program = 0,
    Tree = 1,
    TreeKeyboard = 2,
    Treemap = 3,
    Search = 4,
    TopFiles = 5,
    Navigation = 6,
}

/// <summary>What a treemap hit-test returned.</summary>
internal enum TreemapHitKind
{
    Node = 0,
    /// <summary>The aggregated "N small items" tile; its node is the container whose children were merged.</summary>
    SmallItems = 1,
    /// <summary>The free-space tile (volume roots); never selectable.</summary>
    FreeSpace = 2,
}

/// <summary>Why <see cref="SelectionService.TreemapRoot"/> changed.</summary>
internal enum RootChangeKind
{
    Reset = 0,
    Drill = 1,
    Back = 2,
    Forward = 3,
    Up = 4,
    Breadcrumb = 5,
    FollowTree = 6,
    Repair = 7,
}

/// <summary>Read-only view of the tree used by <see cref="SelectionService"/> (fakeable in tests).</summary>
internal interface ITreeTopology
{
    /// <summary>Top of the navigable tree (store ScanRoot).</summary>
    uint Root { get; }
    /// <summary>Parent node, or <see cref="NodeStore.None"/> for the root.</summary>
    uint ParentOf(uint node);
    bool IsDirectory(uint node);
    bool IsLive(uint node);
}

/// <summary>
/// Single source of truth for <see cref="Selection"/> and <see cref="TreemapRoot"/>, which are separate states:
/// <list type="bullet">
/// <item>Treemap single click selects only (SmallItems selects the container, FreeSpace is ignored).</item>
/// <item>Treemap double-click / tree Enter drill: change the root and push history.</item>
/// <item>Tree selection re-roots the treemap only when the node is outside the current root
/// (mouse pushes history, keyboard arrows never do).</item>
/// <item>Back / Forward / Up / breadcrumb change the root only, never the selection.</item>
/// </list>
/// </summary>
internal sealed class SelectionService
{
    private ITreeTopology? _topology;

    public SelectionService() => History = new NavigationHistory();

    public NavigationHistory History { get; }

    public uint Selection { get; private set; } = NodeStore.None;

    public uint TreemapRoot { get; private set; } = NodeStore.None;

    /// <summary>Highlighted extension id (from File Types / legend), -1 = none.</summary>
    public int HighlightedExtension { get; private set; } = -1;

    public ITreeTopology? Topology => _topology;

    /// <summary>Selection changed (node, source). Views ignore changes they originated.</summary>
    public event Action<uint, SelectionSource>? SelectionChanged;

    /// <summary>Treemap root changed (root, kind). The future TreemapControl re-lays out on this.</summary>
    public event Action<uint, RootChangeKind>? TreemapRootChanged;

    /// <summary>Extension highlight changed (-1 = cleared). Consumed by the treemap.</summary>
    public event Action<int>? ExtensionHighlightChanged;

    public bool CanGoBack => History.CanGoBack || RootLeftHistory;
    public bool CanGoForward => History.CanGoForward;

    /// <summary>
    /// The root moved without a history entry (keyboard follow outside the root). History.Current is then the
    /// last root the user navigated to, and Back must return there first instead of skipping it.
    /// </summary>
    private bool RootLeftHistory =>
        History.Current != NodeStore.None && History.Current != TreemapRoot && IsValidRoot(History.Current);
    public bool CanGoUp => _topology != null && TreemapRoot != NodeStore.None && TreemapRoot != _topology.Root;

    /// <summary>Attaches a (new) tree; selection and root reset to its root, history is cleared.</summary>
    public void Reset(ITreeTopology? topology)
    {
        _topology = topology;
        uint root = topology?.Root ?? NodeStore.None;
        History.Reset(root);
        TreemapRoot = root;
        Selection = root;
        HighlightedExtension = -1;
        TreemapRootChanged?.Invoke(root, RootChangeKind.Reset);
        SelectionChanged?.Invoke(root, SelectionSource.Program);
        ExtensionHighlightChanged?.Invoke(-1);
    }

    // ---- tree --------------------------------------------------------------------------------

    /// <summary>The tree focused <paramref name="node"/> (mouse or keyboard).</summary>
    public void SelectFromTree(uint node, bool viaKeyboard)
    {
        if (_topology == null || node == NodeStore.None || !_topology.IsLive(node)) return;
        var source = viaKeyboard ? SelectionSource.TreeKeyboard : SelectionSource.Tree;
        SetSelection(node, source);
        if (TreemapRoot != NodeStore.None && IsUnder(node, TreemapRoot)) return;
        uint newRoot = _topology.IsDirectory(node) ? node : _topology.ParentOf(node);
        if (newRoot == NodeStore.None) newRoot = _topology.Root;
        SetRoot(newRoot, RootChangeKind.FollowTree, pushHistory: !viaKeyboard);
    }

    /// <summary>Enter in the tree (or "Zoom in treemap"): drill to the folder, or a file's folder.</summary>
    public void Drill(uint node)
    {
        if (_topology == null || node == NodeStore.None || !_topology.IsLive(node)) return;
        uint target = _topology.IsDirectory(node) ? node : _topology.ParentOf(node);
        if (target == NodeStore.None) return;
        SetRoot(target, RootChangeKind.Drill, pushHistory: true);
    }

    // ---- treemap -----------------------------------------------------------------------------

    /// <summary>Single click on a tile: selects (and outlines) only; never changes the root.</summary>
    public void SelectFromTreemap(uint node, TreemapHitKind kind)
    {
        if (_topology == null || kind == TreemapHitKind.FreeSpace) return;
        if (node == NodeStore.None || !_topology.IsLive(node)) return;
        SetSelection(node, SelectionSource.Treemap);
    }

    /// <summary>Double-click on a tile: drills into the folder (SmallItems: its container) and pushes history.</summary>
    public void DrillFromTreemap(uint node, TreemapHitKind kind)
    {
        if (_topology == null || kind == TreemapHitKind.FreeSpace) return;
        if (node == NodeStore.None || !_topology.IsLive(node)) return;
        SetSelection(node, SelectionSource.Treemap);
        uint target = _topology.IsDirectory(node) ? node : _topology.ParentOf(node);
        if (target == NodeStore.None) return;
        SetRoot(target, RootChangeKind.Drill, pushHistory: true);
    }

    // ---- other sources -----------------------------------------------------------------------

    /// <summary>Search results / largest files reveal: select the node; re-root only if it is outside the root.</summary>
    public void SelectFrom(uint node, SelectionSource source)
    {
        if (_topology == null || node == NodeStore.None || !_topology.IsLive(node)) return;
        SetSelection(node, source);
        if (TreemapRoot != NodeStore.None && IsUnder(node, TreemapRoot)) return;
        uint newRoot = _topology.IsDirectory(node) ? node : _topology.ParentOf(node);
        if (newRoot != NodeStore.None) SetRoot(newRoot, RootChangeKind.FollowTree, pushHistory: true);
    }

    // ---- navigation (root only) --------------------------------------------------------------

    public bool Back()
    {
        if (RootLeftHistory)
        {
            SetRoot(History.Current, RootChangeKind.Back, pushHistory: false);
            return true;
        }
        if (!History.TryBack(IsValidRoot, out uint root)) return false;
        SetRoot(root, RootChangeKind.Back, pushHistory: false);
        return true;
    }

    public bool Forward()
    {
        if (!History.TryForward(IsValidRoot, out uint root)) return false;
        SetRoot(root, RootChangeKind.Forward, pushHistory: false);
        return true;
    }

    public bool Up()
    {
        if (!CanGoUp) return false;
        uint parent = _topology!.ParentOf(TreemapRoot);
        if (parent == NodeStore.None) return false;
        SetRoot(parent, RootChangeKind.Up, pushHistory: true);
        return true;
    }

    /// <summary>Breadcrumb segment click.</summary>
    public void NavigateTo(uint node)
    {
        if (_topology == null || node == NodeStore.None || !_topology.IsLive(node) || !_topology.IsDirectory(node)) return;
        SetRoot(node, RootChangeKind.Breadcrumb, pushHistory: true);
    }

    public void HighlightExtension(int extId)
    {
        if (HighlightedExtension == extId) return;
        HighlightedExtension = extId;
        ExtensionHighlightChanged?.Invoke(extId);
    }

    /// <summary>After nodes were removed (recycle, live delete): moves selection/root to the nearest live ancestor.</summary>
    public void Repair()
    {
        if (_topology == null) return;
        if (Selection != NodeStore.None && !_topology.IsLive(Selection))
            SetSelection(NearestLive(Selection), SelectionSource.Program);
        if (TreemapRoot != NodeStore.None && !_topology.IsLive(TreemapRoot))
            SetRoot(NearestLive(TreemapRoot), RootChangeKind.Repair, pushHistory: false);
        History.RemoveWhere(n => !_topology.IsLive(n));
    }

    // ---- helpers -----------------------------------------------------------------------------

    private void SetSelection(uint node, SelectionSource source)
    {
        if (Selection == node) return;
        Selection = node;
        SelectionChanged?.Invoke(node, source);
    }

    private void SetRoot(uint root, RootChangeKind kind, bool pushHistory)
    {
        if (root == TreemapRoot) return;
        TreemapRoot = root;
        if (pushHistory) History.Push(root);
        TreemapRootChanged?.Invoke(root, kind);
    }

    private bool IsValidRoot(uint node) => _topology != null && _topology.IsLive(node) && _topology.IsDirectory(node);

    private uint NearestLive(uint node)
    {
        var t = _topology!;
        for (int guard = 0; node != NodeStore.None && guard < 4096; guard++)
        {
            if (t.IsLive(node)) return node;
            node = t.ParentOf(node);
        }
        return t.Root;
    }

    /// <summary>True if <paramref name="node"/> is <paramref name="ancestor"/> or below it.</summary>
    public bool IsUnder(uint node, uint ancestor)
    {
        if (_topology == null) return false;
        for (int guard = 0; node != NodeStore.None && guard < 4096; guard++)
        {
            if (node == ancestor) return true;
            node = _topology.ParentOf(node);
        }
        return false;
    }
}

/// <summary>Back/forward stack of treemap roots.</summary>
internal sealed class NavigationHistory
{
    public const int MaxEntries = 100;
    private readonly List<uint> _entries = [];
    private int _index = -1;

    public int Count => _entries.Count;
    public int Index => _index;
    public uint Current => _index >= 0 ? _entries[_index] : NodeStore.None;
    public bool CanGoBack => _index > 0;
    public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;
    public IReadOnlyList<uint> Entries => _entries;

    public void Reset(uint root)
    {
        _entries.Clear();
        _index = -1;
        if (root != NodeStore.None) { _entries.Add(root); _index = 0; }
    }

    /// <summary>Pushes a new current entry; forward entries are discarded.</summary>
    public void Push(uint root)
    {
        if (_index >= 0 && _entries[_index] == root) return;
        if (_index < _entries.Count - 1) _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
        _entries.Add(root);
        if (_entries.Count > MaxEntries) _entries.RemoveAt(0);
        _index = _entries.Count - 1;
    }

    public bool TryBack(Func<uint, bool> isValid, out uint root)
    {
        for (int i = _index - 1; i >= 0; i--)
        {
            if (!isValid(_entries[i])) continue;
            _index = i;
            root = _entries[i];
            return true;
        }
        root = NodeStore.None;
        return false;
    }

    public bool TryForward(Func<uint, bool> isValid, out uint root)
    {
        for (int i = _index + 1; i < _entries.Count; i++)
        {
            if (!isValid(_entries[i])) continue;
            _index = i;
            root = _entries[i];
            return true;
        }
        root = NodeStore.None;
        return false;
    }

    public void RemoveWhere(Func<uint, bool> predicate)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (!predicate(_entries[i])) continue;
            _entries.RemoveAt(i);
            if (i <= _index) _index--;
        }
        // Collapse adjacent duplicates left behind by removals.
        for (int i = _entries.Count - 1; i > 0; i--)
        {
            if (_entries[i] != _entries[i - 1]) continue;
            _entries.RemoveAt(i);
            if (i <= _index) _index--;
        }
        if (_entries.Count == 0) { _index = -1; return; }
        _index = Math.Clamp(_index, 0, _entries.Count - 1);
    }
}

/// <summary><see cref="ITreeTopology"/> over a <see cref="NodeStore"/>. Reads are cheap field loads; callers on the UI thread.</summary>
internal sealed class StoreTopology : ITreeTopology
{
    private readonly NodeStore _store;

    public StoreTopology(NodeStore store) => _store = store;

    public NodeStore Store => _store;
    public uint Root => _store.ScanRoot;

    public uint ParentOf(uint node)
    {
        if (node == _store.ScanRoot || node == NodeStore.RootNode || node >= _store.ReadableNodeCount) return NodeStore.None;
        return _store.Parent[node];
    }

    public bool IsDirectory(uint node) => node < _store.ReadableNodeCount && _store.IsDir(node);
    public bool IsLive(uint node) => node < _store.ReadableNodeCount && _store.IsLive(node);
}
