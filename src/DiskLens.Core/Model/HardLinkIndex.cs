using System.Runtime.InteropServices;
using DiskLens.Core.Memory;

namespace DiskLens.Core.Model;

/// <summary>FileId → every link node, only for files seen with more than one link (thread-safe).</summary>
/// <remarks>
/// <para>Compact layout. Scan-time <see cref="Add"/> calls only append <c>(fileId, node)</c> pairs to a native log (no
/// per-group objects). The first read (or <see cref="Compact"/>) freezes the log into two exactly sized parallel arrays
/// sorted by file id: the members of a group are contiguous and keep their insertion order, removed members become
/// tombstones. That is ~12 bytes per link instead of a dictionary entry plus a <see cref="List{T}"/> and its array per
/// group. Groups added or changed after the freeze (live updates) move to a small dictionary.</para>
/// <para>Reverse lookup (<see cref="TryGetGroupOf"/>, for live updates): built on first use (or by
/// <see cref="PrepareNodeLookup"/>) as one exactly sized array of the frozen members sorted by node (8 bytes per
/// link) with a one-bit-per-node filter in front of it, plus a node → file id dictionary for the members of the live
/// groups. About 2 MB for a system volume (~200k links, ~3M nodes).</para>
/// <para>Every method takes an internal lock; results are copies.</para>
/// </remarks>
public sealed class HardLinkIndex : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct LogEntry
    {
        public ulong FileId;
        public uint Node;
    }

    /// <summary>Receives one group: its file id and its members (valid only during the call).</summary>
    public delegate void GroupVisitor<TState>(ref TState state, ulong fileId, ReadOnlySpan<uint> members);

    private const uint LogCapacity = 1u << 28;

    private readonly Lock _lock = new();
    private VirtualArray<LogEntry>? _log;
    private uint _logCount;
    private bool _frozen;
    // Frozen part: sorted by key; a group is the run of equal keys; tombstoned members hold NodeStore.None.
    private ulong[] _keys = [];
    private uint[] _nodes = [];
    // Groups created or modified after the freeze (their frozen run, if any, is fully tombstoned).
    private Dictionary<ulong, List<uint>>? _live;
    private int _groups;
    // Reverse lookup. Frozen part (built on demand): (node << 32 | position in _keys/_nodes) of every frozen member at
    // build time, sorted; a position tombstoned since then no longer counts. Live part (always maintained): node → file
    // id of a live group holding it; further live groups of the same node (rare: a link whose file id changed) in _liveOfMore.
    private ulong[]? _byNode;
    // One bit per node id up to the largest frozen member at build time: clear = not a frozen member (most nodes; skips
    // the binary search). Never cleared: a set bit only means "search".
    private ulong[] _frozenBits = [];
    private Dictionary<uint, ulong>? _liveOf;
    private List<(uint Node, ulong FileId)>? _liveOfMore;

    /// <summary>Number of groups.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                Freeze();
                return _groups;
            }
        }
    }

    /// <summary>Approximate bytes held (statistics).</summary>
    public long AllocatedBytes
    {
        get
        {
            lock (_lock)
            {
                long b = (_log?.CommittedBytes ?? 0) + _keys.Length * 8L + _nodes.Length * 4L + (_byNode?.Length ?? 0) * 8L +
                         _frozenBits.Length * 8L;
                if (_live != null)
                    foreach (var l in _live.Values) b += 64 + l.Capacity * 4L;
                if (_liveOf != null) b += _liveOf.Count * 28L;
                if (_liveOfMore != null) b += _liveOfMore.Capacity * 16L;
                return b;
            }
        }
    }

    /// <summary>Records that <paramref name="node"/> is another link of <paramref name="fileId"/> whose first link is <paramref name="firstNode"/>.</summary>
    public void Add(ulong fileId, uint firstNode, uint node)
    {
        lock (_lock)
        {
            if (!_frozen)
            {
                var log = _log ??= new VirtualArray<LogEntry>(LogCapacity, 64 * 1024);
                log.EnsureCommitted(_logCount + 2);
                log[_logCount++] = new LogEntry { FileId = fileId, Node = firstNode };
                log[_logCount++] = new LogEntry { FileId = fileId, Node = node };
                return;
            }
            var live = _live ??= new Dictionary<ulong, List<uint>>();
            if (!live.TryGetValue(fileId, out var list))
            {
                if (FindRun(fileId, out int lo, out int hi))
                {
                    // Move the frozen group to the dictionary (insertion order kept) and tombstone its run.
                    list = new List<uint>(hi - lo + 1);
                    for (int i = lo; i < hi; i++)
                    {
                        if (_nodes[i] != NodeStore.None)
                        {
                            list.Add(_nodes[i]);
                            LiveOfAdd(_nodes[i], fileId);
                        }
                        _nodes[i] = NodeStore.None;
                    }
                }
                else
                {
                    list = new List<uint>(2) { firstNode };
                    LiveOfAdd(firstNode, fileId);
                    _groups++;
                }
                live[fileId] = list;
            }
            if (!list.Contains(node))
            {
                list.Add(node);
                LiveOfAdd(node, fileId);
            }
        }
    }

    /// <summary>
    /// The group <paramref name="node"/> is a member of: true with that group's file id, false when it is in no group
    /// (also after its group dissolved). A node in several groups (a link whose file id changed) reports one of them,
    /// a group changed after the freeze first; removing the node from that group reports the next one. O(log links).
    /// </summary>
    public bool TryGetGroupOf(uint node, out ulong fileId)
    {
        lock (_lock)
        {
            Freeze();
            if (_liveOf != null && _liveOf.TryGetValue(node, out fileId)) return true;
            int pos = FindFrozenMember(node);
            if (pos >= 0)
            {
                fileId = _keys[pos];
                return true;
            }
        }
        fileId = 0;
        return false;
    }

    /// <summary><paramref name="node"/> is a member of a group (see <see cref="TryGetGroupOf"/>).</summary>
    public bool IsMember(uint node) => TryGetGroupOf(node, out _);

    /// <summary>
    /// Builds the reverse lookup of <see cref="TryGetGroupOf"/> now (O(links · log links), 8 bytes per link plus one bit
    /// per node id; later calls are free), so its first use, e.g. under a store write lock, does not pay for it.
    /// </summary>
    public void PrepareNodeLookup()
    {
        lock (_lock)
        {
            Freeze();
            BuildNodeLookup();
        }
    }

    public bool TryGetLinks(ulong fileId, out uint[] nodes)
    {
        lock (_lock)
        {
            Freeze();
            if (_live != null && _live.TryGetValue(fileId, out var list))
            {
                nodes = list.ToArray();
                return true;
            }
            if (FindRun(fileId, out int lo, out int hi))
            {
                nodes = Members(lo, hi);
                return true;
            }
        }
        nodes = [];
        return false;
    }

    public void Remove(ulong fileId, uint node)
    {
        lock (_lock)
        {
            Freeze();
            if (_live != null && _live.TryGetValue(fileId, out var list))
            {
                if (list.Remove(node)) LiveOfRemove(node, fileId);
                if (list.Count <= 1)
                {
                    foreach (uint rest in list) LiveOfRemove(rest, fileId);
                    _live.Remove(fileId);
                    _groups--;
                }
                return;
            }
            if (!FindRun(fileId, out int lo, out int hi)) return;
            int remaining = 0;
            for (int i = lo; i < hi; i++)
            {
                if (_nodes[i] == node) _nodes[i] = NodeStore.None;
                else if (_nodes[i] != NodeStore.None) remaining++;
            }
            if (remaining <= 1)
            {
                for (int i = lo; i < hi; i++) _nodes[i] = NodeStore.None;
                _groups--;
            }
        }
    }

    /// <summary>Snapshot of all groups (for finalize-time primary resolution).</summary>
    public KeyValuePair<ulong, uint[]>[] Snapshot()
    {
        lock (_lock)
        {
            Freeze();
            var result = new KeyValuePair<ulong, uint[]>[_groups];
            int n = 0;
            for (int lo = 0; lo < _keys.Length;)
            {
                int hi = RunEnd(lo);
                if (HasMember(lo, hi)) result[n++] = new(_keys[lo], Members(lo, hi));
                lo = hi;
            }
            if (_live != null)
                foreach (var kv in _live) result[n++] = new(kv.Key, kv.Value.ToArray());
            return n == result.Length ? result : result[..n];
        }
    }

    /// <summary>
    /// Visits every group without allocating per group (the hard-link pass over ~100k groups). The visitor runs under
    /// the index lock: it must not call back into this index.
    /// </summary>
    public void ForEachGroup<TState>(ref TState state, GroupVisitor<TState> visitor)
    {
        lock (_lock)
        {
            Freeze();
            uint[] buffer = new uint[16];
            for (int lo = 0; lo < _keys.Length;)
            {
                int hi = RunEnd(lo);
                int c = 0;
                for (int i = lo; i < hi; i++)
                {
                    if (_nodes[i] == NodeStore.None) continue;
                    if (c == buffer.Length) Array.Resize(ref buffer, c * 2);
                    buffer[c++] = _nodes[i];
                }
                if (c > 0) visitor(ref state, _keys[lo], buffer.AsSpan(0, c));
                lo = hi;
            }
            if (_live != null)
                foreach (var kv in _live) visitor(ref state, kv.Key, CollectionsMarshal.AsSpan(kv.Value));
        }
    }

    /// <summary>Total members over all groups.</summary>
    public int MemberCount
    {
        get
        {
            lock (_lock)
            {
                Freeze();
                int c = 0;
                foreach (uint n in _nodes)
                    if (n != NodeStore.None) c++;
                if (_live != null)
                    foreach (var l in _live.Values) c += l.Count;
                return c;
            }
        }
    }

    /// <summary>Freezes the scan-time log now (end of a scan) so its native buffer is released.</summary>
    public void Compact()
    {
        lock (_lock) Freeze();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _log?.Dispose();
            _log = null;
        }
    }

    // ---- frozen part (caller holds the lock) -----------------------------------------------------

    private unsafe void Freeze()
    {
        if (_frozen) return;
        var log = _log;
        if (log == null)
        {
            _frozen = true;
            return;
        }
        int n = (int)_logCount;
        // Native scratch (freed right away): no large managed temporaries next to the finished store. The log is
        // released only once the frozen arrays exist: an out-of-memory failure leaves the index unfrozen and intact.
        // Order = a stable sort by file id: a primitive sort of file ids carrying (log position << 32 | node), then every
        // run of equal ids (one group's sightings: a handful) back into log order. No comparer call per comparison: about
        // twice as fast as sorting (id, position, node) records with a comparer (~230k sightings on a system volume).
        ulong* ids = null, items = null;
        try
        {
            ids = (ulong*)NativeMemory.Alloc((nuint)Math.Max(1, n), sizeof(ulong));
            items = (ulong*)NativeMemory.Alloc((nuint)Math.Max(1, n), sizeof(ulong));
            for (int i = 0; i < n; i++)
            {
                ref LogEntry e = ref log[(uint)i];
                ids[i] = e.FileId;
                items[i] = ((ulong)(uint)i << 32) | e.Node; // positions < LogCapacity (2^28)
            }
            var idSpan = new Span<ulong>(ids, n);
            var itemSpan = new Span<ulong>(items, n);
            idSpan.Sort(itemSpan);

            // Per run: restore log order, drop duplicate members (first occurrence wins) and compact in place:
            // ids[0..m) / items[0..m) become the frozen (file id, node) pairs. Writes never pass the read index.
            int m = 0, groups = 0;
            for (int lo = 0; lo < n;)
            {
                ulong id = ids[lo];
                int hi = lo + 1;
                while (hi < n && ids[hi] == id) hi++;
                if (hi - lo > 1) itemSpan[lo..hi].Sort();
                int start = m;
                for (int i = lo; i < hi; i++)
                {
                    uint node = (uint)items[i];
                    bool dup = false;
                    for (int j = start; j < m; j++)
                    {
                        if ((uint)items[j] != node) continue;
                        dup = true;
                        break;
                    }
                    if (dup) continue;
                    ids[m] = id;
                    items[m] = node;
                    m++;
                }
                groups++;
                lo = hi;
            }
            var keys = new ulong[m];
            var nodes = new uint[m];
            for (int i = 0; i < m; i++)
            {
                keys[i] = ids[i];
                nodes[i] = (uint)items[i];
            }
            _keys = keys;
            _nodes = nodes;
            _groups = groups;
            _frozen = true;
            _log = null;
            _logCount = 0;
            log.Dispose();
        }
        finally
        {
            NativeMemory.Free(ids);
            NativeMemory.Free(items);
        }
    }

    // ---- reverse lookup (caller holds the lock) -------------------------------------------------

    private void BuildNodeLookup()
    {
        if (_byNode != null) return;
        int c = 0;
        uint max = 0;
        foreach (uint n in _nodes)
        {
            if (n == NodeStore.None) continue;
            c++;
            if (n > max) max = n;
        }
        var byNode = new ulong[c];
        ulong[] bits = c == 0 ? [] : new ulong[(max >> 6) + 1];
        c = 0;
        for (int i = 0; i < _nodes.Length; i++)
        {
            uint n = _nodes[i];
            if (n == NodeStore.None) continue;
            byNode[c++] = ((ulong)n << 32) | (uint)i;
            bits[n >> 6] |= 1UL << (int)(n & 63);
        }
        byNode.AsSpan().Sort(); // primitive sort in place: no temporaries
        _frozenBits = bits;
        _byNode = byNode;
    }

    /// <summary>Position in the frozen arrays of a live (not tombstoned) member <paramref name="node"/>, or -1.</summary>
    private int FindFrozenMember(uint node)
    {
        BuildNodeLookup();
        ulong[] bits = _frozenBits;
        uint word = node >> 6;
        if (word >= (uint)bits.Length || (bits[word] & (1UL << (int)(node & 63))) == 0) return -1;
        ulong[] byNode = _byNode!;
        ulong want = (ulong)node << 32;
        int lo = 0, hi = byNode.Length;
        while (lo < hi)
        {
            int mid = (int)((uint)(lo + hi) >> 1);
            if (byNode[mid] < want) lo = mid + 1;
            else hi = mid;
        }
        for (; lo < byNode.Length && (uint)(byNode[lo] >> 32) == node; lo++)
        {
            int pos = (int)(uint)byNode[lo];
            if (_nodes[pos] == node) return pos;
        }
        return -1;
    }

    private void LiveOfAdd(uint node, ulong fileId)
    {
        var map = _liveOf ??= new Dictionary<uint, ulong>();
        if (map.TryAdd(node, fileId) || map[node] == fileId) return;
        var more = _liveOfMore ??= new List<(uint, ulong)>();
        if (!more.Contains((node, fileId))) more.Add((node, fileId));
    }

    private void LiveOfRemove(uint node, ulong fileId)
    {
        if (_liveOf == null || !_liveOf.TryGetValue(node, out ulong cur)) return;
        var more = _liveOfMore;
        if (cur != fileId)
        {
            more?.Remove((node, fileId));
            return;
        }
        _liveOf.Remove(node);
        if (more == null) return;
        for (int i = 0; i < more.Count; i++)
        {
            if (more[i].Node != node) continue;
            _liveOf[node] = more[i].FileId; // the node's next live group
            more.RemoveAt(i);
            return;
        }
    }

    private bool FindRun(ulong fileId, out int lo, out int hi)
    {
        int i = Array.BinarySearch(_keys, fileId);
        if (i < 0)
        {
            lo = hi = 0;
            return false;
        }
        lo = i;
        while (lo > 0 && _keys[lo - 1] == fileId) lo--;
        hi = RunEnd(lo);
        return HasMember(lo, hi);
    }

    private int RunEnd(int lo)
    {
        int hi = lo + 1;
        while (hi < _keys.Length && _keys[hi] == _keys[lo]) hi++;
        return hi;
    }

    private bool HasMember(int lo, int hi)
    {
        for (int i = lo; i < hi; i++)
            if (_nodes[i] != NodeStore.None) return true;
        return false;
    }

    private uint[] Members(int lo, int hi)
    {
        int c = 0;
        for (int i = lo; i < hi; i++)
            if (_nodes[i] != NodeStore.None) c++;
        var r = new uint[c];
        c = 0;
        for (int i = lo; i < hi; i++)
            if (_nodes[i] != NodeStore.None) r[c++] = _nodes[i];
        return r;
    }
}
