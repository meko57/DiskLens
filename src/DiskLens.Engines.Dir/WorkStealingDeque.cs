using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DiskLens.Engines.Dir;

/// <summary>
/// Chase-Lev work-stealing deque of work items (a directory id plus its parent's handle ticket). The owning thread pushes and pops at the bottom (LIFO,
/// keeps the walk depth-first so few parent handles stay open); other threads steal from the top (FIFO,
/// i.e. the shallowest and usually largest pending subtrees) with a CAS on <c>top</c>.
/// </summary>
/// <remarks>
/// Based on Chase &amp; Lev (2005) with the fences of Lê et al. (2013). The ring grows only on the owner side;
/// a thief that still reads the previous array sees the same element at its index because the owner never
/// writes old arrays after copying them.
/// </remarks>
internal sealed class WorkStealingDeque
{
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedLong
    {
        [FieldOffset(64)] public long Value;
    }

    private PaddedLong _top;
    private PaddedLong _bottom;
    private ulong[] _array;

    public WorkStealingDeque(int initialCapacity = 256)
    {
        int cap = 16;
        while (cap < initialCapacity) cap <<= 1;
        _array = new ulong[cap];
    }

    /// <summary>Approximate number of items (any thread).</summary>
    public long Count
    {
        get
        {
            long b = Volatile.Read(ref _bottom.Value);
            long t = Volatile.Read(ref _top.Value);
            return b - t;
        }
    }

    public bool IsEmpty => Count <= 0;

    /// <summary>Owner only.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Push(ulong item)
    {
        long b = _bottom.Value;
        long t = Volatile.Read(ref _top.Value);
        ulong[] a = _array;
        if (b - t >= a.Length - 1) a = Grow(a, t, b);
        a[b & (a.Length - 1)] = item;
        Volatile.Write(ref _bottom.Value, b + 1);
    }

    /// <summary>Owner only (LIFO).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPop(out ulong item)
    {
        long b = _bottom.Value - 1;
        ulong[] a = _array;
        Interlocked.Exchange(ref _bottom.Value, b); // full fence: publish the claim before reading top
        long t = Volatile.Read(ref _top.Value);
        if (t > b)
        {
            Volatile.Write(ref _bottom.Value, b + 1); // was empty: restore
            item = 0;
            return false;
        }
        item = a[b & (a.Length - 1)];
        if (t != b) return true; // more than one element left: no race with thieves

        // Last element: race against thieves for it.
        bool won = Interlocked.CompareExchange(ref _top.Value, t + 1, t) == t;
        Volatile.Write(ref _bottom.Value, b + 1);
        if (!won) item = 0;
        return won;
    }

    /// <summary>Any thread (FIFO). Returns false when empty or when another thread won the race.</summary>
    public bool TrySteal(out ulong item)
    {
        long t = Volatile.Read(ref _top.Value);
        Interlocked.MemoryBarrier();
        long b = Volatile.Read(ref _bottom.Value);
        if (t >= b)
        {
            item = 0;
            return false;
        }
        ulong[] a = Volatile.Read(ref _array);
        item = a[t & (a.Length - 1)];
        if (Interlocked.CompareExchange(ref _top.Value, t + 1, t) != t)
        {
            item = 0;
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ulong[] Grow(ulong[] a, long t, long b)
    {
        var next = new ulong[a.Length * 2];
        for (long i = t; i < b; i++) next[i & (next.Length - 1)] = a[i & (a.Length - 1)];
        Volatile.Write(ref _array, next);
        return next;
    }
}
