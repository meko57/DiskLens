using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DiskLens.Core.Model;

/// <summary>Timings of one <see cref="StoreFinalizer.Finalize(NodeStore, out FinalizeStats, CancellationToken)"/> run.</summary>
public readonly record struct FinalizeStats(TimeSpan TotalLockTime, TimeSpan MaxLockTime, int Slices, long ReleasedBytes);

/// <summary>
/// Post-scan finalization: sorts every directory's child block by descending size <b>in place</b>, then releases the
/// memory the store over-committed while growing (<see cref="NodeStore.TrimExcess"/>).
/// </summary>
/// <remarks>
/// The sorted blocks are prepared <b>outside</b> the lock, one slice of directories at a time (at most
/// <see cref="SliceSlots"/> child slots), into a small scratch buffer, and copied back over the original blocks under a
/// short write lock per slice: readers always see a block either fully unsorted or fully sorted, and no second child
/// pool (one u32 per node) is allocated next to the first one.
/// </remarks>
public static unsafe class StoreFinalizer
{
    /// <summary>Child slots per slice (scratch size, and the most copied under one write lock: 2 MB).</summary>
    public const int SliceSlots = 1 << 19;

    /// <summary>Directories per slice at most (bounds the per-slice offset table).</summary>
    public const int SliceDirs = 1 << 16;

    /// <summary>Returns the time spent holding the write lock (all slices).</summary>
    public static TimeSpan Finalize(NodeStore store, CancellationToken ct = default) => Finalize(store, out _, ct).TotalLockTime;

    /// <summary>Finalizes <paramref name="store"/>; <paramref name="stats"/> also reports the longest single write-lock hold.</summary>
    public static FinalizeStats Finalize(NodeStore store, out FinalizeStats stats, CancellationToken ct = default)
    {
        store.Phase = StorePhase.Finalizing;
        var dirs = store.Dirs;
        uint dirCount = dirs.ReadableCount;
        var slots = store.Children.Slots;
        TimeSpan total = TimeSpan.Zero, max = TimeSpan.Zero;
        int slices = 0;
        var sw = new Stopwatch();

        int scratchLen = (int)Math.Min(SliceSlots, Math.Max(1L, store.Children.Used));
        uint* scratch = (uint*)NativeMemory.Alloc((nuint)scratchLen, sizeof(uint));
        var offsets = new int[Math.Min(dirCount, (uint)SliceDirs) + 1]; // 256 KB, not one int per directory of the volume
        try
        {
            var po = new ParallelOptions { CancellationToken = ct };
            uint d0 = 0;
            while (d0 < dirCount)
            {
                // 1) Next slice [d0, d1): directories with more than one child, up to SliceSlots slots in total
                //    (a single bigger directory is sorted on its own, in its own scratch).
                uint d1 = d0;
                int used = 0, n = 0;
                uint* buf = scratch;
                uint[]? big = null;
                while (d1 < dirCount && n < offsets.Length - 1)
                {
                    uint count = Volatile.Read(ref dirs.ChildCount[d1]);
                    if (count > 1)
                    {
                        if (used + (long)count > SliceSlots)
                        {
                            if (n > 0) break;
                            big = new uint[count]; // larger than a whole slice: rare
                        }
                        used += (int)count;
                    }
                    offsets[++n] = used;
                    d1++;
                }
                if (used == 0)
                {
                    d0 = d1;
                    continue;
                }

                // 2) Outside the lock: sorted copies into the scratch buffer (scan writers are done, readers only read).
                fixed (uint* bigPtr = big)
                {
                    if (bigPtr != null) buf = bigPtr;
                    nint bufAddr = (nint)buf;
                    uint first = d0;
                    Parallel.For(0, n, po, i =>
                    {
                        uint d = first + (uint)i;
                        int len = offsets[i + 1] - offsets[i];
                        if (len < 2) return;
                        var dst = new Span<uint>((uint*)bufAddr + offsets[i], len);
                        slots.AsSpan(dirs.ChildStart[d], len).CopyTo(dst);
                        long[] keys = ArrayPool<long>.Shared.Rent(len);
                        Span<long> k = keys.AsSpan(0, len);
                        for (int j = 0; j < len; j++) k[j] = -SortWeight(store, dst[j]); // descending
                        k.Sort(dst);
                        ArrayPool<long>.Shared.Return(keys);
                    });

                    // 3) Under the write lock: copy the slice back over the original blocks.
                    sw.Restart();
                    store.Lock.EnterWriteLock();
                    try
                    {
                        for (int i = 0; i < n; i++)
                        {
                            int len = offsets[i + 1] - offsets[i];
                            if (len < 2) continue;
                            uint d = d0 + (uint)i;
                            new ReadOnlySpan<uint>(buf + offsets[i], len).CopyTo(slots.AsSpan(dirs.ChildStart[d], len));
                        }
                    }
                    finally
                    {
                        store.Lock.ExitWriteLock();
                    }
                }
                sw.Stop();
                total += sw.Elapsed;
                if (sw.Elapsed > max) max = sw.Elapsed;
                slices++;
                d0 = d1;
            }
        }
        finally
        {
            NativeMemory.Free(scratch);
        }

        // 4) Release over-committed memory, publish the final phase. The side tables lock themselves (outside the store
        //    lock); decommitting the untouched array tails is cheap enough for the write lock.
        store.HardLinks.Compact();
        store.LinkCount.Trim();
        long released;
        sw.Restart();
        store.Lock.EnterWriteLock();
        try
        {
            released = store.TrimExcess();
            store.Phase = StorePhase.Complete;
            store.BumpVersion();
        }
        finally
        {
            store.Lock.ExitWriteLock();
        }
        sw.Stop();
        total += sw.Elapsed;
        if (sw.Elapsed > max) max = sw.Elapsed;
        stats = new FinalizeStats(total, max, slices, released);
        return stats;
    }

    /// <summary>Weight used for the canonical (descending) child order.</summary>
    public static long SortWeight(NodeStore store, uint node)
    {
        ushort f = store.Flags[node];
        if ((f & (ushort)NodeFlags.Deleted) != 0) return -1;
        if ((f & (ushort)NodeFlags.IsDir) != 0)
        {
            uint d = store.DirIdOf[node];
            return d == NodeStore.None ? 0 : store.Dirs.TotSize[d];
        }
        return (f & (ushort)NodeFlags.HardLinkSecondary) != 0 ? 0 : store.Size[node];
    }
}
