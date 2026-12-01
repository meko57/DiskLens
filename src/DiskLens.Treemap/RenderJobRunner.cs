using System.Diagnostics;

namespace DiskLens.Treemap;

/// <summary>
/// Produces the layout for a request on the render thread. Return a layout carrying one reference
/// that the runner takes over (a fresh build, or <c>cache.GetOrBuild</c>, which returns a retained one).
/// Take the source's read lock inside the factory (blocking is fine: this is not the UI thread).
/// </summary>
public delegate TreemapLayout LayoutFactory(TreemapLayoutBuilder builder, RenderRequest request, CancellationToken cancellationToken);

/// <summary>A render job: viewport size, options, colors and how to get the layout.</summary>
public sealed class RenderRequest
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required TreemapOptions Options { get; init; }
    public required ColorMap Colors { get; init; }
    public required LayoutFactory Layout { get; init; }

    /// <summary>Caller data copied to <see cref="TreemapFrame.Tag"/> (e.g. root and store version).</summary>
    public object? Tag { get; init; }

    /// <summary>Optional extra cancellation (e.g. the scan session).</summary>
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>Ready-made <see cref="LayoutFactory"/> implementations.</summary>
public static class LayoutFactories
{
    /// <summary>
    /// Builds (or fetches from <paramref name="cache"/>) the layout of <paramref name="root"/> from a struct
    /// source captured by value. <paramref name="enterReadLock"/> may return a lock scope that is disposed
    /// after the build (e.g. NodeStore's read lock).
    /// </summary>
    public static LayoutFactory FromSource<TSrc>(TSrc source, uint root, LayoutCache? cache = null, int weightMode = 0,
        long sourceVersion = 0, Func<IDisposable?>? enterReadLock = null) where TSrc : struct, ITreemapSource
    {
        return (builder, request, ct) =>
        {
            TSrc src = source;
            using IDisposable? scope = enterReadLock?.Invoke();
            if (cache == null) return builder.Build(ref src, root, request.Width, request.Height, request.Options, ct);
            var key = LayoutKey.Create(root, weightMode, request.Width, request.Height, request.Options, sourceVersion);
            return cache.GetOrBuild(key, ref src, builder, request.Options, ct);
        };
    }
}

/// <summary>
/// Single-flight background renderer: at most one job runs; a new <see cref="Submit"/> cancels the
/// running job and replaces a queued one. Layout and raster both observe the cancellation.
/// </summary>
/// <remarks>
/// <para>The returned task completes with the frame (ownership passes to the awaiter, who must
/// <see cref="TreemapFrame.Dispose"/> it, typically when the next frame replaces it), or with
/// <c>null</c> when the job was superseded or cancelled. Exceptions from the factory or the renderer
/// fault the task. Continuations run asynchronously (never inline on the render thread), so awaiting
/// on the UI thread resumes there through its SynchronizationContext.</para>
/// <para>Frames come from a two-slot <see cref="TreemapFramePool"/>: the frame on screen plus the one
/// being rendered.</para>
/// </remarks>
public sealed class RenderJobRunner : IDisposable
{
    private readonly Lock _lock = new();
    private readonly TreemapLayoutBuilder _builder = new();
    private readonly TreemapRenderer _renderer = new();
    private readonly TreemapFramePool _pool;
    private readonly bool _ownsPool;
    private Job? _pending;
    private Job? _running;
    private bool _workerActive;
    private TaskCompletionSource? _idle;
    private bool _disposed;
    private long _sequence;
    private long _completed;
    private long _cancelled;

    private sealed class Job(RenderRequest request, long sequence)
    {
        public RenderRequest Request { get; } = request;
        public long Sequence { get; } = sequence;
        public TaskCompletionSource<TreemapFrame?> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cts { get; } = CancellationTokenSource.CreateLinkedTokenSource(request.CancellationToken);
    }

    public RenderJobRunner(TreemapFramePool? pool = null)
    {
        _ownsPool = pool == null;
        _pool = pool ?? new TreemapFramePool(2);
    }

    /// <summary>The renderer used by the worker (configure before submitting; e.g. MaxDegreeOfParallelism).</summary>
    public TreemapRenderer Renderer => _renderer;

    public bool IsBusy
    {
        get
        {
            lock (_lock) return _workerActive;
        }
    }

    public long CompletedCount => Interlocked.Read(ref _completed);
    public long CancelledCount => Interlocked.Read(ref _cancelled);

    /// <summary>Queues <paramref name="request"/>, cancelling the running job and dropping a queued one.</summary>
    public Task<TreemapFrame?> Submit(RenderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Options);
        ArgumentNullException.ThrowIfNull(request.Colors);
        ArgumentNullException.ThrowIfNull(request.Layout);
        Job job;
        Job? superseded, toCancel;
        bool start = false;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            job = new Job(request, ++_sequence);
            superseded = _pending;
            _pending = job;
            toCancel = _running;
            if (!_workerActive)
            {
                _workerActive = true;
                start = true;
            }
        }
        if (superseded != null) Abandon(superseded);
        CancelQuietly(toCancel);
        if (start) ThreadPool.UnsafeQueueUserWorkItem(static s => s.Worker(), this, preferLocal: false);
        return job.Tcs.Task;
    }

    /// <summary>
    /// Completes when no job is running or queued (immediately when idle). Use it after <see cref="Cancel"/>
    /// before disposing the source a layout factory reads (e.g. the old <c>NodeStore</c>): a cancelled
    /// build only stops at its next cancellation check, and until then it still reads the source.
    /// </summary>
    public Task WaitForIdleAsync()
    {
        lock (_lock)
        {
            if (!_workerActive) return Task.CompletedTask;
            return (_idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    /// <summary>Cancels the running and the queued job (their tasks complete with null).</summary>
    public void Cancel()
    {
        Job? pending, running;
        lock (_lock)
        {
            pending = _pending;
            _pending = null;
            running = _running;
        }
        if (pending != null) Abandon(pending);
        CancelQuietly(running);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Cancel();
        if (_ownsPool)
        {
            // Frames still out there return to a disposed pool and are freed on Dispose.
            _pool.Dispose();
        }
    }

    private void Abandon(Job job)
    {
        job.Tcs.TrySetResult(null);
        job.Cts.Dispose();
        Interlocked.Increment(ref _cancelled);
    }

    private static void CancelQuietly(Job? job)
    {
        if (job == null) return;
        try
        {
            job.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Finished in the meantime.
        }
    }

    private void Worker()
    {
        while (true)
        {
            Job? job;
            TaskCompletionSource? idle = null;
            lock (_lock)
            {
                job = _pending;
                if (job == null)
                {
                    _workerActive = false;
                    idle = _idle;
                    _idle = null;
                }
                else
                {
                    _pending = null;
                    _running = job;
                }
            }
            if (job == null)
            {
                idle?.TrySetResult();
                return;
            }
            try
            {
                Run(job);
            }
            finally
            {
                lock (_lock) _running = null;
                job.Cts.Dispose();
            }
        }
    }

    private void Run(Job job)
    {
        CancellationToken ct = job.Cts.Token;
        RenderRequest req = job.Request;
        TreemapLayout? layout = null;
        TreemapFrame? frame = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            long t0 = Stopwatch.GetTimestamp();
            layout = req.Layout(_builder, req, ct) ?? throw new InvalidOperationException("The layout factory returned null.");
            long t1 = Stopwatch.GetTimestamp();
            ct.ThrowIfCancellationRequested();

            frame = _pool.Rent(req.Width, req.Height);
            frame.SetLayout(layout);
            layout = null; // owned by the frame now
            _renderer.Render(frame.Layout!, req.Colors, req.Options, frame.Target, ct);
            ct.ThrowIfCancellationRequested();

            frame.LayoutTime = Stopwatch.GetElapsedTime(t0, t1);
            frame.RasterTime = Stopwatch.GetElapsedTime(t1);
            frame.Sequence = job.Sequence;
            frame.Tag = req.Tag;
            frame.Options = req.Options;
            frame.Colors = req.Colors;
            if (job.Tcs.TrySetResult(frame))
            {
                frame = null;
                Interlocked.Increment(ref _completed);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            job.Tcs.TrySetException(ex);
        }
        catch (Exception)
        {
            // Cancelled (superseded, Cancel, Dispose or the request's token): no frame.
            job.Tcs.TrySetResult(null);
            Interlocked.Increment(ref _cancelled);
        }
        finally
        {
            frame?.Dispose();
            layout?.Release();
        }
    }
}
