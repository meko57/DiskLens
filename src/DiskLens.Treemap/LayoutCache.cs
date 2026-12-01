namespace DiskLens.Treemap;

/// <summary>
/// Cache key of a layout: the layout is valid for exactly this root, weight mode, pixel size,
/// layout-affecting options (<see cref="TreemapOptions.LayoutHash"/>) and source version
/// (<c>NodeStore.Version</c>).
/// </summary>
public readonly record struct LayoutKey(uint Root, int WeightMode, int Width, int Height, long OptionsHash, long SourceVersion)
{
    public static LayoutKey Create(uint root, int weightMode, int width, int height, TreemapOptions options, long sourceVersion)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new LayoutKey(root, weightMode, width, height, options.LayoutHash, sourceVersion);
    }
}

/// <summary>
/// LRU cache of layouts (default 8 entries) so Back/Forward and toggling between recent roots is
/// instant. Thread-safe. The cache holds one reference per entry; lookups return a new reference the
/// caller must <see cref="TreemapLayout.Release"/>.
/// </summary>
/// <remarks>
/// Entries are never mutated; a new source version simply misses. Call
/// <see cref="RemoveOlderThan"/> after a store change to free stale layouts early.
/// </remarks>
public sealed class LayoutCache : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<(LayoutKey Key, TreemapLayout Layout)> _entries; // most recent first
    private long _hits;
    private long _misses;
    private bool _disposed;

    public LayoutCache(int capacity = 8)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _entries = new(capacity + 1);
    }

    public int Capacity { get; }

    public int Count
    {
        get
        {
            lock (_lock) return _entries.Count;
        }
    }

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);

    /// <summary>Looks up <paramref name="key"/>; on a hit returns a retained layout (caller releases it).</summary>
    public bool TryGet(in LayoutKey key, out TreemapLayout layout)
    {
        lock (_lock)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Key != key) continue;
                var e = _entries[i];
                if (i != 0)
                {
                    _entries.RemoveAt(i);
                    _entries.Insert(0, e);
                }
                layout = e.Layout.Retain();
                Interlocked.Increment(ref _hits);
                return true;
            }
        }
        Interlocked.Increment(ref _misses);
        layout = null!;
        return false;
    }

    /// <summary>Adds (or replaces) an entry. The cache takes its own reference; the caller keeps theirs.</summary>
    public void Add(in LayoutKey key, TreemapLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        TreemapLayout? evicted = null, replaced = null;
        layout.Retain();
        lock (_lock)
        {
            if (_disposed)
            {
                replaced = layout;
            }
            else
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Key != key) continue;
                    replaced = _entries[i].Layout;
                    _entries.RemoveAt(i);
                    break;
                }
                _entries.Insert(0, (key, layout));
                if (_entries.Count > Capacity)
                {
                    evicted = _entries[^1].Layout;
                    _entries.RemoveAt(_entries.Count - 1);
                }
            }
        }
        replaced?.Release();
        evicted?.Release();
    }

    /// <summary>
    /// Returns a cached layout or builds and caches one. The result is retained for the caller.
    /// Builds run outside the cache lock (two threads may build the same key; the later one wins).
    /// </summary>
    public TreemapLayout GetOrBuild<TSrc>(in LayoutKey key, ref TSrc source, TreemapLayoutBuilder builder,
        TreemapOptions options, CancellationToken cancellationToken = default) where TSrc : struct, ITreemapSource
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (TryGet(key, out var hit)) return hit;
        var layout = builder.Build(ref source, key.Root, key.Width, key.Height, options, cancellationToken);
        Add(key, layout);
        return layout;
    }

    /// <summary>Releases every entry whose source version is below <paramref name="version"/>.</summary>
    public int RemoveOlderThan(long version) => RemoveWhere(k => k.SourceVersion < version);

    /// <summary>Releases every entry matching <paramref name="predicate"/>.</summary>
    public int RemoveWhere(Func<LayoutKey, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        List<TreemapLayout>? removed = null;
        lock (_lock)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (!predicate(_entries[i].Key)) continue;
                (removed ??= []).Add(_entries[i].Layout);
                _entries.RemoveAt(i);
            }
        }
        if (removed == null) return 0;
        foreach (var l in removed) l.Release();
        return removed.Count;
    }

    public void Clear() => RemoveWhere(static _ => true);

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        Clear();
    }
}
