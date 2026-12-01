using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace DiskLens.Treemap;

/// <summary>
/// Result of <see cref="TreemapLayoutBuilder.Build"/>: a pooled array of <see cref="TmRect"/> in
/// breadth-first order (rect 0 is the root, parents precede children, siblings are contiguous).
/// </summary>
/// <remarks>
/// <para><b>Lifetime:</b> reference counted. The creator owns one reference; <see cref="Retain"/> adds
/// one, <see cref="Release"/>/<see cref="Dispose"/> drops one. Every Retain must be paired with exactly
/// one Release. When the count reaches zero the rect array goes back to a pool, so a released layout
/// must not be read any more. <see cref="LayoutCache"/> and <see cref="TreemapFrame"/> each hold their
/// own reference.</para>
/// <para>A layout is immutable after Build and safe to read from several threads.</para>
/// </remarks>
public sealed class TreemapLayout : IDisposable
{
    private static readonly ArrayPool<TmRect> s_rectPool = ArrayPool<TmRect>.Create(1 << 23, 8);

    private TmRect[] _rects;
    private int _count;
    private int _refCount = 1;

    private uint[]? _mapKeys;
    private int[]? _mapValues;
    private int _mapMask;
    private volatile bool _mapReady;
    private readonly Lock _mapLock = new();

    internal TreemapLayout(int capacity, uint root, int width, int height, TreemapOptions options)
    {
        _rects = s_rectPool.Rent(Math.Max(16, capacity));
        Root = root;
        Width = width;
        Height = height;
        Options = options;
    }

    public uint Root { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>The options the layout was built with.</summary>
    public TreemapOptions Options { get; }

    public int Count => _count;

    public ReadOnlySpan<TmRect> Rects => new(_rects, 0, _count);

    public ref readonly TmRect this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)_count) ThrowIndex();
            return ref _rects[index];
        }
    }

    /// <summary>Sum of the root's positive child weights (plus free space), i.e. the weight the root area represents.</summary>
    public long TotalWeight { get; internal set; }

    /// <summary>True when <see cref="TreemapOptions.MaxRects"/> stopped some expansion.</summary>
    public bool IsTruncated { get; internal set; }

    public TimeSpan BuildTime { get; internal set; }

    public bool IsReleased => Volatile.Read(ref _refCount) <= 0;

    /// <summary>Adds a reference (pair it with one <see cref="Release"/>).</summary>
    public TreemapLayout Retain()
    {
        int r;
        do
        {
            r = Volatile.Read(ref _refCount);
            if (r <= 0) throw new ObjectDisposedException(nameof(TreemapLayout));
        } while (Interlocked.CompareExchange(ref _refCount, r + 1, r) != r);
        return this;
    }

    /// <summary>Drops a reference; the last one returns the storage to the pool.</summary>
    public void Release()
    {
        int r = Interlocked.Decrement(ref _refCount);
        if (r > 0) return;
        if (r < 0)
        {
            Interlocked.Increment(ref _refCount);
            throw new InvalidOperationException("TreemapLayout released more often than retained.");
        }
        TmRect[] rects = _rects;
        _rects = [];
        _count = 0;
        if (rects.Length != 0) s_rectPool.Return(rects);
        lock (_mapLock)
        {
            if (_mapKeys != null) ArrayPool<uint>.Shared.Return(_mapKeys);
            if (_mapValues != null) ArrayPool<int>.Shared.Return(_mapValues);
            _mapKeys = null;
            _mapValues = null;
            _mapReady = false;
        }
    }

    /// <summary>Same as <see cref="Release"/>.</summary>
    public void Dispose() => Release();

    /// <summary>
    /// Finds the rect of <paramref name="node"/> (Leaf or Container kinds only). The node-to-rect table is
    /// an open-addressing hash built lazily on the first call (thread-safe).
    /// </summary>
    public bool TryGetRect(uint node, out int index)
    {
        if (!_mapReady) BuildMap();
        uint[]? keys = _mapKeys;
        int[]? vals = _mapValues;
        if (keys == null || vals == null || node == TmRect.NoNode)
        {
            index = -1;
            return false;
        }
        uint key = node + 1;
        int mask = _mapMask;
        int h = Hash(node) & mask;
        while (true)
        {
            uint k = keys[h];
            if (k == key)
            {
                index = vals[h];
                return true;
            }
            if (k == 0)
            {
                index = -1;
                return false;
            }
            h = (h + 1) & mask;
        }
    }

    // ---- builder access --------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref TmRect At(int index) => ref _rects[index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref TmRect AppendUnchecked() => ref _rects[_count++];

    internal void AppendRange(ReadOnlySpan<TmRect> items)
    {
        EnsureCapacity(_count + items.Length);
        items.CopyTo(_rects.AsSpan(_count));
        _count += items.Length;
    }

    internal void EnsureCapacity(int required)
    {
        if (required <= _rects.Length) return;
        TmRect[] next = s_rectPool.Rent(Math.Max(required, _rects.Length * 2));
        _rects.AsSpan(0, _count).CopyTo(next);
        s_rectPool.Return(_rects);
        _rects = next;
    }

    private void BuildMap()
    {
        lock (_mapLock)
        {
            if (_mapReady) return;
            int n = _count;
            int cap = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, n * 2));
            uint[] keys = ArrayPool<uint>.Shared.Rent(cap);
            int[] vals = ArrayPool<int>.Shared.Rent(cap);
            Array.Clear(keys, 0, cap);
            int mask = cap - 1;
            TmRect[] rects = _rects;
            for (int i = 0; i < n; i++)
            {
                ref readonly TmRect r = ref rects[i];
                if (r.Node == TmRect.NoNode || r.Kind is TmKind.SmallItems or TmKind.FreeSpace) continue;
                uint key = r.Node + 1;
                int h = Hash(r.Node) & mask;
                while (keys[h] != 0 && keys[h] != key) h = (h + 1) & mask;
                if (keys[h] == 0)
                {
                    keys[h] = key;
                    vals[h] = i;
                }
            }
            _mapKeys = keys;
            _mapValues = vals;
            _mapMask = mask;
            _mapReady = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Hash(uint node) => (int)((node * 0x9E3779B1u) ^ (node >> 15));

    private static void ThrowIndex() => throw new ArgumentOutOfRangeException("index");
}
