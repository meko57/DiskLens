using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DiskLens.Core.Memory;
using DiskLens.Core.Scanning;

namespace DiskLens.Core.Model;

public enum StorePhase
{
    Scanning = 0,
    Finalizing = 1,
    Complete = 2,
    /// <summary>Live watcher lost events (journal wrapped, overflow); a rescan is recommended.</summary>
    Stale = 3,
}

/// <summary>
/// Struct-of-arrays tree of scanned nodes. <c>NodeId</c> is a stable u32 index; node 0 is the root
/// (its name is the full root path). Directories additionally own a <see cref="DirTable"/> row.
/// </summary>
/// <remarks>
/// <para><b>Publication protocol (scan writers, lock-free):</b> reserve ids → write every field →
/// write <see cref="Flags"/> including <see cref="NodeFlags.Valid"/> with <c>Volatile.Write</c> →
/// fill the child block → write <c>ChildStart</c> → <c>Volatile.Write(ChildCount)</c>.
/// Readers <c>Volatile.Read(ChildCount)</c> before reading the block. Linear passes must stay below
/// <see cref="ReadableNodeCount"/> and skip nodes without <c>Valid</c> or with <c>Deleted</c>.</para>
/// <para><b>Lock:</b> UI/readers take <see cref="Lock"/> for reading (UI uses <c>TryEnterReadLock(0)</c>);
/// finalize swaps and live-update batches take it for writing. Scan writers never take it.</para>
/// </remarks>
public sealed class NodeStore : IDisposable
{
    public const uint None = uint.MaxValue;
    public const uint RootNode = 0;
    public const uint RootDir = 0;
    public const uint DefaultNodeCapacity = 1u << 28;

    // ---- node arrays -------------------------------------------------------------------------
    public readonly VirtualArray<uint> Parent;
    public readonly VirtualArray<uint> NameOff;
    public readonly VirtualArray<ushort> NameLen;
    public readonly VirtualArray<ushort> ExtId;
    public readonly VirtualArray<uint> Attr;
    public readonly VirtualArray<ushort> Flags;
    public readonly VirtualArray<uint> DirIdOf;
    public readonly VirtualArray<long> Size;
    public readonly VirtualArray<long> Alloc;
    public readonly VirtualArray<long> MTime;
    /// <summary>Hard-link count per node, stored sparsely (only counts other than 1). Indexer: <c>LinkCount[node]</c>.</summary>
    public readonly LinkCountTable LinkCount = new();

    // ---- side structures ---------------------------------------------------------------------
    public readonly DirTable Dirs;
    public readonly NameStore Names;
    public readonly ExtensionTable Extensions = new();
    public readonly HardLinkIndex HardLinks = new();
    /// <summary>NodeId → reparse tag, for nodes with <see cref="NodeFlags.Reparse"/>.</summary>
    public readonly ReparseTagTable ReparseTags = new();
    /// <summary>NodeId → mount-point target (e.g. <c>\\?\Volume{...}\</c> or "E:\").</summary>
    public readonly ConcurrentDictionary<uint, string> MountTargets = new();
    /// <summary>NodeId → ADS (logical bytes, stream count); MFT engine only.</summary>
    public readonly ConcurrentDictionary<uint, (long Bytes, int Count)> AdsInfo = new();

    /// <summary>Reader/writer lock: see class remarks.</summary>
    public readonly ReaderWriterLockSlim Lock = new(LockRecursionPolicy.NoRecursion);

    private ChildPool _children;
    private FrnMap? _frn;
    private int _nodeCount;
    private long _version;
    private int _phase;
    private uint _scanRoot;

    public NodeStore(string rootPath, uint nodeCapacity = DefaultNodeCapacity)
    {
        RootPath = rootPath;
        Parent = new(nodeCapacity);
        NameOff = new(nodeCapacity);
        NameLen = new(nodeCapacity);
        ExtId = new(nodeCapacity);
        Attr = new(nodeCapacity);
        Flags = new(nodeCapacity);
        DirIdOf = new(nodeCapacity);
        Size = new(nodeCapacity);
        Alloc = new(nodeCapacity);
        MTime = new(nodeCapacity);
        Dirs = new DirTable(Math.Max(1024u, nodeCapacity / 4));
        Names = new NameStore();
        _children = new ChildPool(Math.Max(1024u, nodeCapacity * 2));
    }

    /// <summary>Full path of node 0 (e.g. <c>C:\</c> or <c>D:\Projects</c>).</summary>
    public string RootPath { get; }

    /// <summary>Volume of the root (set by the engine).</summary>
    public VolumeInfo? Volume { get; set; }

    /// <summary>Name of the engine that produced the store ("MFT", "Dir", "Reference").</summary>
    public string EngineName { get; set; } = "";

    /// <summary>Whether hard-link secondaries are excluded from totals (scan option).</summary>
    public bool CountHardLinksOnce { get; set; } = true;

    /// <summary>The node the user asked to scan (node 0 for the directory engine; a folder inside the volume for MFT).</summary>
    public uint ScanRoot { get => Volatile.Read(ref _scanRoot); set => Volatile.Write(ref _scanRoot, value); }

    public ChildPool Children => Volatile.Read(ref _children);

    /// <summary>Record-number map (NTFS only).</summary>
    public FrnMap? Frn { get => Volatile.Read(ref _frn); set => Volatile.Write(ref _frn, value); }

    public StorePhase Phase { get => (StorePhase)Volatile.Read(ref _phase); set => Volatile.Write(ref _phase, (int)value); }

    /// <summary>Monotonic version; bumped after every visible mutation (finalize, live batch).</summary>
    public long Version => Volatile.Read(ref _version);

    public long BumpVersion() => Interlocked.Increment(ref _version);

    /// <summary>Reserved node count (some nodes may still be under construction).</summary>
    public uint NodeCount => (uint)Volatile.Read(ref _nodeCount);

    /// <summary>Upper bound for linear passes: reserved AND committed in every node array.</summary>
    public uint ReadableNodeCount
    {
        get
        {
            uint n = NodeCount;
            n = Math.Min(n, Parent.CommittedCount);
            n = Math.Min(n, Flags.CommittedCount);
            n = Math.Min(n, Size.CommittedCount);
            n = Math.Min(n, MTime.CommittedCount);
            n = Math.Min(n, NameLen.CommittedCount);
            n = Math.Min(n, NameOff.CommittedCount);
            n = Math.Min(n, ExtId.CommittedCount);
            n = Math.Min(n, Attr.CommittedCount);
            n = Math.Min(n, DirIdOf.CommittedCount);
            n = Math.Min(n, Alloc.CommittedCount);
            return n;
        }
    }

    // ---- reservation & writing -----------------------------------------------------------------

    /// <summary>Reserves <paramref name="count"/> consecutive node ids (thread-safe) and commits their memory.</summary>
    public uint ReserveNodes(int count)
    {
        uint end = (uint)Interlocked.Add(ref _nodeCount, count);
        uint first = end - (uint)count;
        Parent.EnsureCommitted(end);
        NameOff.EnsureCommitted(end);
        NameLen.EnsureCommitted(end);
        ExtId.EnsureCommitted(end);
        Attr.EnsureCommitted(end);
        Flags.EnsureCommitted(end);
        DirIdOf.EnsureCommitted(end);
        Size.EnsureCommitted(end);
        Alloc.EnsureCommitted(end);
        MTime.EnsureCommitted(end);
        return first;
    }

    /// <summary>Writes every field of a freshly reserved node and publishes it (Flags|Valid written last).</summary>
    /// <remarks>A link count of 1 is not stored (it is the default of <see cref="LinkCount"/>), so this is for new nodes;
    /// change the count of an existing node through <see cref="LinkCount"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteNode(uint id, uint parent, uint nameOff, int nameLen, ushort extId, uint attr,
        NodeFlags flags, uint dirId, long size, long alloc, long mtime, ushort linkCount = 1)
    {
        Parent[id] = parent;
        NameOff[id] = nameOff;
        NameLen[id] = (ushort)nameLen;
        ExtId[id] = extId;
        Attr[id] = attr;
        DirIdOf[id] = dirId;
        Size[id] = size;
        Alloc[id] = alloc;
        MTime[id] = mtime;
        if (linkCount != 1) LinkCount.Set(id, linkCount);
        Volatile.Write(ref Flags[id], (ushort)(flags | NodeFlags.Valid));
    }

    /// <summary>Atomically sets or clears flag bits on a published node.</summary>
    public void SetFlags(uint node, NodeFlags set, NodeFlags clear = NodeFlags.None)
    {
        ref ushort f = ref Flags[node];
        ushort cur, next;
        do
        {
            cur = Volatile.Read(ref f);
            next = (ushort)((cur & ~(ushort)clear) | (ushort)set);
        } while (Interlocked.CompareExchange(ref f, next, cur) != cur);
    }

    /// <summary>
    /// Creates node 0 / dir 0 for <see cref="RootPath"/>. Must be called once, before any other node.
    /// <c>Pending[0]</c> starts at 1 (the root's own enumeration).
    /// </summary>
    public void CreateRoot(uint attr = Interop.FileAttr.Directory, long mtime = 0, NodeFlags extraFlags = NodeFlags.None, ulong frn = 0)
    {
        if (NodeCount != 0) throw new InvalidOperationException("Root already created.");
        uint node = ReserveNodes(1);
        uint dir = Dirs.Reserve(1);
        uint nameOff = Names.Append(RootPath);
        Dirs.Node[dir] = node;
        Dirs.ParentDir[dir] = None;
        Dirs.Frn[dir] = frn;
        Dirs.Pending[dir] = 1;
        WriteNode(node, None, nameOff, Math.Min(RootPath.Length, NameStore.MaxNameLength), ExtensionTable.NoExtension,
            attr | Interop.FileAttr.Directory, NodeFlags.IsDir | extraFlags, dir, 0, 0, mtime);
        ScanRoot = node;
    }

    // ---- accessors -----------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public NodeFlags GetFlags(uint node) => (NodeFlags)Volatile.Read(ref Flags[node]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsDir(uint node) => (Flags[node] & (ushort)NodeFlags.IsDir) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsLive(uint node)
    {
        ushort f = Volatile.Read(ref Flags[node]);
        return (f & (ushort)NodeFlags.Valid) != 0 && (f & (ushort)NodeFlags.Deleted) == 0;
    }

    /// <summary>True when the node's own size counts toward its ancestors' totals.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCounted(uint node)
    {
        ushort f = Volatile.Read(ref Flags[node]);
        return (f & (ushort)NodeFlags.Valid) != 0 &&
               (f & (ushort)(NodeFlags.Deleted | NodeFlags.HardLinkSecondary)) == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<char> GetName(uint node) => Names.Get(NameOff[node], NameLen[node] & 0x7FFF);

    public string GetNameString(uint node) => new(GetName(node));

    /// <summary>Recursive logical size (directories) or own size (files).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetTotalSize(uint node)
    {
        uint d = DirIdOf[node];
        return IsDir(node) && d != None ? Volatile.Read(ref Dirs.TotSize[d]) : Size[node];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetTotalAlloc(uint node)
    {
        uint d = DirIdOf[node];
        return IsDir(node) && d != None ? Volatile.Read(ref Dirs.TotAlloc[d]) : Alloc[node];
    }

    /// <summary>Files below a directory, or 1 for a counted file (0 for secondary/deleted).</summary>
    public long GetFileCount(uint node)
    {
        uint d = DirIdOf[node];
        if (IsDir(node) && d != None) return Volatile.Read(ref Dirs.Files[d]);
        return IsCounted(node) ? 1 : 0;
    }

    public long GetDirCount(uint node)
    {
        uint d = DirIdOf[node];
        return IsDir(node) && d != None ? Volatile.Read(ref Dirs.Dirs[d]) : 0;
    }

    /// <summary>Latest modification time below a directory (or the file's own mtime).</summary>
    public long GetLatestMTime(uint node)
    {
        uint d = DirIdOf[node];
        return IsDir(node) && d != None ? Volatile.Read(ref Dirs.LatestMTime[d]) : MTime[node];
    }

    /// <summary>True while the directory subtree is still being scanned.</summary>
    public bool IsPending(uint node)
    {
        uint d = DirIdOf[node];
        return IsDir(node) && d != None && Volatile.Read(ref Dirs.Pending[d]) > 0;
    }

    /// <summary>Children of directory <paramref name="dirId"/> (published entries only). Hold the read lock.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<uint> GetChildren(uint dirId)
    {
        uint count = Volatile.Read(ref Dirs.ChildCount[dirId]);
        if (count == 0) return default;
        uint start = Dirs.ChildStart[dirId];
        return Children.Slots.AsSpan(start, (int)count);
    }

    /// <summary>Children of <paramref name="node"/> or empty for files.</summary>
    public ReadOnlySpan<uint> GetChildrenOfNode(uint node)
    {
        if (!IsDir(node)) return default;
        uint d = DirIdOf[node];
        return d == None ? default : GetChildren(d);
    }

    /// <summary>Approximate committed memory of the node arrays, directory table, child pool, names, FRN map and link counts, in bytes.</summary>
    public long CommittedBytes =>
        Parent.CommittedBytes + NameOff.CommittedBytes + NameLen.CommittedBytes + ExtId.CommittedBytes +
        Attr.CommittedBytes + Flags.CommittedBytes + DirIdOf.CommittedBytes + Size.CommittedBytes +
        Alloc.CommittedBytes + MTime.CommittedBytes + LinkCount.AllocatedBytes +
        Dirs.CommittedBytes + Names.CommittedBytes + Children.CommittedBytes + (Frn?.CommittedBytes ?? 0);

    /// <summary>
    /// Releases over-provisioned memory once the store stops growing (end of a scan): decommits every native array beyond
    /// its used length (the reservations stay, so later growth works). Returns the bytes released. <b>Caller holds the
    /// write lock</b> and no scan writer is running (readers stay below the logical counts, but <see cref="FrnMap.Get"/>
    /// reads up to the committed length). The side tables shrink on their own: <see cref="LinkCountTable.Trim"/>,
    /// <see cref="HardLinkIndex.Compact"/>.
    /// </summary>
    public long TrimExcess()
    {
        uint n = NodeCount;
        long released = Parent.Trim(n) + NameOff.Trim(n) + NameLen.Trim(n) + ExtId.Trim(n) + Attr.Trim(n) + Flags.Trim(n) +
                        DirIdOf.Trim(n) + Size.Trim(n) + Alloc.Trim(n) + MTime.Trim(n);
        released += Dirs.Trim() + Names.Trim() + Children.Trim() + (Frn?.Trim() ?? 0);
        return released;
    }

    /// <summary>Replaces the child pool (finalize / compaction). Caller must hold the write lock.</summary>
    internal ChildPool SwapChildren(ChildPool next) => Interlocked.Exchange(ref _children, next);

    private int _disposed;

    /// <summary>True after <see cref="Dispose"/> started (diagnostics for lease bugs; reading a disposed store crashes).</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Parent.Dispose(); NameOff.Dispose(); NameLen.Dispose(); ExtId.Dispose(); Attr.Dispose();
        Flags.Dispose(); DirIdOf.Dispose(); Size.Dispose(); Alloc.Dispose(); MTime.Dispose();
        Dirs.Dispose(); Names.Dispose(); Children.Dispose(); Frn?.Dispose(); HardLinks.Dispose();
        Lock.Dispose();
    }
}
