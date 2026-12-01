using System.Diagnostics;
using System.Globalization;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.Engines.Mft;

/// <summary>Tunables of one MFT scan (engine defaults; tests shrink them).</summary>
internal sealed record MftScanSettings
{
    public const int DefaultChunkBytes = 8 * 1024 * 1024;

    public int ChunkBytes { get; init; } = DefaultChunkBytes;
    /// <summary>Concurrent chunk reads (2–4 recommended).</summary>
    public int MaxInFlight { get; init; } = 4;
    /// <summary>Native chunk buffers in the ring (bounds memory: BufferCount × ChunkBytes).</summary>
    public int BufferCount { get; init; } = 8;
    /// <summary>Parser threads; 0 = ProcessorCount − 1.</summary>
    public int ParserThreads { get; init; }
    /// <summary>Validation: maximum fraction of corrupt records before the scan is rejected.</summary>
    public double MaxBadRatio { get; init; } = 0.01;
    public uint NodeCapacity { get; init; } = NodeStore.DefaultNodeCapacity;

    public bool ShowNtfsMetadata { get; init; }
    public bool IncludeDirIndexAllocation { get; init; }
    public bool CountHardLinksOnce { get; init; } = true;

    public static MftScanSettings From(ScanOptions options) => new()
    {
        ShowNtfsMetadata = options.ShowNtfsMetadata,
        IncludeDirIndexAllocation = options.IncludeDirIndexAllocation,
        CountHardLinksOnce = options.CountHardLinksOnce,
        ParserThreads = options.ThreadCount,
    };

    public int ResolveParserThreads() => ParserThreads > 0 ? ParserThreads : Math.Max(1, Environment.ProcessorCount - 1);
}

/// <summary>Counters of one MFT scan.</summary>
public sealed record MftScanStats
{
    public uint RecordCount { get; init; }
    public long InUseRecords { get; init; }
    public long ExtensionRecords { get; init; }
    public long BadRecords { get; init; }
    public long CorruptAttributeRecords { get; init; }
    public long TornRecords { get; init; }
    public long RefetchedRecords { get; init; }
    public long BytesRead { get; init; }
    public TimeSpan ReadTime { get; init; }
    public TimeSpan BuildTime { get; init; }
    public MftBuildStats? Build { get; init; }
}

/// <summary>
/// Volume-independent core of the MFT engine: read + parse (parallel) → torn-record re-read → validation → tree build.
/// The engine runs it over the real volume; tests run it over in-memory or file-backed images.
/// </summary>
internal static class MftScanCore
{
    public static async Task<(NodeStore Store, MftScanStats Stats)> ScanAsync(IMftByteSource source, MftLayout layout, string rootPath,
        MftScanSettings settings, IMftRecordFetcher? fetcher, ScanSession? session, CancellationToken ct)
    {
        var store = new NodeStore(rootPath, settings.NodeCapacity);
        try
        {
            using var state = new MftParseState(layout.RecordCount, layout.RecordSize);
            var sw = Stopwatch.StartNew();
            var workers = new MftParseWorker[settings.ResolveParserThreads()];
            for (int i = 0; i < workers.Length; i++) workers[i] = new MftParseWorker(state, store.Names, settings.IncludeDirIndexAllocation);

            var counting = new CountingSource(source);
            await MftRecordScanner.RunAsync(counting, layout, state, workers, settings, session, ct).ConfigureAwait(false);
            foreach (var w in workers) w.MergeInto(state);
            long torn = state.TornRecords.Count;
            RefetchTorn(state, workers[0], fetcher);
            TimeSpan readTime = sw.Elapsed;

            Validate(state, settings);
            ct.ThrowIfCancellationRequested();

            session?.SetPhase(ScanPhase.Building);
            sw.Restart();
            var build = MftTreeBuilder.Build(state, store, settings, ct);
            var stats = new MftScanStats
            {
                RecordCount = state.RecordCount,
                InUseRecords = state.InUseRecords,
                ExtensionRecords = state.ExtensionRecords,
                BadRecords = state.BadRecords,
                CorruptAttributeRecords = state.CorruptAttributeRecords,
                TornRecords = torn,
                RefetchedRecords = state.RefetchedRecords,
                BytesRead = counting.Bytes,
                ReadTime = readTime,
                BuildTime = sw.Elapsed,
                Build = build,
            };
            return (store, stats);
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    /// <summary>Re-reads every torn record once through the fetcher (cache-coherent copy, fixups detected).</summary>
    private static void RefetchTorn(MftParseState state, MftParseWorker worker, IMftRecordFetcher? fetcher)
    {
        if (state.TornRecords.Count == 0) return;
        var torn = state.TornRecords.ToArray();
        state.TornRecords.Clear();
        if (fetcher == null || fetcher.RecordSize != state.RecordSize)
        {
            state.BadRecords += torn.Length;
            return;
        }
        var buf = new byte[state.RecordSize];
        foreach (uint rec in torn)
        {
            switch (fetcher.TryFetch(rec, buf))
            {
                case MftFetchResult.Ok:
                    state.RefetchedRecords++;
                    worker.ProcessRecord(buf, rec, FixupMode.Detect);
                    break;
                case MftFetchResult.NotInUse:
                    state.RefetchedRecords++;
                    break;
                default:
                    state.BadRecords++;
                    break;
            }
        }
        // Records that are still torn after the single re-read count as bad.
        worker.MergeInto(state);
        state.BadRecords += state.TornRecords.Count;
        state.TornRecords.Clear();
    }

    private static void Validate(MftParseState state, MftScanSettings settings)
    {
        long bad = state.BadRecords + state.CorruptAttributeRecords;
        long total = Math.Max(1, state.RecordCount);
        if (bad > 0 && bad > total * settings.MaxBadRatio)
        {
            throw new MftValidationException(string.Create(CultureInfo.InvariantCulture,
                $"{bad} of {state.RecordCount} MFT records failed validation (limit {settings.MaxBadRatio:P1})."));
        }
    }

    private sealed class CountingSource(IMftByteSource inner) : IMftByteSource
    {
        private long _bytes;
        public long Bytes => Volatile.Read(ref _bytes);

        public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            int n = await inner.ReadAsync(offset, buffer, ct).ConfigureAwait(false);
            Interlocked.Add(ref _bytes, n);
            return n;
        }
    }
}
