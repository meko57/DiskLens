using DiskLens.Core.Memory;

namespace DiskLens.Core.Model;

/// <summary>
/// Per-directory data, one array per field (avoids false sharing between fields that are updated
/// concurrently with Interlocked during a scan). Index = DirId.
/// </summary>
/// <remarks>
/// Totals are recursive and include the directory's own Size/Alloc:
/// <list type="bullet">
/// <item><c>TotSize/TotAlloc</c>: own + every counted file + every child directory's totals.</item>
/// <item><c>Files</c>: counted files below (hard-link secondaries and deleted nodes excluded).</item>
/// <item><c>Dirs</c>: directories below (not counting itself).</item>
/// <item><c>Errors</c>: inaccessible directories at or below (itself included).</item>
/// <item><c>LatestMTime</c>: max last-write FILETIME of files below ("Last Modified" semantics).</item>
/// <item><c>Pending</c>: 1 (own enumeration) + child directories not yet complete. 0 = subtree complete.</item>
/// </list>
/// </remarks>
public sealed class DirTable : IDisposable
{
    public readonly VirtualArray<uint> Node;
    public readonly VirtualArray<uint> ParentDir;
    public readonly VirtualArray<uint> ChildStart;
    public readonly VirtualArray<uint> ChildCount;
    public readonly VirtualArray<uint> ChildCap;
    public readonly VirtualArray<ulong> Frn;
    public readonly VirtualArray<long> TotSize;
    public readonly VirtualArray<long> TotAlloc;
    public readonly VirtualArray<uint> Files;
    public readonly VirtualArray<uint> Dirs;
    public readonly VirtualArray<uint> Errors;
    public readonly VirtualArray<long> LatestMTime;
    public readonly VirtualArray<int> Pending;

    private int _count;

    public DirTable(uint capacity = 1u << 26)
    {
        Node = new(capacity);
        ParentDir = new(capacity);
        ChildStart = new(capacity);
        ChildCount = new(capacity);
        ChildCap = new(capacity);
        Frn = new(capacity);
        TotSize = new(capacity);
        TotAlloc = new(capacity);
        Files = new(capacity);
        Dirs = new(capacity);
        Errors = new(capacity);
        LatestMTime = new(capacity);
        Pending = new(capacity);
    }

    /// <summary>Number of reserved directory rows (some may still be under construction).</summary>
    public uint Count => (uint)Volatile.Read(ref _count);

    /// <summary>Rows that are committed in every array (safe bound for linear passes).</summary>
    public uint ReadableCount
    {
        get
        {
            uint n = Count;
            n = Math.Min(n, Node.CommittedCount);
            n = Math.Min(n, Pending.CommittedCount);
            n = Math.Min(n, TotSize.CommittedCount);
            n = Math.Min(n, LatestMTime.CommittedCount);
            return n;
        }
    }

    public long CommittedBytes =>
        Node.CommittedBytes + ParentDir.CommittedBytes + ChildStart.CommittedBytes + ChildCount.CommittedBytes +
        ChildCap.CommittedBytes + Frn.CommittedBytes + TotSize.CommittedBytes + TotAlloc.CommittedBytes +
        Files.CommittedBytes + Dirs.CommittedBytes + Errors.CommittedBytes + LatestMTime.CommittedBytes +
        Pending.CommittedBytes;

    /// <summary>Reserves <paramref name="count"/> directory rows (thread-safe); rows are zero-filled.</summary>
    public uint Reserve(int count)
    {
        if (count == 0) return 0;
        uint end = (uint)Interlocked.Add(ref _count, count);
        uint first = end - (uint)count;
        Node.EnsureCommitted(end);
        ParentDir.EnsureCommitted(end);
        ChildStart.EnsureCommitted(end);
        ChildCount.EnsureCommitted(end);
        ChildCap.EnsureCommitted(end);
        Frn.EnsureCommitted(end);
        TotSize.EnsureCommitted(end);
        TotAlloc.EnsureCommitted(end);
        Files.EnsureCommitted(end);
        Dirs.EnsureCommitted(end);
        Errors.EnsureCommitted(end);
        LatestMTime.EnsureCommitted(end);
        Pending.EnsureCommitted(end);
        return first;
    }

    /// <summary>Decommits every array beyond <see cref="Count"/> rows (no concurrent <see cref="Reserve"/>). Returns the bytes released.</summary>
    public long Trim()
    {
        uint n = Count;
        return Node.Trim(n) + ParentDir.Trim(n) + ChildStart.Trim(n) + ChildCount.Trim(n) + ChildCap.Trim(n) + Frn.Trim(n) +
               TotSize.Trim(n) + TotAlloc.Trim(n) + Files.Trim(n) + Dirs.Trim(n) + Errors.Trim(n) + LatestMTime.Trim(n) +
               Pending.Trim(n);
    }

    public void Dispose()
    {
        Node.Dispose(); ParentDir.Dispose(); ChildStart.Dispose(); ChildCount.Dispose(); ChildCap.Dispose();
        Frn.Dispose(); TotSize.Dispose(); TotAlloc.Dispose(); Files.Dispose(); Dirs.Dispose();
        Errors.Dispose(); LatestMTime.Dispose(); Pending.Dispose();
    }
}
