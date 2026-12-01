using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Services;

/// <summary>
/// Reference-counted ownership of a <see cref="NodeStore"/>. The store is disposed when the last reference is
/// released, so a background job (stats, search) or a still-running scan never sees a disposed store after the
/// UI switched to a newer one.
/// </summary>
internal sealed class StoreLease
{
    private int _refs;

    public StoreLease(NodeStore store, int initialRefs = 1)
    {
        Store = store;
        _refs = initialRefs;
    }

    public NodeStore Store { get; }

    /// <summary>The scan options the store was built with (null: unknown). A re-root reuses the store only for equal ones.</summary>
    public ScanOptions? BuildOptions { get; init; }

    /// <summary>UI language of the scan that built the store (names its synthetic MFT nodes); null: unknown.</summary>
    public string? BuildLanguage { get; init; }

    public bool IsAlive => Volatile.Read(ref _refs) > 0;

    /// <summary>Adds a reference unless the store is already being disposed.</summary>
    public bool TryAddRef()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _refs);
            if (cur <= 0) return false;
            if (Interlocked.CompareExchange(ref _refs, cur + 1, cur) == cur) return true;
        }
    }

    public void Release()
    {
        int left = Interlocked.Decrement(ref _refs);
        if (left == 0) Store.Dispose();
    }
}

/// <summary>
/// Read-lock scope for UI code. <see cref="TryEnter"/> never blocks with timeout 0 (UI thread rule) and tolerates an
/// already-held read lock on the same thread (the store lock uses NoRecursion; nested entry would throw).
/// </summary>
internal readonly ref struct ReadScope
{
    private readonly NodeStore? _store;
    private readonly bool _owned;

    private ReadScope(NodeStore? store, bool acquired, bool owned)
    {
        _store = store;
        Acquired = acquired;
        _owned = owned;
    }

    public bool Acquired { get; }

    public static ReadScope TryEnter(NodeStore? store, int timeoutMs = 0)
    {
        if (store == null) return new ReadScope(null, false, false);
        var l = store.Lock;
        if (l.IsReadLockHeld || l.IsWriteLockHeld) return new ReadScope(store, true, false);
        try
        {
            bool ok = l.TryEnterReadLock(timeoutMs);
            return new ReadScope(store, ok, ok);
        }
        catch (ObjectDisposedException)
        {
            return new ReadScope(null, false, false);
        }
    }

    public void Dispose()
    {
        if (_owned) _store!.Lock.ExitReadLock();
    }
}
