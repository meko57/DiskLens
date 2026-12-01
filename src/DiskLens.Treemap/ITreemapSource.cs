namespace DiskLens.Treemap;

/// <summary>
/// Tree data consumed by <see cref="TreemapLayoutBuilder"/>. Implement it as a <c>struct</c>: every
/// consumer takes <c>ref TSrc</c> with <c>where TSrc : struct, ITreemapSource</c>, so the JIT
/// specializes and devirtualizes (and usually inlines) every call.
/// </summary>
/// <remarks>
/// <para><b>Concurrency:</b> large BFS levels are expanded in parallel (see
/// <see cref="TreemapLayoutBuilder.MaxDegreeOfParallelism"/>): the struct is copied per worker and its
/// methods are called concurrently, so they must be safe for concurrent reads and
/// <see cref="GetChildren"/> must not return a span over a shared scratch buffer. A source over a
/// mutable store must keep it stable for the whole build: the thread that calls <c>Build</c> holds the
/// store's read lock (the App's <c>NodeStoreTreemapSource</c> takes <c>NodeStore.Lock</c> in its layout
/// factory), which keeps writers out while the workers read.</para>
/// <para>Node ids are opaque to the library except <see cref="TmRect.NoNode"/> (uint.MaxValue), which
/// is reserved for pseudo tiles (free space).</para>
/// </remarks>
public interface ITreemapSource
{
    /// <summary>
    /// Children of <paramref name="node"/> (empty for leaves). The span must stay valid until the next
    /// <see cref="GetChildren"/> call; the builder calls <see cref="Weight"/>, <see cref="IsContainer"/>
    /// and <see cref="ColorKey"/> on the children while it holds the span.
    /// </summary>
    ReadOnlySpan<uint> GetChildren(uint node);

    /// <summary>Number of children (cheap pre-check; must equal <c>GetChildren(node).Length</c>).</summary>
    int ChildCount(uint node);

    /// <summary>
    /// Layout weight (Size, Allocated or FileCount, chosen by the adapter). For containers this is the
    /// recursive total. Children with weight &lt;= 0 are ignored. The sum of a container's child weights
    /// must stay below 2^63.
    /// </summary>
    long Weight(uint node);

    /// <summary>True for directories (nodes that may have children), even when empty.</summary>
    bool IsContainer(uint node);

    /// <summary>Color key of a leaf (the extension id); ignored for containers.</summary>
    ushort ColorKey(uint node);

    /// <summary>
    /// Hint: children are already sorted by descending <see cref="Weight"/> (true after the store's
    /// finalize in Size mode). The builder still verifies the order in O(k) and sorts a copy when the
    /// hint is wrong; when the hint is false it goes straight to the select-and-sort path.
    /// </summary>
    bool IsSortedDescending { get; }

    /// <summary>
    /// Optional: the color key that dominates <paramref name="container"/>'s content, used to tint a container drawn
    /// as a single folder tile (<see cref="TmRectFlags.CollapsedContainer"/>) and large "N small items" tiles. Returns a
    /// key (0..65535), <see cref="TreemapLayoutBuilder.NoColorKey"/> (no dominant content: plain folder color), or
    /// <see cref="TreemapLayoutBuilder.AutoColorKey"/>. The default returns <c>AutoColorKey</c>, and the builder then
    /// follows the largest-weight child chain itself (<see cref="TreemapLayoutBuilder.FindDominantColorKey{TSrc}"/>), so
    /// existing sources keep working. Implementations must be allocation-free, bounded (for example by
    /// <see cref="TreemapLayoutBuilder.DominantKeyMaxDepth"/>) and safe for concurrent reads; they may call
    /// <see cref="GetChildren"/> (the builder never holds a span across this call).
    /// </summary>
    /// <remarks>The default body is a constant, so the JIT inlines it and drops the receiver box of a struct source.</remarks>
    int DominantColorKey(uint container) => TreemapLayoutBuilder.AutoColorKey;
}
