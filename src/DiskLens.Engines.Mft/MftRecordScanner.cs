using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using DiskLens.Core.Scanning;

namespace DiskLens.Engines.Mft;

/// <summary>Result of fetching one record by number (FSCTL_GET_NTFS_FILE_RECORD or a test double).</summary>
public enum MftFetchResult
{
    Ok = 0,
    /// <summary>The record is not in use (NTFS returned a lower record number).</summary>
    NotInUse = 1,
    Error = 2,
}

/// <summary>Fetches a single, cache-coherent copy of a record (used to re-read torn records once).</summary>
internal interface IMftRecordFetcher
{
    int RecordSize { get; }
    MftFetchResult TryFetch(uint record, Span<byte> destination);
}

/// <summary>
/// Streams the MFT: chunked aligned reads (2–4 in flight) into a ring of native buffers, handed through a bounded
/// channel to dedicated parser threads that fill <see cref="MftParseState"/>.
/// </summary>
internal static class MftRecordScanner
{
    public static async Task RunAsync(IMftByteSource source, MftLayout layout, MftParseState state, MftParseWorker[] workers,
        MftScanSettings settings, ScanSession? session, CancellationToken ct)
    {
        var chunks = layout.PlanChunks(settings.ChunkBytes);
        if (chunks.Count == 0) return;
        int chunkBytes = 0;
        foreach (var c in chunks)
        {
            int need = 0;
            foreach (var p in c.Pieces) need = Math.Max(need, p.BufferOffset + p.Length);
            chunkBytes = Math.Max(chunkBytes, need);
        }
        int parsers = Math.Min(workers.Length, chunks.Count);
        int maxInFlight = Math.Clamp(settings.MaxInFlight, 1, 16);
        int bufferCount = Math.Clamp(Math.Min(settings.BufferCount, chunks.Count), Math.Min(2, chunks.Count), 64);

        var buffers = new NativeBuffer[bufferCount];
        var free = Channel.CreateBounded<NativeBuffer>(new BoundedChannelOptions(bufferCount) { SingleReader = true });
        var work = Channel.CreateBounded<(MftChunk Chunk, NativeBuffer Buffer)>(new BoundedChannelOptions(bufferCount) { SingleWriter = false });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reads = new List<Task>(chunks.Count);
        Task[] parserTasks = [];
        Exception? failure = null;
        try
        {
            for (int i = 0; i < bufferCount; i++)
            {
                buffers[i] = new NativeBuffer(chunkBytes);
                free.Writer.TryWrite(buffers[i]);
            }

            parserTasks = new Task[parsers];
            for (int t = 0; t < parsers; t++)
            {
                var worker = workers[t];
                parserTasks[t] = Task.Factory.StartNew(() => ParserLoop(worker, work.Reader, free.Writer, session, cts),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            using var inFlight = new SemaphoreSlim(maxInFlight, maxInFlight);
            try
            {
                foreach (var chunk in chunks)
                {
                    NativeBuffer buf = await free.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
                    await inFlight.WaitAsync(cts.Token).ConfigureAwait(false);
                    reads.Add(ReadChunkAsync(source, chunk, buf, work.Writer, inFlight, session, cts));
                    if (reads.Count > 64) reads.RemoveAll(r => r.IsCompletedSuccessfully);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                cts.Cancel();
            }

            // Outstanding reads must finish before their buffers can be freed.
            try { await Task.WhenAll(reads).ConfigureAwait(false); }
            catch (Exception ex) { failure = Prefer(failure, ex); cts.Cancel(); }
        }
        finally
        {
            work.Writer.TryComplete();
            try { await Task.WhenAll(parserTasks).ConfigureAwait(false); }
            catch (Exception ex) { failure = Prefer(failure, ex); }
            foreach (var b in buffers) ((IDisposable?)b)?.Dispose();
        }

        ct.ThrowIfCancellationRequested();
        if (failure != null) ExceptionDispatchInfo.Capture(Unwrap(failure)).Throw();
    }

    private static async Task ReadChunkAsync(IMftByteSource source, MftChunk chunk, NativeBuffer buf,
        ChannelWriter<(MftChunk, NativeBuffer)> work, SemaphoreSlim inFlight, ScanSession? session, CancellationTokenSource cts)
    {
        try
        {
            Memory<byte> mem = buf.Memory;
            foreach (var p in chunk.Pieces)
            {
                int done = 0;
                while (done < p.Length)
                {
                    int n = await source.ReadAsync(p.VolumeOffset + done, mem.Slice(p.BufferOffset + done, p.Length - done), cts.Token).ConfigureAwait(false);
                    if (n <= 0) throw new IOException("Unexpected end of the volume while reading the MFT.");
                    done += n;
                }
            }
            session?.AddBytes(chunk.ReadBytes);
            if (!work.TryWrite((chunk, buf))) throw new InvalidOperationException("MFT work channel is full.");
        }
        catch
        {
            cts.Cancel();
            throw;
        }
        finally
        {
            inFlight.Release();
        }
    }

    private static void ParserLoop(MftParseWorker worker, ChannelReader<(MftChunk Chunk, NativeBuffer Buffer)> reader,
        ChannelWriter<NativeBuffer> free, ScanSession? session, CancellationTokenSource cts)
    {
        try
        {
            while (true)
            {
                if (reader.TryRead(out var item))
                {
                    if (cts.IsCancellationRequested) return;
                    worker.ProcessChunk(item.Buffer.GetSpan()[..item.Chunk.ByteLength], item.Chunk.FirstRecord, item.Chunk.RecordCount);
                    session?.AddItems(item.Chunk.RecordCount);
                    free.TryWrite(item.Buffer);
                    continue;
                }
                if (!reader.WaitToReadAsync(cts.Token).AsTask().GetAwaiter().GetResult()) return;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch
        {
            cts.Cancel();
            throw;
        }
    }

    private static Exception Prefer(Exception? current, Exception next)
    {
        if (current == null) return next;
        if (Unwrap(current) is OperationCanceledException && Unwrap(next) is not OperationCanceledException) return next;
        return current;
    }

    private static Exception Unwrap(Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: > 0 } ae)
        {
            Exception? real = null;
            foreach (var inner in ae.InnerExceptions)
                if (Unwrap(inner) is not OperationCanceledException) { real = inner; break; }
            ex = real ?? ae.InnerExceptions[0];
        }
        return ex;
    }
}
