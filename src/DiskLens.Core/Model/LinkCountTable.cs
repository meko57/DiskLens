using System.Runtime.CompilerServices;

namespace DiskLens.Core.Model;

/// <summary>
/// Per-node hard-link count, stored sparsely: almost every node has exactly one link, so only nodes whose count is not 1
/// are kept (open-addressing hash table of packed <c>(node + 1) &lt;&lt; 16 | count</c> words). A node that was never
/// set reads as 1. Replaces a dense u16 array (2 bytes per node; ~7% of a system volume's files have more than one link).
/// </summary>
/// <remarks>
/// Thread-safety: writes are serialized by an internal lock (scan writers, the hard-link pass and live updates may write
/// concurrently); reads are lock-free and see either the old or the new value of a slot.
/// </remarks>
public sealed class LinkCountTable
{
    private const double MaxLoad = 0.75;

    private ulong[] _slots = [];
    private int _count;
    private readonly Lock _lock = new();

    /// <summary>Number of nodes stored (nodes whose link count was set to something other than 1).</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>Managed bytes held by the table (statistics).</summary>
    public long AllocatedBytes => (long)Volatile.Read(ref _slots).Length * sizeof(ulong);

    /// <summary>Link count of <paramref name="node"/> (1 unless set otherwise).</summary>
    public ushort this[uint node]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Get(node);
        set => Set(node, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort Get(uint node)
    {
        ulong[] t = Volatile.Read(ref _slots);
        if (t.Length == 0) return 1;
        return Find(t, node);
    }

    private static ushort Find(ulong[] t, uint node)
    {
        ulong key = (ulong)node + 1;
        int i = Start(node, t.Length);
        while (true)
        {
            ulong e = Volatile.Read(ref t[i]);
            if (e == 0) return 1;
            if (e >> 16 == key) return (ushort)e;
            if (++i == t.Length) i = 0;
        }
    }

    /// <summary>Sets the link count of <paramref name="node"/>. Setting 1 on a node that is not stored is free.</summary>
    public void Set(uint node, ushort value)
    {
        if (node == NodeStore.None) return;
        if (value == 1 && Volatile.Read(ref _count) == 0) return;
        lock (_lock)
        {
            ulong[] t = _slots;
            ulong key = (ulong)node + 1;
            if (t.Length > 0)
            {
                int i = Start(node, t.Length);
                while (true)
                {
                    ulong e = t[i];
                    if (e == 0) break;
                    if (e >> 16 == key)
                    {
                        // Kept in place even when it becomes 1 (no deletion: probe chains stay intact).
                        Volatile.Write(ref t[i], (key << 16) | value);
                        return;
                    }
                    if (++i == t.Length) i = 0;
                }
            }
            if (value == 1) return;
            if (_count + 1 > (int)(t.Length * MaxLoad)) t = Resize(t, Math.Max(SizeFor(_count + 1), (int)(t.Length * 1.5)));
            Insert(t, (key << 16) | value);
            Volatile.Write(ref _count, _count + 1);
        }
    }

    /// <summary>Grows the table so that <paramref name="count"/> nodes fit without rehashing (bulk writers). Thread-safe.</summary>
    public void EnsureCapacity(int count)
    {
        lock (_lock)
        {
            int want = SizeFor(count);
            if (want > _slots.Length) Resize(_slots, want);
        }
    }

    /// <summary>Shrinks the table to its current content (end of a scan). Thread-safe.</summary>
    public void Trim()
    {
        lock (_lock)
        {
            int want = SizeFor(_count);
            if (want < _slots.Length) Resize(_slots, want);
        }
    }

    private ulong[] Resize(ulong[] old, int size)
    {
        ulong[] t = size == 0 ? [] : new ulong[size];
        foreach (ulong e in old)
            if (e != 0) Insert(t, e);
        Volatile.Write(ref _slots, t);
        return t;
    }

    private static int SizeFor(int count) => count == 0 ? 0 : Math.Max(16, (int)(count / MaxLoad) + 1);

    private static void Insert(ulong[] t, ulong entry)
    {
        int i = Start((uint)((entry >> 16) - 1), t.Length);
        while (t[i] != 0)
            if (++i == t.Length) i = 0;
        Volatile.Write(ref t[i], entry);
    }

    /// <summary>Fibonacci hash mapped onto [0, length) without a power-of-two size (fast range reduction).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Start(uint node, int length) => (int)(((ulong)(node * 0x9E3779B1u) * (uint)length) >> 32);
}
