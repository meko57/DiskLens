using DiskLens.Core.Interop;
using DiskLens.Core.Memory;

namespace DiskLens.Engines.Dir;

/// <summary>
/// Parent-directory handles, each with a reference count equal to the number of sub-directories that still have to be
/// opened relative to it. The last child to open (or to be skipped) closes the parent handle, so the number of open
/// handles stays around depth × threads.
/// </summary>
/// <remarks>
/// A parent occupies a <b>ticket</b> (slot) only while it has children left to open; tickets are recycled, and every
/// scheduled child carries its parent's ticket in its work item. The table therefore holds a few hundred slots instead
/// of 12 bytes for every directory of the volume (5.7 MB on a 477k-directory system drive).
/// </remarks>
internal sealed class DirHandleTable : IDisposable
{
    /// <summary>"No parent" (the scan root).</summary>
    public const uint NoTicket = uint.MaxValue;
    private const uint Capacity = 1u << 24;

    private readonly VirtualArray<nint> _handles = new(Capacity, 64 * 1024);
    private readonly VirtualArray<int> _refs = new(Capacity, 64 * 1024);
    private readonly Lock _lock = new();
    private uint[] _free = new uint[256];
    private int _freeCount;
    private uint _next;
    private int _open;
    private int _peak;
    private long _opened;

    /// <summary>Handles currently open (tracked by <see cref="OnOpened"/> / <see cref="Close"/>).</summary>
    public int OpenCount => Volatile.Read(ref _open);
    public int PeakOpenCount => Volatile.Read(ref _peak);
    public long TotalOpened => Volatile.Read(ref _opened);

    /// <summary>Tickets ever created (high-water mark of simultaneously registered parents).</summary>
    public uint PeakTickets
    {
        get { lock (_lock) return _next; }
    }

    /// <summary>Counts a freshly opened directory handle.</summary>
    public void OnOpened()
    {
        Interlocked.Increment(ref _opened);
        int now = Interlocked.Increment(ref _open);
        int peak = Volatile.Read(ref _peak);
        while (now > peak)
        {
            int seen = Interlocked.CompareExchange(ref _peak, now, peak);
            if (seen == peak) break;
            peak = seen;
        }
    }

    /// <summary>Closes a tracked handle.</summary>
    public void Close(nint handle)
    {
        if (handle == 0) return;
        NtDll.NtClose(handle);
        Interlocked.Decrement(ref _open);
    }

    /// <summary>
    /// Takes a free ticket (may throw InsufficientMemoryException) so <see cref="Register"/> cannot fail. Give it back with
    /// <see cref="Unreserve"/> when no child ends up scheduled.
    /// </summary>
    public uint Reserve()
    {
        lock (_lock)
        {
            if (_freeCount > 0) return _free[--_freeCount];
            uint t = _next;
            _handles.EnsureCommitted(t + 1);
            _refs.EnsureCommitted(t + 1);
            if (_free.Length < (int)Math.Min(t + 1, int.MaxValue)) Array.Resize(ref _free, _free.Length * 2); // room to free them all
            _next = t + 1;
            return t;
        }
    }

    /// <summary>Returns a reserved ticket that was never registered.</summary>
    public void Unreserve(uint ticket)
    {
        if (ticket != NoTicket) Free(ticket);
    }

    /// <summary>
    /// Registers <paramref name="handle"/> (may be 0 when the directory was enumerated by path) under a reserved
    /// <paramref name="ticket"/> for <paramref name="refs"/> children. Must happen before the children are scheduled.
    /// </summary>
    public void Register(uint ticket, nint handle, int refs)
    {
        _handles[ticket] = handle;
        Volatile.Write(ref _refs[ticket], refs);
    }

    /// <summary>Handle of a registered parent (0 if it has none or for <see cref="NoTicket"/>).</summary>
    public nint Get(uint ticket) => ticket == NoTicket ? 0 : Volatile.Read(ref _handles[ticket]);

    /// <summary>Drops one child reference; the last one closes the parent handle and recycles the ticket.</summary>
    public void Release(uint ticket)
    {
        if (ticket == NoTicket) return;
        if (Interlocked.Decrement(ref _refs[ticket]) != 0) return;
        nint h = Interlocked.Exchange(ref _handles[ticket], 0);
        Close(h);
        Free(ticket);
    }

    /// <summary>Closes every handle still registered (safety net after the workers stopped). Returns the count.</summary>
    public int CloseAll()
    {
        int closed = 0;
        uint n;
        lock (_lock) n = _next;
        for (uint t = 0; t < n; t++)
        {
            nint h = Interlocked.Exchange(ref _handles[t], 0);
            if (h == 0) continue;
            Close(h);
            closed++;
        }
        return closed;
    }

    private void Free(uint ticket)
    {
        lock (_lock) _free[_freeCount++] = ticket; // capacity >= tickets ever created (see Reserve)
    }

    public void Dispose()
    {
        _handles.Dispose();
        _refs.Dispose();
    }
}
