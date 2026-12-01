using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DiskLens.Core.Memory;

namespace DiskLens.Core.Model;

/// <summary>
/// Append-only UTF-16 name pool. Names are copied straight from native buffers; no <see cref="string"/>
/// objects are created during a scan. Use one <see cref="Writer"/> per thread to avoid contention.
/// </summary>
/// <remarks>
/// Names are immutable once written, so several nodes may share one offset. Each <see cref="Writer"/> keeps a small
/// direct-mapped cache of the names it wrote recently (L1, private), backed by a larger direct-mapped cache shared by
/// every writer of the store (L2, scan-time only, dropped by <see cref="Trim"/>); a repeated name (<c>LICENSE</c>,
/// <c>index.js</c>, <c>en-US</c>, WinSxS component file names, ...) gets the existing offset. A hit is always
/// verified by comparing the characters, so collisions only cost a miss.
/// </remarks>
public sealed unsafe class NameStore : IDisposable
{
    public const int ChunkChars = 32 * 1024;
    public const int MaxNameLength = 0x7FFF; // NameLen bit 15 is reserved

    /// <summary>Shared L2 cache size: 512K entries × 8 bytes = 4 MB while a scan runs.</summary>
    private const int SharedBits = 19;

    /// <summary>
    /// Pool size (chars) before the shared cache is created: small stores (sub-tree rescans, warm-up, tests) de-duplicate
    /// with the per-writer caches only and never pay for the 4 MB array; a volume scan passes it within its first ~2%.
    /// </summary>
    public const long SharedCacheMinChars = 1 << 20;

    private readonly VirtualArray<char> _chars;
    private ulong[]? _shared;
    private readonly Lock _sharedLock = new();
    private bool _trimmed;
    private Writer? _mutatorWriter;
    private readonly Lock _mutatorLock = new();
    private long _cursor;
    private long _dedupHits;
    private long _dedupChars;

    public NameStore(uint capacity = 1u << 31) => _chars = new VirtualArray<char>(capacity);

    public long UsedChars => Volatile.Read(ref _cursor);
    public long CommittedBytes => _chars.CommittedBytes;

    /// <summary>Names that reused an existing offset instead of being appended (statistics; updated when a writer flushes).</summary>
    public long DedupHits => Volatile.Read(ref _dedupHits);

    /// <summary>Characters not appended thanks to de-duplication (statistics; updated when a writer flushes).</summary>
    public long DedupChars => Volatile.Read(ref _dedupChars);

    /// <summary>Reserves <paramref name="count"/> chars and returns the start offset (thread-safe).</summary>
    public uint Reserve(int count)
    {
        long end = Interlocked.Add(ref _cursor, count);
        if (end > _chars.Capacity) throw new InsufficientMemoryException("Name pool capacity exceeded.");
        uint start = (uint)(end - count);
        _chars.EnsureCommitted((uint)end);
        return start;
    }

    /// <summary>Appends a name directly (one interlocked op). Prefer <see cref="Writer"/> in hot loops.</summary>
    public uint Append(ReadOnlySpan<char> name)
    {
        int len = Math.Min(name.Length, MaxNameLength);
        uint off = Reserve(len);
        name[..len].CopyTo(new Span<char>(_chars.Pointer + off, len));
        return off;
    }

    /// <summary>
    /// Appends a name through one store-owned <see cref="Writer"/> under a lock, so repeated names reuse an existing
    /// offset (live updates and subtree rescans going through <see cref="StoreMutator"/>). Thread-safe.
    /// </summary>
    public uint AppendDeduplicated(ReadOnlySpan<char> name)
    {
        lock (_mutatorLock)
        {
            var w = _mutatorWriter ??= new Writer(this);
            uint off = w.Append(name);
            w.FlushStatistics();
            return off;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<char> Get(uint offset, int length) => new(_chars.Pointer + offset, length);

    /// <summary>
    /// End of a scan: drops the shared de-duplication cache and decommits the pool beyond <see cref="UsedChars"/>.
    /// Returns the native bytes released. Writers used later keep de-duplicating with their own (small) cache only;
    /// the 4 MB shared cache is not allocated again.
    /// </summary>
    public long Trim()
    {
        lock (_sharedLock)
        {
            Volatile.Write(ref _trimmed, true);
            Volatile.Write(ref _shared, null);
        }
        return _chars.Trim((uint)Math.Min(UsedChars, _chars.Capacity));
    }

    /// <summary>
    /// The scan-time shared cache: allocated once (under a lock, so writers starting together do not each allocate a 4 MB
    /// array), and only after the pool passed <see cref="SharedCacheMinChars"/>; null before that and after <see cref="Trim"/>.
    /// </summary>
    private ulong[]? SharedCache
    {
        get
        {
            ulong[]? t = Volatile.Read(ref _shared);
            if (t != null || Volatile.Read(ref _trimmed) || Volatile.Read(ref _cursor) < SharedCacheMinChars) return t;
            lock (_sharedLock)
            {
                if (_shared == null && !_trimmed) Volatile.Write(ref _shared, new ulong[1 << SharedBits]);
                return _shared;
            }
        }
    }

    public void Dispose() => _chars.Dispose();

    /// <summary>Per-thread bump allocator over 32K-char chunks of the shared pool, with name de-duplication. Not thread-safe.</summary>
    public sealed class Writer
    {
        /// <summary>Direct-mapped cache size (entries). 8K entries × 8 bytes = 64 KB per writer (below the LOH threshold).</summary>
        private const int CacheBits = 13;
        private const int CacheMask = (1 << CacheBits) - 1;
        /// <summary>Names shorter than this are appended as is (an offset hit saves too little to pay for the probe).</summary>
        private const int MinDedupLength = 3;
        /// <summary>Longer names are rarely repeated; skip hashing them.</summary>
        private const int MaxDedupLength = 96;

        private readonly NameStore _store;
        private uint _pos;
        private uint _end;
        // Entry: offset (32) | length (16) | hash tag (16); 0 = empty (a real entry always has length >= MinDedupLength).
        // L1 index = hash bits 0..12, L2 index = bits 13..31, tag = bits 48..63.
        private ulong[]? _cache;
        private long _hits;
        private long _savedChars;

        public Writer(NameStore store) => _store = store;

        /// <summary>Appends <paramref name="name"/> (or returns the offset of an identical name this writer wrote recently).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Append(ReadOnlySpan<char> name)
        {
            int len = Math.Min(name.Length, MaxNameLength);
            if ((uint)(len - MinDedupLength) <= MaxDedupLength - MinDedupLength) return AppendDedup(name[..len]);
            return AppendRaw(name[..len]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint AppendRaw(ReadOnlySpan<char> name)
        {
            int len = name.Length;
            if (_end - _pos < (uint)len) Refill(len);
            uint off = _pos;
            name.CopyTo(new Span<char>(_store._chars.Pointer + off, len));
            _pos += (uint)len;
            return off;
        }

        private uint AppendDedup(ReadOnlySpan<char> name)
        {
            ulong[] cache = _cache ??= new ulong[1 << CacheBits];
            ulong h = Hash(name);
            int len = name.Length;
            ulong check = ((ulong)(uint)len << 16) | (h >> 48); // length + tag: the low 32 bits of an entry
            ref ulong slot = ref cache[(int)h & CacheMask];
            if ((uint)slot == check && Matches((uint)(slot >> 32), name)) return Hit((uint)(slot >> 32), len);

            // L2 (shared, scan-time only): entries are published with release semantics after their characters were written.
            ulong[]? shared = _store.SharedCache;
            if (shared == null)
            {
                uint o = AppendRaw(name);
                slot = ((ulong)o << 32) | check;
                return o;
            }
            ref ulong slot2 = ref shared[(int)(h >> 13) & ((1 << SharedBits) - 1)];
            ulong e2 = Volatile.Read(ref slot2);
            if ((uint)e2 == check && Matches((uint)(e2 >> 32), name))
            {
                slot = e2;
                return Hit((uint)(e2 >> 32), len);
            }

            uint off = AppendRaw(name);
            ulong entry = ((ulong)off << 32) | check;
            slot = entry;
            Volatile.Write(ref slot2, entry);
            return off;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Matches(uint offset, ReadOnlySpan<char> name) =>
            new ReadOnlySpan<char>(_store._chars.Pointer + offset, name.Length).SequenceEqual(name);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint Hit(uint offset, int len)
        {
            _hits++;
            _savedChars += len;
            return offset;
        }

        /// <summary>Publishes this writer's de-duplication counters to <see cref="DedupHits"/> / <see cref="DedupChars"/>.</summary>
        public void FlushStatistics()
        {
            if (_hits == 0) return;
            Interlocked.Add(ref _store._dedupHits, _hits);
            Interlocked.Add(ref _store._dedupChars, _savedChars);
            _hits = 0;
            _savedChars = 0;
        }

        /// <summary>Multiply/xor-shift hash over 8-byte words (names are short; this is a cache index, not a defense).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Hash(ReadOnlySpan<char> s)
        {
            ref byte p = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(s));
            int bytes = s.Length * 2;
            ulong h = (ulong)bytes * 0x9E3779B97F4A7C15UL;
            int i = 0;
            for (; i + 8 <= bytes; i += 8)
            {
                h = (h ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i))) * 0xFF51AFD7ED558CCDUL;
                h ^= h >> 32;
            }
            if (i + 4 <= bytes)
            {
                h = (h ^ Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, i))) * 0xC4CEB9FE1A85EC53UL;
                h ^= h >> 32;
                i += 4;
            }
            if (i < bytes)
            {
                h = (h ^ Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref p, i))) * 0xFF51AFD7ED558CCDUL;
                h ^= h >> 32;
            }
            h ^= h >> 29;
            h *= 0xC4CEB9FE1A85EC53UL;
            return h ^ (h >> 32);
        }

        private void Refill(int len)
        {
            int size = Math.Max(ChunkChars, len);
            _pos = _store.Reserve(size);
            _end = _pos + (uint)size;
        }
    }
}
