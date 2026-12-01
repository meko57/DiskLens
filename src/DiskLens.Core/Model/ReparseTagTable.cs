using System.Collections;
using System.Runtime.CompilerServices;

namespace DiskLens.Core.Model;

/// <summary>
/// NodeId → reparse tag for the nodes with <see cref="NodeFlags.Reparse"/> (tens of thousands on a system volume: WOF,
/// cloud files, junctions). Open-addressing table of two parallel <c>uint</c> arrays (8 bytes per slot) instead of a
/// <c>ConcurrentDictionary</c> (one 40-byte heap node per entry); keeps the members callers used on the dictionary
/// (indexer, <see cref="TryGetValue"/>, <see cref="TryRemove"/>, <see cref="Count"/>, enumeration).
/// </summary>
/// <remarks>Writes take an internal lock (scan workers, live updates); reads are lock-free.</remarks>
public sealed class ReparseTagTable : IEnumerable<KeyValuePair<uint, uint>>
{
    private const uint Empty = 0;
    private const uint Removed = uint.MaxValue; // node + 1 never reaches it (node ids are < 2^32 - 1)
    private const double MaxLoad = 0.7;

    /// <summary>Keys (node + 1, <see cref="Empty"/> or <see cref="Removed"/>) and values, published together.</summary>
    private sealed class Table(int size)
    {
        public readonly uint[] Keys = new uint[size];
        public readonly uint[] Values = new uint[size];
        public int Used; // live + removed slots
    }

    private Table _table = new(0);
    private int _count;
    private readonly Lock _lock = new();

    public int Count => Volatile.Read(ref _count);

    /// <summary>Managed bytes held (statistics).</summary>
    public long AllocatedBytes => Volatile.Read(ref _table).Keys.Length * 8L;

    /// <summary>Tag of <paramref name="node"/>; throws <see cref="KeyNotFoundException"/> when it has none.</summary>
    public uint this[uint node]
    {
        get => TryGetValue(node, out uint tag) ? tag : throw new KeyNotFoundException($"Node {node} has no reparse tag.");
        set => Set(node, value);
    }

    public bool ContainsKey(uint node) => TryGetValue(node, out _);

    public bool TryGetValue(uint node, out uint tag)
    {
        var t = Volatile.Read(ref _table);
        int len = t.Keys.Length;
        if (len != 0 && node != NodeStore.None)
        {
            uint key = node + 1;
            int i = Start(node, len);
            for (int probes = 0; probes < len; probes++)
            {
                uint k = Volatile.Read(ref t.Keys[i]);
                if (k == Empty) break;
                if (k == key)
                {
                    tag = Volatile.Read(ref t.Values[i]);
                    return true;
                }
                if (++i == len) i = 0;
            }
        }
        tag = 0;
        return false;
    }

    public void Set(uint node, uint tag)
    {
        if (node == NodeStore.None) throw new ArgumentOutOfRangeException(nameof(node));
        lock (_lock)
        {
            var t = _table;
            int slot = Find(t, node, out int free);
            if (slot >= 0)
            {
                Volatile.Write(ref t.Values[slot], tag);
                return;
            }
            if (free < 0 || (free >= 0 && t.Keys[free] == Empty && t.Used + 1 > (int)(t.Keys.Length * MaxLoad)))
            {
                t = Rebuild(Math.Max(16, (int)((_count + 1) / MaxLoad * 1.5) + 1));
                Find(t, node, out free);
            }
            if (t.Keys[free] == Empty) t.Used++;
            t.Values[free] = tag;
            Volatile.Write(ref t.Keys[free], node + 1); // publishes the value
            _count++;
        }
    }

    public bool TryRemove(uint node, out uint tag)
    {
        lock (_lock)
        {
            var t = _table;
            int slot = Find(t, node, out _);
            if (slot < 0)
            {
                tag = 0;
                return false;
            }
            tag = t.Values[slot];
            Volatile.Write(ref t.Keys[slot], Removed);
            _count--;
            return true;
        }
    }

    public IEnumerator<KeyValuePair<uint, uint>> GetEnumerator()
    {
        var t = Volatile.Read(ref _table);
        for (int i = 0; i < t.Keys.Length; i++)
        {
            uint k = Volatile.Read(ref t.Keys[i]);
            if (k != Empty && k != Removed) yield return new(k - 1, Volatile.Read(ref t.Values[i]));
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Slot of <paramref name="node"/> or -1; <paramref name="free"/> = first reusable slot on its probe path (or -1 if full).</summary>
    private static int Find(Table t, uint node, out int free)
    {
        free = -1;
        int len = t.Keys.Length;
        if (len == 0) return -1;
        uint key = node + 1;
        int i = Start(node, len);
        for (int probes = 0; probes < len; probes++)
        {
            uint k = t.Keys[i];
            if (k == key) return i;
            if (k == Empty)
            {
                if (free < 0) free = i;
                return -1;
            }
            if (k == Removed && free < 0) free = i;
            if (++i == len) i = 0;
        }
        return -1;
    }

    private Table Rebuild(int size)
    {
        var old = _table;
        var t = new Table(size);
        for (int i = 0; i < old.Keys.Length; i++)
        {
            uint k = old.Keys[i];
            if (k == Empty || k == Removed) continue;
            int j = Start(k - 1, size);
            while (t.Keys[j] != Empty)
                if (++j == size) j = 0;
            t.Keys[j] = k;
            t.Values[j] = old.Values[i];
            t.Used++;
        }
        Volatile.Write(ref _table, t);
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Start(uint node, int length) => (int)(((ulong)(node * 0x9E3779B1u) * (uint)length) >> 32);
}
