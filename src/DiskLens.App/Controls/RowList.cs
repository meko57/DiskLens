using DiskLens.Core.Model;

namespace DiskLens.App.Controls;

internal enum TreeColumn
{
    Name = 0,
    Size = 1,
    Allocated = 2,
    PercentParent = 3,
    Files = 4,
    Folders = 5,
    LastModified = 6,
    Attributes = 7,
    Extension = 8,
    LinkCount = 9,
    FullPath = 10,
}

/// <summary>Which value the bars, the % column and its sort use (follows the view mode).</summary>
internal enum MetricKind { Size = 0, Allocated = 1, Files = 2 }

internal readonly record struct TreeSort(TreeColumn Column, bool Descending)
{
    /// <summary>Natural first-click direction: numbers/dates descending, text ascending.</summary>
    public static bool DefaultDescending(TreeColumn c) => c is not (TreeColumn.Name or TreeColumn.Extension or TreeColumn.FullPath or TreeColumn.Attributes);
}

/// <summary>Aggregates of a directory's direct files, shown on its "[N files]" pseudo row.</summary>
/// <param name="FileCount">File rows the pseudo row groups (its "[N files]" label), hard-link secondaries included.</param>
/// <param name="CountedFiles">Files counted in the totals (secondaries excluded, like the directory's own file count):
/// the Files column and the file-count metric.</param>
internal readonly record struct PseudoInfo(uint DirId, int FileCount, long Size, long Alloc, long LatestMTime, int CountedFiles);

/// <summary>
/// Flattened visible rows of the tree grid. A row key is a NodeId, or <c>0x80000000 | DirId</c> for the
/// "[N files]" pseudo row that groups a directory's files (unless files are shown in the tree).
/// Children are sorted by the active column with a per-directory cache keyed by (store version, epoch, sort).
/// </summary>
/// <remarks>
/// All members read the store and must run under its read lock (UI: <c>TryEnterReadLock(0)</c>). Not thread-safe:
/// a background build uses its own instance (<see cref="CloneConfiguration"/>) and is adopted with <see cref="Adopt"/>.
/// </remarks>
internal sealed class RowList
{
    public const uint PseudoFlag = 0x8000_0000u;

    private RowBuffer _rows = new(64);
    private HashSet<uint> _expanded = [];
    private Dictionary<uint, uint[]> _children = [];
    private Dictionary<uint, PseudoInfo> _pseudo = [];
    private long _cacheVersion = long.MinValue;
    private long _cacheEpoch = long.MinValue;
    private TreeSort _sort = new(TreeColumn.Size, true);
    private bool _filesInTree;
    private MetricKind _metric = MetricKind.Size;

    public NodeStore? Store { get; private set; }
    public uint Root { get; private set; } = NodeStore.None;
    public int Count => _rows.Count;

    /// <summary>Bump to force a re-sort on the next access (1 Hz during a scan).</summary>
    public long Epoch { get; set; }

    public TreeSort Sort
    {
        get => _sort;
        set { if (_sort != value) { _sort = value; InvalidateCache(); } }
    }

    public bool FilesInTree
    {
        get => _filesInTree;
        set { if (_filesInTree != value) { _filesInTree = value; InvalidateCache(); } }
    }

    public MetricKind PercentMetric
    {
        get => _metric;
        set { if (_metric != value) { _metric = value; InvalidateCache(); } }
    }

    public IReadOnlySet<uint> Expanded => _expanded;

    public static bool IsPseudo(uint key) => (key & PseudoFlag) != 0;
    public static uint PseudoKeyOf(uint dirId) => PseudoFlag | dirId;
    public static uint DirOfPseudo(uint key) => key & ~PseudoFlag;

    public uint KeyAt(int index) => _rows.Keys[index];
    public int DepthAt(int index) => _rows.Depth[index];

    public void InvalidateCache()
    {
        _children.Clear();
        _pseudo.Clear();
        _cacheVersion = long.MinValue;
    }

    /// <summary>Attaches a store; the root row is shown expanded.</summary>
    public void Reset(NodeStore? store, uint root)
    {
        Store = store;
        Root = store == null ? NodeStore.None : root;
        _expanded.Clear();
        InvalidateCache();
        _rows.Count = 0;
        if (store == null || root == NodeStore.None) return;
        _expanded.Add(root);
        Rebuild();
    }

    /// <summary>Rebuilds every row from the root using the expanded set (re-sorts if the cache is stale).</summary>
    public bool Rebuild(int maxRows = int.MaxValue)
    {
        var buf = new RowBuffer(Math.Max(64, _rows.Count));
        if (Store == null || Root == NodeStore.None || !IsNodeLive(Root)) { _rows = buf; return true; }
        ValidateCache();
        buf.Add(Root, 0);
        bool complete = Emit(Root, 1, buf, maxRows);
        if (!complete) return false;
        _rows = buf;
        return true;
    }

    // ---- expand / collapse -------------------------------------------------------------------

    public bool IsExpanded(uint key) => _expanded.Contains(key);

    public bool CanExpand(uint key)
    {
        var s = Store;
        if (s == null) return false;
        if (IsPseudo(key)) return true; // pseudo rows exist only for directories with files
        if (key >= s.ReadableNodeCount || !s.IsDir(key)) return false;
        uint d = s.DirIdOf[key];
        return d != NodeStore.None && Volatile.Read(ref s.Dirs.ChildCount[d]) > 0;
    }

    /// <summary>Expands the row; returns the number of rows inserted.</summary>
    public int Expand(int row)
    {
        uint key = _rows.Keys[row];
        if (!CanExpand(key) || _expanded.Contains(key)) return 0;
        ValidateCache();
        _expanded.Add(key);
        var tmp = new RowBuffer(16);
        Emit(key, _rows.Depth[row] + 1, tmp, int.MaxValue);
        _rows.Insert(row + 1, tmp);
        return tmp.Count;
    }

    /// <summary>Collapses the row; returns the number of rows removed. Descendants keep their expanded state.</summary>
    public int Collapse(int row)
    {
        uint key = _rows.Keys[row];
        if (!_expanded.Remove(key)) return 0;
        int end = SubtreeEnd(row);
        int removed = end - row - 1;
        _rows.RemoveRange(row + 1, removed);
        return removed;
    }

    public int Toggle(int row) => _expanded.Contains(_rows.Keys[row]) ? -Collapse(row) : Expand(row);

    /// <summary>Index after the last descendant row of <paramref name="row"/>.</summary>
    public int SubtreeEnd(int row)
    {
        int depth = _rows.Depth[row];
        int end = row + 1;
        while (end < _rows.Count && _rows.Depth[end] > depth) end++;
        return end;
    }

    /// <summary>'*': expands every folder below the row. Returns false (no change) when it would exceed <paramref name="maxRows"/>.</summary>
    public bool ExpandSubtree(int row, int maxRows)
    {
        uint key = _rows.Keys[row];
        if (!CanExpand(key)) return true;
        ValidateCache();
        var added = new List<uint>();
        var stack = new Stack<uint>();
        stack.Push(key);
        // Budget by rows (children of every expanded folder), not by folders: the synchronous attempt on the UI
        // thread must give up after sorting about maxRows children, not after maxRows folders.
        long rows = 0;
        bool over = false;
        while (stack.Count > 0)
        {
            uint k = stack.Pop();
            if (_expanded.Add(k)) added.Add(k);
            uint[] children = GetDisplayChildren(k);
            rows += children.Length;
            if (rows > maxRows) { over = true; break; }
            foreach (uint c in children)
                if (!IsPseudo(c) && CanExpand(c)) stack.Push(c);
        }
        var tmp = new RowBuffer(64);
        if (over || !Emit(key, _rows.Depth[row] + 1, tmp, maxRows))
        {
            foreach (uint k in added) _expanded.Remove(k);
            return false;
        }
        int end = SubtreeEnd(row);
        _rows.RemoveRange(row + 1, end - row - 1);
        _rows.Insert(row + 1, tmp);
        return true;
    }

    /// <summary>
    /// Expands every folder whose depth below the root is less than <paramref name="level"/> (1 = root's children
    /// visible). Returns false (rows and expanded set unchanged) if more than <paramref name="maxRows"/> rows would result.
    /// </summary>
    public bool ExpandToLevel(int level, int maxRows = int.MaxValue)
    {
        if (Store == null || Root == NodeStore.None) return true;
        ValidateCache();
        var previous = _expanded;
        var next = new HashSet<uint>();
        var queue = new Queue<(uint Key, int Depth)>();
        queue.Enqueue((Root, 0));
        // Every expanded key is visible (BFS only descends through expanded folders), so the resulting row count is
        // exactly 1 + the children of every expanded key. Stopping on that count bounds the work of a synchronous
        // (UI thread) attempt by the row budget instead of by the number of folders.
        long rows = 1;
        while (queue.Count > 0)
        {
            var (k, d) = queue.Dequeue();
            if (d >= level || !CanExpand(k)) continue;
            next.Add(k);
            uint[] children = GetDisplayChildren(k);
            rows += children.Length;
            if (rows > maxRows) return false; // _expanded and rows unchanged
            foreach (uint c in children)
                if (!IsPseudo(c)) queue.Enqueue((c, d + 1));
        }
        _expanded = next;
        if (!Rebuild(maxRows))
        {
            _expanded = previous;
            return false;
        }
        return true;
    }

    // ---- lookup ------------------------------------------------------------------------------

    public int IndexOf(uint key, int start = 0)
    {
        var keys = _rows.Keys;
        for (int i = Math.Max(0, start); i < _rows.Count; i++)
            if (keys[i] == key) return i;
        return -1;
    }

    /// <summary>Expands the ancestors of <paramref name="node"/> (and its "[N files]" row) and returns its row, or -1.</summary>
    public int Reveal(uint node)
    {
        var s = Store;
        if (s == null || node >= s.ReadableNodeCount || !s.IsLive(node)) return -1;
        var chain = new List<uint>();
        uint n = node;
        for (int guard = 0; ; guard++)
        {
            chain.Add(n);
            if (n == Root) break;
            if (n == NodeStore.RootNode || guard > 4096) return -1;
            uint p = s.Parent[n];
            if (p == NodeStore.None) return -1;
            n = p;
        }
        chain.Reverse();
        if (!s.IsDir(node) && !_filesInTree && chain.Count >= 2)
            chain.Insert(chain.Count - 1, PseudoKeyOf(s.DirIdOf[chain[^2]]));

        int row = IndexOf(chain[0]);
        if (row < 0) return -1;
        for (int i = 0; i < chain.Count - 1; i++)
        {
            if (!_expanded.Contains(chain[i])) Expand(row);
            int next = FindChildRow(row, chain[i + 1]);
            if (next < 0) return -1;
            row = next;
        }
        return row;
    }

    private int FindChildRow(int parentRow, uint key)
    {
        int depth = _rows.Depth[parentRow];
        for (int i = parentRow + 1; i < _rows.Count && _rows.Depth[i] > depth; i++)
            if (_rows.Depth[i] == depth + 1 && _rows.Keys[i] == key) return i;
        return -1;
    }

    /// <summary>Node that a row stands for in selection terms (pseudo rows → their directory).</summary>
    public uint NodeOf(uint key)
    {
        if (!IsPseudo(key)) return key;
        var s = Store;
        if (s == null) return NodeStore.None;
        uint d = DirOfPseudo(key);
        return d < s.Dirs.ReadableCount ? s.Dirs.Node[d] : NodeStore.None;
    }

    /// <summary>Parent node of a row key (for % of parent): pseudo → its directory; file/dir → Parent.</summary>
    public uint ParentNodeOf(uint key)
    {
        var s = Store;
        if (s == null) return NodeStore.None;
        if (IsPseudo(key)) return NodeOf(key);
        if (key == Root || key == NodeStore.RootNode) return NodeStore.None;
        return s.Parent[key];
    }

    // ---- children & sorting ------------------------------------------------------------------

    /// <summary>Sorted display children of a row key (cached).</summary>
    public uint[] GetDisplayChildren(uint key)
    {
        ValidateCache();
        if (_children.TryGetValue(key, out var arr)) return arr;
        arr = ComputeChildren(key);
        _children[key] = arr;
        return arr;
    }

    /// <summary>Store version the child cache was built for.</summary>
    public long CacheVersion => _cacheVersion;

    /// <summary>Injects children sorted elsewhere (background) if the cache stamp still matches.</summary>
    public void Seed(uint key, uint[] children, long version, long epoch)
    {
        ValidateCache();
        if (_cacheVersion == version && _cacheEpoch == epoch) _children[key] = children;
    }

    public PseudoInfo GetPseudoInfo(uint dirId)
    {
        ValidateCache();
        if (_pseudo.TryGetValue(dirId, out var info)) return info;
        var s = Store;
        if (s == null || dirId >= s.Dirs.ReadableCount) return default;
        info = Aggregate(s, dirId);
        _pseudo[dirId] = info;
        return info;
    }

    /// <summary>Value of <paramref name="metric"/> for a row key (directory totals, file size, pseudo aggregates).</summary>
    public long MetricOf(uint key, MetricKind metric)
    {
        var s = Store!;
        if (IsPseudo(key))
        {
            var p = GetPseudoInfo(DirOfPseudo(key));
            return metric switch { MetricKind.Allocated => p.Alloc, MetricKind.Files => p.CountedFiles, _ => p.Size };
        }
        return metric switch
        {
            MetricKind.Allocated => s.GetTotalAlloc(key),
            MetricKind.Files => s.IsDir(key) ? s.GetFileCount(key) : (s.IsCounted(key) ? 1 : 0),
            _ => s.GetTotalSize(key),
        };
    }

    /// <summary>
    /// The part of <see cref="MetricOf"/> that is counted in the parent's total: 0 for a file that is not counted (a
    /// hard-link secondary) in every mode, otherwise <see cref="MetricOf"/>. The bars, the "% of parent" column and the
    /// bold rule use this, so a secondary never gets a share of a total that does not contain it.
    /// </summary>
    public long CountedMetricOf(uint key, MetricKind metric)
    {
        var s = Store!;
        if (!IsPseudo(key) && !s.IsDir(key) && !s.IsCounted(key)) return 0;
        return MetricOf(key, metric);
    }

    private void ValidateCache()
    {
        var s = Store;
        if (s == null) return;
        long v = s.Version;
        if (v == _cacheVersion && Epoch == _cacheEpoch) return;
        _children.Clear();
        _pseudo.Clear();
        _cacheVersion = v;
        _cacheEpoch = Epoch;
    }

    private bool IsNodeLive(uint node) => Store != null && node < Store.ReadableNodeCount && Store.IsLive(node);

    private uint[] ComputeChildren(uint key)
    {
        var s = Store;
        if (s == null) return [];
        var list = new List<uint>();
        if (IsPseudo(key))
        {
            uint dirId = DirOfPseudo(key);
            if (dirId >= s.Dirs.ReadableCount) return [];
            foreach (uint c in s.GetChildren(dirId))
                if (s.IsLive(c) && !s.IsDir(c)) list.Add(c);
            return SortNodes(list);
        }
        if (!IsNodeLive(key) || !s.IsDir(key)) return [];
        uint d = s.DirIdOf[key];
        if (d == NodeStore.None) return [];
        int files = 0, counted = 0;
        long size = 0, alloc = 0, mtime = 0;
        foreach (uint c in s.GetChildren(d))
        {
            if (!s.IsLive(c)) continue;
            if (s.IsDir(c) || _filesInTree) { list.Add(c); continue; }
            files++;
            if (!s.IsCounted(c)) continue;
            counted++;
            size += s.Size[c];
            alloc += s.Alloc[c];
            if (s.MTime[c] > mtime) mtime = s.MTime[c];
        }
        if (files > 0)
        {
            _pseudo[d] = new PseudoInfo(d, files, size, alloc, mtime, counted);
            list.Add(PseudoKeyOf(d));
        }
        return SortNodes(list);
    }

    private static PseudoInfo Aggregate(NodeStore s, uint dirId)
    {
        int files = 0, counted = 0;
        long size = 0, alloc = 0, mtime = 0;
        foreach (uint c in s.GetChildren(dirId))
        {
            if (!s.IsLive(c) || s.IsDir(c)) continue;
            files++;
            if (!s.IsCounted(c)) continue;
            counted++;
            size += s.Size[c];
            alloc += s.Alloc[c];
            if (s.MTime[c] > mtime) mtime = s.MTime[c];
        }
        return new PseudoInfo(dirId, files, size, alloc, mtime, counted);
    }

    private struct Entry
    {
        public long Key;
        public uint Node;
        public byte Group;
    }

    private uint[] SortNodes(List<uint> nodes)
    {
        var s = Store!;
        var col = _sort.Column;
        bool textual = col is TreeColumn.Name or TreeColumn.FullPath or TreeColumn.Extension;
        var entries = new Entry[nodes.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            uint n = nodes[i];
            bool pseudo = IsPseudo(n);
            byte group = 0;
            if (textual || col == TreeColumn.Attributes)
                group = pseudo ? (byte)2 : (s.IsDir(n) ? (byte)0 : (byte)1);
            entries[i] = new Entry { Node = n, Group = group, Key = textual ? 0 : SortKey(n, col) };
        }
        bool desc = _sort.Descending;
        Comparison<Entry> cmp = (a, b) =>
        {
            if (a.Group != b.Group) return a.Group.CompareTo(b.Group); // folders, files, then "[N files]"
            int c;
            if (col == TreeColumn.Extension)
            {
                c = string.CompareOrdinal(ExtOf(s, a.Node), ExtOf(s, b.Node));
                if (c == 0) c = CompareNames(s, a.Node, b.Node);
            }
            else if (textual) c = CompareNames(s, a.Node, b.Node);
            else c = a.Key.CompareTo(b.Key);
            if (desc) c = -c;
            if (c == 0 && !textual) c = CompareNames(s, a.Node, b.Node);
            if (c == 0) c = a.Node.CompareTo(b.Node);
            return c;
        };
        Array.Sort(entries, cmp);
        var result = new uint[entries.Length];
        for (int i = 0; i < result.Length; i++) result[i] = entries[i].Node;
        return result;
    }

    /// <summary>
    /// JIT-compiles the row sort off the UI thread (startup warm-up): <c>Array.Sort</c> over the private
    /// <see cref="Entry"/> struct is a CoreLib generic instantiation ReadyToRun cannot precompile, and above 16 children
    /// it switches to introsort, whose methods were otherwise compiled on the UI thread by the first 1 Hz re-sort.
    /// </summary>
    internal static void WarmUpSort()
    {
        var entries = new Entry[64];
        for (int i = 0; i < entries.Length; i++)
            entries[i] = new Entry { Node = (uint)i, Key = (i * 7919L) % 61, Group = (byte)(i % 3) };
        bool desc = true;
        Array.Sort(entries, (a, b) =>
        {
            if (a.Group != b.Group) return a.Group.CompareTo(b.Group);
            int c = a.Key.CompareTo(b.Key);
            if (desc) c = -c;
            return c != 0 ? c : a.Node.CompareTo(b.Node);
        });
    }

    private long SortKey(uint key, TreeColumn col)
    {
        var s = Store!;
        bool pseudo = IsPseudo(key);
        return col switch
        {
            TreeColumn.Size => MetricOf(key, MetricKind.Size),
            TreeColumn.Allocated => MetricOf(key, MetricKind.Allocated),
            TreeColumn.PercentParent => CountedMetricOf(key, _metric), // the share the column shows
            TreeColumn.Files => MetricOf(key, MetricKind.Files),
            TreeColumn.Folders => pseudo ? 0 : s.GetDirCount(key),
            TreeColumn.LastModified => pseudo ? GetPseudoInfo(DirOfPseudo(key)).LatestMTime : s.GetLatestMTime(key),
            TreeColumn.Attributes => pseudo ? 0 : s.Attr[key],
            TreeColumn.LinkCount => pseudo ? 0 : s.LinkCount[key],
            _ => 0,
        };
    }

    private static string ExtOf(NodeStore s, uint node) =>
        IsPseudo(node) || s.IsDir(node) ? "" : s.Extensions.GetName(s.ExtId[node]);

    private static int CompareNames(NodeStore s, uint a, uint b)
    {
        bool pa = IsPseudo(a), pb = IsPseudo(b);
        if (pa || pb) return pa == pb ? 0 : (pa ? 1 : -1);
        return s.GetName(a).CompareTo(s.GetName(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>DFS over expanded keys below <paramref name="key"/> (not including it). False if <paramref name="maxRows"/> was exceeded.</summary>
    private bool Emit(uint key, int depth, RowBuffer dst, int maxRows)
    {
        if (!_expanded.Contains(key)) return true;
        var stack = new Stack<(uint[] Children, int Index, int Depth)>();
        stack.Push((GetDisplayChildren(key), 0, depth));
        while (stack.Count > 0)
        {
            var (ch, idx, d) = stack.Pop();
            if (idx >= ch.Length) continue;
            uint c = ch[idx];
            stack.Push((ch, idx + 1, d));
            dst.Add(c, d);
            if (dst.Count > maxRows) return false;
            if (_expanded.Contains(c)) stack.Push((GetDisplayChildren(c), 0, d + 1));
        }
        return true;
    }

    // ---- background builds -------------------------------------------------------------------

    /// <summary>A new list with the same store, root, sort and options (empty expanded set).</summary>
    public RowList CloneConfiguration() => new()
    {
        Store = Store,
        Root = Root,
        _sort = _sort,
        _filesInTree = _filesInTree,
        _metric = _metric,
        Epoch = Epoch,
    };

    /// <summary>
    /// Takes over the rows, expanded set and cache of a list built elsewhere (same store). This list's own sort,
    /// options and epoch win: if they changed while the build ran (header click, mode switch, 1 Hz re-sort), the
    /// adopted expansion is re-emitted with the current configuration instead of silently reverting it.
    /// Caller holds the read lock (a rebuild may be needed).
    /// </summary>
    public void Adopt(RowList other)
    {
        if (!ReferenceEquals(other.Store, Store)) return;
        _expanded = other._expanded;
        if (other._sort == _sort && other._filesInTree == _filesInTree && other._metric == _metric)
        {
            _rows = other._rows;
            _children = other._children;
            _pseudo = other._pseudo;
            _cacheVersion = other._cacheVersion;
            _cacheEpoch = other._cacheEpoch; // a newer Epoch here makes ValidateCache drop it on the next access
            return;
        }
        InvalidateCache();
        Rebuild();
    }

    private sealed class RowBuffer
    {
        public uint[] Keys;
        public ushort[] Depth;
        public int Count;

        public RowBuffer(int capacity)
        {
            Keys = new uint[capacity];
            Depth = new ushort[capacity];
        }

        public void Add(uint key, int depth)
        {
            if (Count == Keys.Length) Grow(Count + 1);
            Keys[Count] = key;
            Depth[Count] = (ushort)Math.Min(depth, ushort.MaxValue);
            Count++;
        }

        public void Insert(int index, RowBuffer src)
        {
            if (src.Count == 0) return;
            if (Count + src.Count > Keys.Length) Grow(Count + src.Count);
            Array.Copy(Keys, index, Keys, index + src.Count, Count - index);
            Array.Copy(Depth, index, Depth, index + src.Count, Count - index);
            Array.Copy(src.Keys, 0, Keys, index, src.Count);
            Array.Copy(src.Depth, 0, Depth, index, src.Count);
            Count += src.Count;
        }

        public void RemoveRange(int index, int count)
        {
            if (count <= 0) return;
            Array.Copy(Keys, index + count, Keys, index, Count - index - count);
            Array.Copy(Depth, index + count, Depth, index, Count - index - count);
            Count -= count;
        }

        private void Grow(int min)
        {
            int cap = Math.Max(min, Keys.Length * 2);
            Array.Resize(ref Keys, cap);
            Array.Resize(ref Depth, cap);
        }
    }
}
