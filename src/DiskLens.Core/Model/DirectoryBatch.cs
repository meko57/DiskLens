using System.Runtime.CompilerServices;
using DiskLens.Core.Memory;

namespace DiskLens.Core.Model;

/// <summary>One enumerated directory entry, staged before publication. Name lives in the batch's char buffer.</summary>
public struct StagedEntry
{
    public int NameStart;
    public int NameLength;
    public uint Attributes;
    public NodeFlags Flags;      // IsDir, Reparse, Compressed, ... (Valid is added on publish)
    public long Size;
    public long Alloc;
    public long MTime;
    public ulong FileId;         // low 64 bits of the file id / NTFS FRN; 0 if unknown
    public uint ReparseTag;      // 0 if none
    public ushort LinkCount;     // 0 = unknown (treated as 1)
}

/// <summary>
/// Reusable per-thread staging buffer for one directory's entries. Fill it while enumerating, then
/// call <see cref="DirectoryPublisher.Publish"/>. Not thread-safe.
/// </summary>
/// <remarks>
/// Entries and names live in native, commit-on-demand memory (never on the GC heap): a huge directory (WinSxS, 30k+
/// entries) no longer leaves megabytes of large-object-heap arrays behind on every worker, and <see cref="Clear"/>
/// decommits whatever a big directory committed beyond <see cref="KeepBytes"/>. The base addresses never move, so a
/// <c>ref</c> returned by <see cref="Add"/> stays valid. Dispose to release the memory early (a finalizer frees it too).
/// </remarks>
public sealed unsafe class DirectoryBatch : IDisposable
{
    /// <summary>Committed bytes per buffer kept by <see cref="Clear"/> (larger commitments are released).</summary>
    public const int KeepBytes = 64 * 1024;
    private const uint EntryCapacity = 1u << 25;   // entries per directory (address space only: 1.9 GB)
    private const uint NameCapacity = 1u << 30;    // name chars per directory (address space only: 2 GB)
    private const uint Step = 64 * 1024;

    private readonly VirtualArray<StagedEntry> _entries = new(EntryCapacity, Step);
    private readonly VirtualArray<char> _names = new(NameCapacity, Step);
    private uint _entryRoom; // committed element counts, cached (single-threaded owner)
    private uint _nameRoom;
    public int Count;
    public int NameUsed;

    /// <summary>The staged entries (<see cref="Count"/> long). The span stays valid while entries are added (fixed base).</summary>
    public Span<StagedEntry> Entries => new(_entries.Pointer, Count);

    /// <summary>Starts a new directory; releases the memory a big previous directory committed.</summary>
    public void Clear()
    {
        Count = 0;
        NameUsed = 0;
        if (_entries.CommittedBytes > 4 * KeepBytes)
        {
            _entries.Trim((uint)(KeepBytes / sizeof(StagedEntry)));
            _entryRoom = _entries.CommittedCount;
        }
        if (_names.CommittedBytes > 4 * KeepBytes)
        {
            _names.Trim(KeepBytes / sizeof(char));
            _nameRoom = _names.CommittedCount;
        }
    }

    /// <summary>Adds an entry; returns a reference so the caller can set the remaining fields.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref StagedEntry Add(ReadOnlySpan<char> name)
    {
        if ((uint)Count >= _entryRoom) GrowEntries();
        if ((uint)(NameUsed + name.Length) > _nameRoom) GrowNames(name.Length);
        name.CopyTo(new Span<char>(_names.Pointer + NameUsed, name.Length));
        ref StagedEntry e = ref _entries.Pointer[Count++];
        e = default;
        e.NameStart = NameUsed;
        e.NameLength = name.Length;
        NameUsed += name.Length;
        return ref e;
    }

    public ReadOnlySpan<char> NameOf(in StagedEntry e) => new(_names.Pointer + e.NameStart, e.NameLength);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowEntries()
    {
        _entries.EnsureCommitted((uint)Count + 1);
        _entryRoom = _entries.CommittedCount;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowNames(int length)
    {
        _names.EnsureCommitted((uint)(NameUsed + length));
        _nameRoom = _names.CommittedCount;
    }

    public void Dispose()
    {
        _entries.Dispose();
        _names.Dispose();
        _entryRoom = 0;
        _nameRoom = 0;
        Count = 0;
        NameUsed = 0;
    }
}

/// <summary>Result of publishing a directory: the DirIds of its sub-directories, in entry order.</summary>
public readonly struct PublishResult
{
    public readonly uint FirstNode;
    public readonly uint FirstChildDir;
    public readonly int SubdirCount;

    public PublishResult(uint firstNode, uint firstChildDir, int subdirCount)
    {
        FirstNode = firstNode;
        FirstChildDir = firstChildDir;
        SubdirCount = subdirCount;
    }
}

/// <summary>
/// Publishes a fully enumerated directory into a <see cref="NodeStore"/> using the lock-free protocol.
/// Shared by every directory-walking engine so the concurrency rules live in one place.
/// </summary>
public static class DirectoryPublisher
{
    /// <summary>
    /// Writes all staged entries as children of <paramref name="dirId"/>, propagates the directory's local
    /// sums to its ancestors, registers the pending tokens of the new sub-directories and drops the
    /// directory's own token. Sub-directory rows get DirIds <c>FirstChildDir .. FirstChildDir+SubdirCount-1</c>
    /// in entry order; schedule them after this returns.
    /// </summary>
    /// <param name="dedupHardLinks">Claim each file's <see cref="StagedEntry.FileId"/> in <see cref="NodeStore.Frn"/>;
    /// later sightings become <see cref="NodeFlags.HardLinkSecondary"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static PublishResult Publish(NodeStore store, uint dirId, DirectoryBatch batch, NameStore.Writer names, bool dedupHardLinks)
    {
        var dirs = store.Dirs;
        int n = batch.Count;
        uint parentNode = dirs.Node[dirId];
        if (n == 0)
        {
            Aggregator.CompleteOne(dirs, dirId);
            return new PublishResult(NodeStore.None, NodeStore.None, 0);
        }

        Span<StagedEntry> entries = batch.Entries;
        int subdirs = 0;
        for (int i = 0; i < n; i++)
            if ((entries[i].Flags & NodeFlags.IsDir) != 0) subdirs++;

        uint first = store.ReserveNodes(n);
        uint childStart = store.Children.Reserve(n);
        uint firstDir = subdirs > 0 ? dirs.Reserve(subdirs) : NodeStore.None;
        var slots = store.Children.Slots;
        FrnMap? frn = dedupHardLinks ? store.Frn : null;

        long size = 0, alloc = 0, maxMtime = 0;
        int files = 0;
        uint nextDir = firstDir;

        try
        {
        for (int i = 0; i < n; i++)
        {
            ref StagedEntry e = ref entries[i];
            uint node = first + (uint)i;
            ReadOnlySpan<char> name = batch.NameOf(e);
            uint nameOff = names.Append(name);
            bool isDir = (e.Flags & NodeFlags.IsDir) != 0;
            NodeFlags flags = e.Flags;
            uint myDir = NodeStore.None;
            ushort ext = ExtensionTable.NoExtension;

            if (isDir)
            {
                myDir = nextDir++;
                dirs.Node[myDir] = node;
                dirs.ParentDir[myDir] = dirId;
                dirs.Frn[myDir] = e.FileId;
                dirs.Pending[myDir] = 1;
            }
            else
            {
                ext = store.Extensions.GetOrAddForFileName(name);
                if (frn != null && e.FileId != 0 && !frn.TryClaim(e.FileId, node, out uint owner))
                {
                    flags |= NodeFlags.HardLinkSecondary;
                    store.HardLinks.Add(e.FileId & FrnMap.RecordMask, owner, node);
                }
            }

            if (e.ReparseTag != 0) store.ReparseTags[node] = e.ReparseTag;

            store.WriteNode(node, parentNode, nameOff, Math.Min(name.Length, NameStore.MaxNameLength), ext,
                e.Attributes, flags, myDir, e.Size, e.Alloc, e.MTime, e.LinkCount == 0 ? (ushort)1 : e.LinkCount);
            slots[childStart + (uint)i] = node;

            if (!isDir && (flags & NodeFlags.HardLinkSecondary) == 0)
            {
                size += e.Size;
                alloc += e.Alloc;
                files++;
                if (e.MTime > maxMtime) maxMtime = e.MTime;
            }
        }
        }
        catch
        {
            // Exception safety (e.g. OOM while committing names/FrnMap): tombstone every reserved node so linear passes
            // (stats, top-N, search) never count half-published, unlinked entries. The directory itself stays unpublished
            // (ChildCount 0, its pending token still held) — the caller must MarkFailed/MarkSkipped it.
            for (uint k = 0; k < (uint)n; k++)
                Volatile.Write(ref store.Flags[first + k], (ushort)(NodeFlags.Valid | NodeFlags.Deleted));
            throw;
        }

        dirs.ChildStart[dirId] = childStart;
        dirs.ChildCap[dirId] = (uint)n;
        Volatile.Write(ref dirs.ChildCount[dirId], (uint)n);

        if (subdirs > 0) Interlocked.Add(ref dirs.Pending[dirId], subdirs);
        Aggregator.PropagateUp(dirs, dirId, size, alloc, files, subdirs, 0);
        Aggregator.PropagateMaxMTime(dirs, dirId, maxMtime);
        Aggregator.CompleteOne(dirs, dirId);
        return new PublishResult(first, firstDir, subdirs);
    }

    /// <summary>
    /// Marks a sub-directory that could not be enumerated: sets Inaccessible (or Partial), counts the
    /// error up the tree and drops its pending token.
    /// </summary>
    public static void MarkFailed(NodeStore store, uint dirId, bool inaccessible)
    {
        uint node = store.Dirs.Node[dirId];
        store.SetFlags(node, inaccessible ? NodeFlags.Inaccessible : NodeFlags.Partial);
        if (inaccessible) Aggregator.PropagateUp(store.Dirs, dirId, 0, 0, 0, 0, 1);
        Aggregator.CompleteOne(store.Dirs, dirId);
    }

    /// <summary>Marks a directory as intentionally not descended (mount point, skipped cloud folder, cancelled).</summary>
    public static void MarkSkipped(NodeStore store, uint dirId, NodeFlags flag = NodeFlags.Partial)
    {
        store.SetFlags(store.Dirs.Node[dirId], flag);
        Aggregator.CompleteOne(store.Dirs, dirId);
    }
}
