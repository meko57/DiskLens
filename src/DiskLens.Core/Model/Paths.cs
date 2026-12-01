using System.Globalization;
using System.Text;

namespace DiskLens.Core.Model;

/// <summary>Builds display paths from the node tree.</summary>
public static class PathBuilder
{
    /// <summary>Full path of <paramref name="node"/> (root name is the store's root path), at any depth.</summary>
    /// <exception cref="InvalidDataException">The parent chain is a cycle (corrupt store): no valid path exists.</exception>
    public static string GetFullPath(NodeStore store, uint node)
    {
        if (node == NodeStore.RootNode) return store.RootPath;
        var chain = new List<uint>(32);
        // A valid chain holds distinct non-root nodes, so it is shorter than the node count; a longer one is a cycle.
        // Never cut a deep chain short: a truncated path names a different, existing directory, and the path-based
        // callers (enumeration fallbacks, hard-link re-queries, live rescans) would act on that directory instead.
        uint limit = store.NodeCount;
        for (uint n = node; n != NodeStore.RootNode && n != NodeStore.None; n = store.Parent[n])
        {
            if ((uint)chain.Count >= limit)
                throw new InvalidDataException($"Corrupt node tree: the parent chain of node {node.ToString(CultureInfo.InvariantCulture)} does not reach the root.");
            chain.Add(n);
        }
        var sb = new StringBuilder(store.RootPath, 260);
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            if (sb.Length > 0 && sb[^1] != '\\') sb.Append('\\');
            sb.Append(store.GetName(chain[i]));
        }
        return sb.ToString();
    }

    /// <summary>Path of <paramref name="node"/> relative to <paramref name="ancestor"/> (empty if equal).</summary>
    public static string GetRelativePath(NodeStore store, uint ancestor, uint node)
    {
        var chain = new List<uint>(32);
        for (uint n = node; n != ancestor && n != NodeStore.None; n = store.Parent[n]) chain.Add(n);
        var sb = new StringBuilder(128);
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            if (sb.Length > 0) sb.Append('\\');
            sb.Append(store.GetName(chain[i]));
        }
        return sb.ToString();
    }

    /// <summary>Depth of <paramref name="node"/> below the root (root = 0).</summary>
    public static int GetDepth(NodeStore store, uint node)
    {
        int depth = 0;
        for (uint n = node; n != NodeStore.RootNode && n != NodeStore.None; n = store.Parent[n]) depth++;
        return depth;
    }

    /// <summary>True if <paramref name="node"/> is <paramref name="ancestor"/> or below it.</summary>
    public static bool IsUnder(NodeStore store, uint node, uint ancestor)
    {
        for (uint n = node; n != NodeStore.None; n = n == NodeStore.RootNode ? NodeStore.None : store.Parent[n])
            if (n == ancestor) return true;
        return false;
    }
}

/// <summary>
/// Resolves full paths to nodes with a case-insensitive ordinal walk. Large directories get a lazily
/// built name dictionary, invalidated by the store version. Not thread-safe; hold the read lock.
/// </summary>
public sealed class PathResolver
{
    private const int DictionaryThreshold = 32;
    private readonly NodeStore _store;
    private readonly Dictionary<uint, (long Version, Dictionary<string, uint> Map)> _cache = new();

    public PathResolver(NodeStore store) => _store = store;

    /// <summary>Returns the node for <paramref name="fullPath"/> or <see cref="NodeStore.None"/>.</summary>
    public uint Resolve(ReadOnlySpan<char> fullPath)
    {
        ReadOnlySpan<char> root = _store.RootPath.AsSpan().TrimEnd('\\');
        ReadOnlySpan<char> path = fullPath.TrimEnd('\\');
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return NodeStore.None;
        ReadOnlySpan<char> rest = path[root.Length..];
        if (rest.Length > 0 && rest[0] != '\\') return NodeStore.None;
        return ResolveRelative(NodeStore.RootNode, rest.TrimStart('\\'));
    }

    /// <summary>Resolves a '\'-separated path relative to <paramref name="start"/>.</summary>
    public uint ResolveRelative(uint start, ReadOnlySpan<char> relative)
    {
        uint node = start;
        while (!relative.IsEmpty)
        {
            int sep = relative.IndexOf('\\');
            ReadOnlySpan<char> part = sep < 0 ? relative : relative[..sep];
            relative = sep < 0 ? default : relative[(sep + 1)..];
            if (part.IsEmpty) continue;
            node = FindChild(node, part);
            if (node == NodeStore.None) return node;
        }
        return node;
    }

    /// <summary>Finds a live child by name (case-insensitive ordinal).</summary>
    public uint FindChild(uint parent, ReadOnlySpan<char> name)
    {
        if (!_store.IsDir(parent)) return NodeStore.None;
        uint d = _store.DirIdOf[parent];
        if (d == NodeStore.None) return NodeStore.None;
        ReadOnlySpan<uint> children = _store.GetChildren(d);
        if (children.Length > DictionaryThreshold)
        {
            long version = _store.Version;
            if (!_cache.TryGetValue(d, out var entry) || entry.Version != version || entry.Map.Count == 0)
            {
                var map = new Dictionary<string, uint>(children.Length, StringComparer.OrdinalIgnoreCase);
                foreach (uint c in children)
                    if (_store.IsLive(c)) map.TryAdd(_store.GetNameString(c), c);
                entry = (version, map);
                _cache[d] = entry;
            }
            var lookup = entry.Map.GetAlternateLookup<ReadOnlySpan<char>>();
            return lookup.TryGetValue(name, out uint hit) && _store.IsLive(hit) ? hit : NodeStore.None;
        }
        foreach (uint c in children)
        {
            if (_store.IsLive(c) && _store.GetName(c).Equals(name, StringComparison.OrdinalIgnoreCase)) return c;
        }
        return NodeStore.None;
    }

    public void Invalidate(uint dirId) => _cache.Remove(dirId);
    public void InvalidateAll() => _cache.Clear();
}
