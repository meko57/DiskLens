using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace DiskLens.Core.Model;

/// <summary>
/// Interned, lower-cased (invariant) file extensions. Id 0 = no extension, 0xFFFF = table overflow.
/// Lock-free lookups via span alternate lookup; adds take a lock.
/// </summary>
public sealed class ExtensionTable
{
    public const ushort NoExtension = 0;
    public const ushort Overflow = 0xFFFF;
    public const int MaxExtensionLength = 15;
    private const int MaxIds = 0xFFFF; // ids 1..0xFFFE

    private readonly ConcurrentDictionary<string, ushort> _map = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ushort>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    // Grown on demand (doubling) so small temporary stores don't allocate a 512 KB array on the LOH.
    private string[] _names = new string[64];
    private readonly Lock _addLock = new();
    private int _count = 1;

    public ExtensionTable()
    {
        _lookup = _map.GetAlternateLookup<ReadOnlySpan<char>>();
        _names[NoExtension] = string.Empty;
    }

    /// <summary>Number of ids in use (including id 0).</summary>
    public int Count => Volatile.Read(ref _count);

    public string GetName(ushort id)
    {
        if (id == Overflow) return "*";
        string[] names = Volatile.Read(ref _names);
        return id < names.Length ? names[id] ?? string.Empty : string.Empty;
    }

    /// <summary>Extracts the extension of <paramref name="fileName"/> (text after the last '.', not a leading dot, max 15 chars).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<char> ExtractExtension(ReadOnlySpan<char> fileName)
    {
        int dot = fileName.LastIndexOf('.');
        if (dot <= 0) return default;
        int len = fileName.Length - dot - 1;
        if (len <= 0 || len > MaxExtensionLength) return default;
        return fileName[(dot + 1)..];
    }

    /// <summary>Returns the id for the extension of <paramref name="fileName"/>, adding it if new.</summary>
    public ushort GetOrAddForFileName(ReadOnlySpan<char> fileName) => GetOrAdd(ExtractExtension(fileName));

    /// <summary>Returns the id of <paramref name="extension"/> (any case), adding it if new.</summary>
    public ushort GetOrAdd(ReadOnlySpan<char> extension)
    {
        if (extension.IsEmpty) return NoExtension;
        if (extension.Length > MaxExtensionLength) return NoExtension;
        Span<char> lower = stackalloc char[MaxExtensionLength];
        lower = lower[..extension.Length];
        for (int i = 0; i < extension.Length; i++)
        {
            char c = extension[i];
            lower[i] = c < 128 ? (c is >= 'A' and <= 'Z' ? (char)(c + 32) : c) : char.ToLowerInvariant(c);
        }
        if (_lookup.TryGetValue(lower, out ushort id)) return id;
        return AddSlow(lower);
    }

    /// <summary>Looks up an existing extension id without adding (returns false if unknown).</summary>
    public bool TryGet(ReadOnlySpan<char> extensionLower, out ushort id) => _lookup.TryGetValue(extensionLower, out id);

    private ushort AddSlow(ReadOnlySpan<char> lower)
    {
        lock (_addLock)
        {
            if (_lookup.TryGetValue(lower, out ushort id)) return id;
            int next = _count;
            if (next >= MaxIds) return Overflow;
            string s = lower.ToString();
            if (next >= _names.Length)
            {
                var grown = new string[Math.Min(MaxIds, _names.Length * 2)];
                Array.Copy(_names, grown, _names.Length);
                Volatile.Write(ref _names, grown);
            }
            _names[next] = s;
            Volatile.Write(ref _count, next + 1);
            _map[s] = (ushort)next; // publish after name is visible
            return (ushort)next;
        }
    }
}
