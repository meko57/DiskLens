using System.Runtime.CompilerServices;
using DiskLens.Core.Memory;

namespace DiskLens.Core.Model;

/// <summary>
/// NTFS file-record number → NodeId map (flat array indexed by the 48-bit record number).
/// Slots store <c>node + 1</c>; 0 means empty, so freshly committed (zeroed) memory is "empty".
/// Also keeps the 16-bit sequence number per record to detect record reuse (USN live updates).
/// </summary>
public sealed class FrnMap : IDisposable
{
    public const ulong RecordMask = 0x0000_FFFF_FFFF_FFFFUL;

    public readonly VirtualArray<uint> NodePlusOne;
    public readonly VirtualArray<ushort> Seq;
    private long _recordEnd; // highest record ever touched + 1 (for Trim)

    public FrnMap(uint recordCapacity = uint.MaxValue - 1)
    {
        NodePlusOne = new VirtualArray<uint>(recordCapacity);
        Seq = new VirtualArray<ushort>(recordCapacity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint RecordOf(ulong frn) => (uint)(frn & RecordMask);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort SeqOf(ulong frn) => (ushort)(frn >> 48);

    /// <summary>
    /// Atomically claims the record for <paramref name="node"/>. Returns true if this call claimed it;
    /// otherwise returns false and the node that owns it in <paramref name="owner"/>.
    /// </summary>
    public bool TryClaim(ulong frn, uint node, out uint owner)
    {
        uint rec = RecordOf(frn);
        EnsureRecord(rec);
        uint prev = Interlocked.CompareExchange(ref NodePlusOne[rec], node + 1, 0);
        if (prev == 0)
        {
            Seq[rec] = SeqOf(frn);
            owner = node;
            return true;
        }
        owner = prev - 1;
        return false;
    }

    /// <summary>Unconditionally maps the record to <paramref name="node"/> (single writer / under write lock).</summary>
    public void Set(ulong frn, uint node)
    {
        uint rec = RecordOf(frn);
        EnsureRecord(rec);
        Seq[rec] = SeqOf(frn);
        Volatile.Write(ref NodePlusOne[rec], node + 1);
    }

    public void Clear(ulong frn)
    {
        uint rec = RecordOf(frn);
        if (rec < NodePlusOne.CommittedCount) Volatile.Write(ref NodePlusOne[rec], 0u);
    }

    /// <summary>Returns the node for the record or <see cref="NodeStore.None"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Get(ulong frn)
    {
        uint rec = RecordOf(frn);
        if (rec >= NodePlusOne.CommittedCount) return NodeStore.None;
        uint v = Volatile.Read(ref NodePlusOne[rec]);
        return v == 0 ? NodeStore.None : v - 1;
    }

    /// <summary>Like <see cref="Get"/> but also requires the sequence number to match (detects record reuse).</summary>
    public uint GetExact(ulong frn)
    {
        uint node = Get(frn);
        if (node == NodeStore.None) return node;
        return Seq[RecordOf(frn)] == SeqOf(frn) ? node : NodeStore.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureRecord(uint rec)
    {
        NodePlusOne.EnsureCommitted(rec + 1);
        Seq.EnsureCommitted(rec + 1);
        // Records arrive in arbitrary order, so the running maximum changes O(log n) times: the CAS is rare.
        if (rec >= (ulong)Volatile.Read(ref _recordEnd)) RaiseRecordEnd(rec + 1L);
    }

    private void RaiseRecordEnd(long end)
    {
        long cur = Volatile.Read(ref _recordEnd);
        while (end > cur)
        {
            long seen = Interlocked.CompareExchange(ref _recordEnd, end, cur);
            if (seen == cur) return;
            cur = seen;
        }
    }

    /// <summary>
    /// Commits records [0, <paramref name="recordCount"/>) in both arrays and counts them as mapped (raises
    /// <see cref="RecordEnd"/>). Bulk builders that write <see cref="NodePlusOne"/> / <see cref="Seq"/> directly (the MFT
    /// tree builder) must use this instead of committing the arrays themselves: <see cref="Trim"/> keeps only the records
    /// below <see cref="RecordEnd"/>.
    /// </summary>
    public void EnsureRecords(uint recordCount)
    {
        if (recordCount == 0) return;
        NodePlusOne.EnsureCommitted(recordCount);
        Seq.EnsureCommitted(recordCount);
        RaiseRecordEnd(recordCount);
    }

    /// <summary>Highest record number ever mapped + 1 (or committed through <see cref="EnsureRecords"/>).</summary>
    public long RecordEnd => Volatile.Read(ref _recordEnd);

    public long CommittedBytes => NodePlusOne.CommittedBytes + Seq.CommittedBytes;

    /// <summary>
    /// Decommits both arrays beyond <see cref="RecordEnd"/> (records written straight into the arrays count only when
    /// they were committed through <see cref="EnsureRecords"/>). Call while no reader can be inside <see cref="Get"/>
    /// (it reads below <c>CommittedCount</c>, which this lowers): e.g. under the store's write lock.
    /// </summary>
    public long Trim()
    {
        uint end = (uint)Math.Min(RecordEnd, NodePlusOne.Capacity);
        return NodePlusOne.Trim(end) + Seq.Trim(end);
    }

    public void Dispose()
    {
        NodePlusOne.Dispose();
        Seq.Dispose();
    }
}
