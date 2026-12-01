using DiskLens.Core.Model;
using DiskLens.Core.Stats;

namespace DiskLens.App.Services;

/// <summary>
/// One shared <see cref="ExtensionStats"/> result for a complete store: the treemap's exact colors and the File Types
/// view both need the per-extension totals under the same root at the same moment (scan completion, drill, live
/// batch). They used to compute it twice in parallel, each pass with its own per-worker accumulators.
/// </summary>
internal static class ExtensionStatsCache
{
    private static readonly Lock Gate = new();
    private static WeakReference<NodeStore>? _store;
    private static long _version;
    private static uint _root;
    private static ExtensionStat[]? _stats;

    /// <summary>
    /// Per-extension totals below <paramref name="root"/>. The caller holds the store's read lock. Only complete (or
    /// stale) stores are cached: a scanning store changes sizes without bumping its version. The array is shared, so
    /// callers must not modify it.
    /// </summary>
    public static ExtensionStat[] Get(NodeStore store, uint root, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (store.Phase is not (StorePhase.Complete or StorePhase.Stale)) return ExtensionStats.Compute(store, root, ct);
        lock (Gate)
        {
            if (_stats != null && _root == root && _version == store.Version && _store != null &&
                _store.TryGetTarget(out var cached) && ReferenceEquals(cached, store))
                return _stats;
            var stats = ExtensionStats.Compute(store, root, ct);
            _store = new WeakReference<NodeStore>(store);
            _version = store.Version;
            _root = root;
            _stats = stats;
            return stats;
        }
    }

    /// <summary>Drops the cached result (tests; a store swap makes it unreachable anyway).</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            _store = null;
            _stats = null;
        }
    }
}
