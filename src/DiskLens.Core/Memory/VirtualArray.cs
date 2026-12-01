using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DiskLens.Core.Interop;

namespace DiskLens.Core.Memory;

/// <summary>
/// Growable array of unmanaged elements backed by a fixed virtual-address reservation.
/// The base pointer never moves, so element references and spans stay valid while the array grows.
/// Pages are committed on demand (zero-filled). The GC never sees this memory.
/// </summary>
/// <remarks>
/// <para>Thread-safety: <see cref="EnsureCommitted"/> may be called concurrently. Readers must not touch
/// indices at or above <see cref="CommittedCount"/> (an access violation there kills the process).
/// Linear readers should clamp to <c>min(logical count, CommittedCount)</c>.</para>
/// <para>Growth: each commit adds <c>clamp(committed / 8, minimum step, 16 MB)</c> (at least what was asked for), so
/// the committed-but-unused tail stays below ~12.5% of the array; <see cref="Trim"/> decommits it when the array stops
/// growing (end of a scan).</para>
/// </remarks>
public sealed unsafe class VirtualArray<T> : IDisposable where T : unmanaged
{
    private const ulong Granularity = 64 * 1024;
    /// <summary>Default minimum growth step (bytes).</summary>
    public const uint DefaultMinStep = 1024 * 1024;
    private const ulong MaxStep = 16 * 1024 * 1024;

    private T* _base;
    private readonly ulong _reservedBytes;
    private readonly ulong _minStep;
    private long _committedBytes;
    private readonly Lock _commitLock = new();

    /// <summary>Maximum number of elements this array can ever hold.</summary>
    public uint Capacity { get; }

    public VirtualArray(uint capacity) : this(capacity, DefaultMinStep) { }

    /// <param name="capacity">Maximum element count (address space is reserved for all of it).</param>
    /// <param name="minStepBytes">Smallest commit step (rounded up to 64 KB); small per-thread buffers use 64 KB.</param>
    public VirtualArray(uint capacity, uint minStepBytes)
    {
        if (capacity == 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        _minStep = RoundUp(Math.Max(minStepBytes, 1u), Granularity);
        _reservedBytes = RoundUp((ulong)capacity * (ulong)sizeof(T), Granularity);
        _base = (T*)Kernel32.VirtualAlloc(null, (nuint)_reservedBytes, Kernel32.MemReserve, Kernel32.PageNoAccess);
        if (_base == null)
            throw new InsufficientMemoryException($"VirtualAlloc reserve of {_reservedBytes} bytes failed (error {Marshal.GetLastPInvokeError()}).");
    }

    ~VirtualArray() => Free();

    public T* Pointer => _base;

    /// <summary>Number of elements that are safe to read or write.</summary>
    public uint CommittedCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ulong n = (ulong)Volatile.Read(ref _committedBytes) / (ulong)sizeof(T);
            return n >= Capacity ? Capacity : (uint)n;
        }
    }

    /// <summary>Committed bytes (for memory statistics).</summary>
    public long CommittedBytes => Volatile.Read(ref _committedBytes);

    public ref T this[uint index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            Debug.Assert(index < CommittedCount, "VirtualArray index beyond committed range");
            return ref _base[index];
        }
    }

    /// <summary>Ensures elements [0, endExclusive) are committed. Throws InsufficientMemoryException on failure.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureCommitted(uint endExclusive)
    {
        if ((ulong)endExclusive * (ulong)sizeof(T) <= (ulong)Volatile.Read(ref _committedBytes)) return;
        Grow(endExclusive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(uint endExclusive)
    {
        if (endExclusive > Capacity)
            throw new InsufficientMemoryException($"VirtualArray<{typeof(T).Name}> capacity {Capacity} exceeded (requested {endExclusive}).");
        lock (_commitLock)
        {
            ulong need = (ulong)endExclusive * (ulong)sizeof(T);
            ulong cur = (ulong)_committedBytes;
            if (need <= cur) return;
            ulong step = Math.Clamp(cur / 8, _minStep, Math.Max(MaxStep, _minStep));
            ulong target = RoundUp(Math.Max(need, cur + step), Granularity);
            if (target > _reservedBytes) target = _reservedBytes;
            void* p = Kernel32.VirtualAlloc((byte*)_base + cur, (nuint)(target - cur), Kernel32.MemCommit, Kernel32.PageReadWrite);
            if (p == null)
                throw new InsufficientMemoryException($"VirtualAlloc commit of {target - cur} bytes failed (error {Marshal.GetLastPInvokeError()}).");
            Volatile.Write(ref _committedBytes, (long)target);
        }
    }

    /// <summary>
    /// Decommits whole 64 KB blocks beyond the first <paramref name="keepCount"/> elements (the reservation is kept, so
    /// the array can grow again). Returns the number of bytes released.
    /// </summary>
    /// <remarks>The caller guarantees that nobody reads or writes an index at or above <paramref name="keepCount"/> while
    /// this runs (e.g. scan writers are done and readers stay below the logical count). Concurrent growth is safe.</remarks>
    public long Trim(uint keepCount)
    {
        lock (_commitLock)
        {
            ulong cur = (ulong)_committedBytes;
            ulong keep = RoundUp(Math.Min((ulong)keepCount, Capacity) * (ulong)sizeof(T), Granularity);
            if (keep >= cur || _base == null) return 0;
            // Lower the bound first: a reader that re-reads CommittedCount never walks into the range being released.
            Volatile.Write(ref _committedBytes, (long)keep);
            if (Kernel32.VirtualFree((byte*)_base + keep, (nuint)(cur - keep), Kernel32.MemDecommit) == 0)
            {
                Volatile.Write(ref _committedBytes, (long)cur); // still committed; nothing released
                return 0;
            }
            return (long)(cur - keep);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> AsSpan(uint start, int length)
    {
        Debug.Assert((ulong)start + (ulong)length <= CommittedCount);
        return new Span<T>(_base + start, length);
    }

    /// <summary>Zero-fills [start, start+length). The range must be committed.</summary>
    public void Clear(uint start, int length) => AsSpan(start, length).Clear();

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        T* p = _base;
        if (p != null)
        {
            _base = null;
            Kernel32.VirtualFree(p, 0, Kernel32.MemRelease);
        }
    }

    private static ulong RoundUp(ulong v, ulong g) => (v + g - 1) / g * g;
}
