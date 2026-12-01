using DiskLens.Treemap;

namespace DiskLens.Treemap.Tests;

/// <summary>Array-backed tree: node ids are indices; children blocks live in one flat array.</summary>
internal sealed class ArrayTree
{
    public int[] ChildStart = [];
    public int[] ChildCount = [];
    public uint[] Children = [];
    public long[] Weight = [];
    public bool[] IsDir = [];
    public ushort[] Key = [];
    public uint[] Parent = [];
    public int Count;

    public ArrayTreeSource Source(bool sortedHint = true) => new(this, sortedHint);

    public uint ParentOf(uint node) => node < (uint)Count ? Parent[node] : TmRect.NoNode;

    /// <summary>
    /// Deterministic disk-like tree: directories with 1-5 subdirectories (fewer when deep), log-normal
    /// file counts and sizes, a few huge directories, Zipf-distributed extension keys. Directory weights
    /// are subtree sums; children are sorted by weight descending when <paramref name="sortChildren"/>.
    /// </summary>
    public static ArrayTree Generate(int nodeCount, int seed, bool sortChildren = true)
    {
        var rng = new Random(seed);
        var t = new ArrayTree
        {
            ChildStart = new int[nodeCount],
            ChildCount = new int[nodeCount],
            Children = new uint[nodeCount],
            Weight = new long[nodeCount],
            IsDir = new bool[nodeCount],
            Key = new ushort[nodeCount],
            Parent = new uint[nodeCount],
        };
        var depth = new byte[nodeCount];
        t.IsDir[0] = true;
        t.Parent[0] = TmRect.NoNode;
        int next = 1;
        for (int q = 0; q < next && next < nodeCount; q++)
        {
            if (!t.IsDir[q]) continue;
            int d = depth[q];
            int subdirs = q == 0 ? 24 : d < 7 ? rng.Next(1, 6) : rng.Next(0, 3);
            int files = (int)Math.Exp(rng.NextDouble() * 4.6); // 1..~100
            if (rng.Next(200) == 0) files = rng.Next(2000, 8000);
            t.ChildStart[q] = next;
            int made = 0;
            for (int i = 0; i < subdirs && next < nodeCount; i++, made++)
            {
                int c = next++;
                t.IsDir[c] = true;
                t.Parent[c] = (uint)q;
                depth[c] = (byte)Math.Min(255, d + 1);
            }
            for (int i = 0; i < files && next < nodeCount; i++, made++)
            {
                int c = next++;
                t.Parent[c] = (uint)q;
                t.Weight[c] = (long)Math.Exp(Normal(rng, 9.5, 2.6)) + 1;
                t.Key[c] = (ushort)(1 + (int)(300 * Math.Pow(rng.NextDouble(), 3)));
            }
            t.ChildCount[q] = made;
        }
        t.Count = next;
        for (int i = 0; i < next; i++) t.Children[i] = (uint)i;
        // Children ids are larger than their parent's id (BFS), so a reverse pass sums subtrees.
        for (int i = next - 1; i > 0; i--) t.Weight[t.Parent[i]] += t.Weight[i];
        if (sortChildren) t.SortChildren();
        return t;
    }

    public void SortChildren()
    {
        var keys = new long[1024];
        for (int n = 0; n < Count; n++)
        {
            int c = ChildCount[n];
            if (c < 2) continue;
            if (keys.Length < c) keys = new long[c * 2];
            var block = Children.AsSpan(ChildStart[n], c);
            for (int i = 0; i < c; i++) keys[i] = -Weight[block[i]];
            keys.AsSpan(0, c).Sort(block);
        }
    }

    private static double Normal(Random rng, double mean, double sd)
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
        return mean + sd * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}

internal readonly struct ArrayTreeSource(ArrayTree tree, bool sortedHint) : ITreemapSource
{
    public ReadOnlySpan<uint> GetChildren(uint node) => tree.Children.AsSpan(tree.ChildStart[node], tree.ChildCount[node]);
    public int ChildCount(uint node) => tree.ChildCount[node];
    public long Weight(uint node) => tree.Weight[node];
    public bool IsContainer(uint node) => tree.IsDir[node];
    public ushort ColorKey(uint node) => tree.Key[node];
    public bool IsSortedDescending => sortedHint;
}

/// <summary>Hand-built trees for geometry tests. Directory weights are subtree sums.</summary>
internal sealed class TreeBuilder
{
    private readonly List<uint> _parent = [TmRect.NoNode];
    private readonly List<long> _own = [0];
    private readonly List<bool> _dir = [true];
    private readonly List<ushort> _key = [0];

    public const uint Root = 0;

    public uint Dir(uint parent)
    {
        _parent.Add(parent);
        _own.Add(0);
        _dir.Add(true);
        _key.Add(0);
        return (uint)(_parent.Count - 1);
    }

    public uint File(uint parent, long weight, ushort key = 1)
    {
        _parent.Add(parent);
        _own.Add(weight);
        _dir.Add(false);
        _key.Add(key);
        return (uint)(_parent.Count - 1);
    }

    /// <summary>Freezes the tree; children keep insertion order unless <paramref name="sort"/>.</summary>
    public ArrayTree Build(bool sort = false)
    {
        int n = _parent.Count;
        var t = new ArrayTree
        {
            Count = n,
            ChildStart = new int[n],
            ChildCount = new int[n],
            Children = new uint[n],
            Weight = [.. _own],
            IsDir = [.. _dir],
            Key = [.. _key],
            Parent = [.. _parent],
        };
        for (int i = 1; i < n; i++) t.ChildCount[_parent[i]]++;
        int pos = 0;
        for (int i = 0; i < n; i++)
        {
            t.ChildStart[i] = pos;
            pos += t.ChildCount[i];
        }
        var fill = new int[n];
        for (int i = 1; i < n; i++)
        {
            uint p = _parent[i];
            t.Children[t.ChildStart[p] + fill[p]++] = (uint)i;
        }
        // Parents are created before children, so a reverse pass sums subtrees (own weights may be <= 0).
        for (int i = n - 1; i > 0; i--)
            if (t.Weight[i] > 0) t.Weight[_parent[i]] += t.Weight[i];
        if (sort) t.SortChildren();
        return t;
    }

    /// <summary>Root with one file per weight, in the given order.</summary>
    public static ArrayTree Flat(params long[] weights)
    {
        var b = new TreeBuilder();
        for (int i = 0; i < weights.Length; i++) b.File(Root, weights[i], (ushort)(1 + i % 20));
        return b.Build();
    }
}

internal static class Fnv
{
    public static ulong Hash(ReadOnlySpan<uint> data, ulong h = 14695981039346656037UL)
    {
        foreach (uint v in data)
        {
            h ^= v;
            h *= 1099511628211UL;
        }
        return h;
    }
}
