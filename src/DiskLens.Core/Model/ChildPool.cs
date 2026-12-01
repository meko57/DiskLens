using DiskLens.Core.Memory;

namespace DiskLens.Core.Model;

/// <summary>
/// Pool of child-index blocks. Each directory owns one contiguous block
/// <c>[ChildStart, ChildStart + ChildCount)</c> with capacity <c>ChildCap</c>.
/// Scan writers reserve a block once per directory; live updates relocate full blocks to the tail.
/// </summary>
public sealed class ChildPool : IDisposable
{
    public readonly VirtualArray<uint> Slots;
    private long _cursor;
    private long _wasted;

    public ChildPool(uint capacity = 1u << 29) => Slots = new VirtualArray<uint>(capacity);

    public long Used => Volatile.Read(ref _cursor);
    public long Wasted => Volatile.Read(ref _wasted);
    public long CommittedBytes => Slots.CommittedBytes;

    /// <summary>Reserves <paramref name="count"/> slots (thread-safe) and returns the start index.</summary>
    public uint Reserve(int count)
    {
        if (count == 0) return 0;
        long end = Interlocked.Add(ref _cursor, count);
        if (end > Slots.Capacity) throw new InsufficientMemoryException("Child pool capacity exceeded.");
        Slots.EnsureCommitted((uint)end);
        return (uint)(end - count);
    }

    internal void AddWasted(long slots) => Interlocked.Add(ref _wasted, slots);

    /// <summary>Decommits the slots beyond <see cref="Used"/> (no concurrent <see cref="Reserve"/>). Returns the bytes released.</summary>
    public long Trim() => Slots.Trim((uint)Math.Min(Used, Slots.Capacity));

    public void Dispose() => Slots.Dispose();
}
