using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Engines.Mft;
using DiskLens.Live;
using DiskLens.Live.Metadata;

namespace DiskLens.App.Services;

/// <summary>
/// One <see cref="LiveUpdateService"/> per scan plus everything it needs: the directory engine for subtree rescans
/// (with a node-capacity hint that a re-root can raise, see <see cref="EnsureRescanCapacity"/>) and the metadata sources
/// it was given (owned and disposed here, because the watchers do not dispose sources that came from a factory).
/// Events are posted to the UI context.
/// </summary>
/// <remarks>
/// <para><b>Store lifetime</b> (Live contract, see <see cref="ILiveWatcher"/>): the watcher never touches the store again
/// once <see cref="LiveUpdateService.Stopped"/> has completed. <see cref="LiveUpdateService.Dispose"/> normally returns
/// only after that (it waits for the watcher thread without a time limit); the one exception is a call made on the
/// watcher's own thread (an event handler without a UI context), which returns while that thread still finishes its
/// batch. So the store reference and the metadata sources are released exactly when
/// <see cref="LiveUpdateService.Stopped"/> completes, never merely because Dispose returned and never on a timing
/// guess.</para>
/// <para>Dispose blocks for as long as the watcher thread needs to see the cancellation (a rescan stuck in a kernel call
/// that cannot be cancelled keeps it waiting), so the App only disposes through <see cref="DisposeInBackground"/> (a
/// pool thread); the UI thread never waits for it.</para>
/// </remarks>
internal sealed class LiveHost : IDisposable
{
    /// <summary>Default node capacity of the temporary stores of live subtree rescans (see <see cref="EnsureRescanCapacity"/>).</summary>
    public const uint RescanNodeCapacity = 1u << 20;

    private readonly List<IDisposable> _owned = [];
    private readonly Lock _lock = new();
    private readonly bool _dirIndexAllocation;
    private readonly Func<ScanRequest, IScanEngine>? _rescanEngineOverride;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StoreLease? _lease;
    private StoreLease? _target;
    private Task? _disposeTask;
    private int _disposed;
    private bool _resourcesReleased;
    private uint _rescanCapacity = RescanNodeCapacity;

    public LiveHost(SynchronizationContext? ui, VolumeInfo volume, ScanOptions? options = null)
        : this(ui, volume, options, rescanEngineFactory: null)
    {
    }

    /// <param name="rescanEngineFactory">Test seam: the subtree rescanner's engine (null: the directory engine with
    /// <see cref="RescanCapacity"/>).</param>
    internal LiveHost(SynchronizationContext? ui, VolumeInfo volume, ScanOptions? options, Func<ScanRequest, IScanEngine>? rescanEngineFactory)
    {
        ArgumentNullException.ThrowIfNull(volume);
        Volume = volume;
        _dirIndexAllocation = options?.IncludeDirIndexAllocation ?? false;
        _rescanEngineOverride = rescanEngineFactory;
        Service = new LiveUpdateService(new LiveOptions { EventContext = ui }, CreateRescanEngineForRequest, CreateMetadataSource);
    }

    public LiveUpdateService Service { get; }

    /// <summary>Volume of the scan this host belongs to (device-removal matching).</summary>
    public VolumeInfo Volume { get; }

    /// <summary>Dispose was called (the watcher may still be stopping: see <see cref="IsStopped"/>).</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// True once the watcher has stopped (<see cref="LiveUpdateService.IsStopped"/>) and this host has disposed its
    /// metadata sources and released its store reference.
    /// </summary>
    public bool IsStopped => _released.Task.IsCompleted;

    /// <summary>Completes when <see cref="IsStopped"/> becomes true (never faults; never before <see cref="Dispose"/>).</summary>
    public Task Stopped => _released.Task;

    /// <summary>Set when starting the early capture threw (live updates are then off; the scan runs anyway).</summary>
    public Exception? StartFailure { get; set; }

    /// <summary>
    /// Diagnostics: <see cref="Dispose"/> returned before the watcher had stopped (it ran on the watcher's own thread), so
    /// the store and the metadata sources were released later, when <see cref="LiveUpdateService.Stopped"/> completed.
    /// </summary>
    public bool ReleaseDeferred { get; private set; }

    /// <summary>
    /// Diagnostics: an unexpected exception from <see cref="LiveUpdateService.Dispose"/>. The store is still released
    /// only through <see cref="LiveUpdateService.Stopped"/>: if that never completes, the store is kept (leaked) rather
    /// than freed under a thread that may still write it.
    /// </summary>
    public Exception? DisposeFailure { get; private set; }

    /// <summary>
    /// Takes a reference on the store the watcher writes. It is released only once the watcher has stopped
    /// (<see cref="LiveUpdateService.Stopped"/>), so the store can never be freed under the applier.
    /// </summary>
    public bool Bind(StoreLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_lock)
        {
            if (IsDisposed || _resourcesReleased || _lease != null || !lease.TryAddRef()) return false;
            _lease = lease;
            _target = lease;
        }
        return true;
    }

    /// <summary>The lease this host holds a reference on (null: not bound, or released once the watcher stopped).</summary>
    internal StoreLease? BoundLease
    {
        get { lock (_lock) return _lease; }
    }

    /// <summary>The lease this host was bound to (kept after the release: which store its watcher writes or wrote).</summary>
    internal StoreLease? Target => Volatile.Read(ref _target);

    /// <summary>
    /// Disposes on a pool thread: the service waits for the watcher thread without a time limit, so this never blocks the
    /// caller (the UI thread). Returns <see cref="Stopped"/>, which completes once the watcher has stopped and the
    /// metadata sources and the store reference were released. Every call returns the same task.
    /// </summary>
    public Task DisposeInBackground()
    {
        lock (_lock) _disposeTask ??= Task.Run(Dispose);
        return Stopped;
    }

    /// <summary>
    /// Re-root support: after a re-root the directory watcher may move its watch to the new root and rescan that root
    /// once (<see cref="ILiveWatcher.RefreshWatchScope"/>). Raises the node capacity of rescan stores so a subtree of
    /// <paramref name="nodes"/> nodes fits; never lowers it (the watch may stay on a larger folder). Returns the capacity.
    /// </summary>
    public uint EnsureRescanCapacity(long nodes)
    {
        uint want = RescanCapacityFor(nodes);
        while (true)
        {
            uint cur = Volatile.Read(ref _rescanCapacity);
            if (want <= cur) return cur;
            if (Interlocked.CompareExchange(ref _rescanCapacity, want, cur) == cur) return want;
        }
    }

    /// <summary>Current node capacity of the rescan stores.</summary>
    public uint RescanCapacity => Volatile.Read(ref _rescanCapacity);

    /// <summary>
    /// Node capacity for rescanning a subtree of <paramref name="nodes"/> nodes: 25 % plus 64 K of headroom for growth,
    /// rounded up to a power of two, between <see cref="RescanNodeCapacity"/> and <see cref="NodeStore.DefaultNodeCapacity"/>.
    /// The capacity is reserved address space only; pages are committed as nodes are added.
    /// </summary>
    internal static uint RescanCapacityFor(long nodes)
    {
        if (nodes <= 0) return RescanNodeCapacity;
        if (nodes >= NodeStore.DefaultNodeCapacity) return NodeStore.DefaultNodeCapacity;
        long want = nodes + nodes / 4 + (1L << 16); // < 2^29: fits a uint
        uint pow = System.Numerics.BitOperations.RoundUpToPowerOf2((uint)want);
        return Math.Clamp(pow, RescanNodeCapacity, NodeStore.DefaultNodeCapacity);
    }

    /// <summary>The subtree rescanner's engine: the directory engine, so rescanned sizes match the main scan.</summary>
    public static IScanEngine CreateRescanEngine(ScanRequest request, uint nodeCapacity = RescanNodeCapacity) =>
        new CapacityHintEngine(new DirScanEngine(), nodeCapacity);

    private IScanEngine CreateRescanEngineForRequest(ScanRequest request) =>
        _rescanEngineOverride?.Invoke(request) ?? CreateRescanEngine(request, RescanCapacity);

    /// <summary>
    /// Test switch (<c>--inject-fault usn</c>): attaching a watcher to a store fails (the metadata source is created at
    /// attach), so the live failure path runs end to end: <c>AttachFailed</c>, its notice and "Live: Off".
    /// </summary>
    public static bool InjectLiveFault { get; set; }

    /// <summary>
    /// The MFT-backed source for MFT stores when elevated (no file is opened at all; exact TotalAllocated and ADS, the
    /// same semantics as the bulk MFT scan); otherwise the default <see cref="NativeFileMetadataSource"/>.
    /// </summary>
    public IFileMetadataSource CreateMetadataSource(NodeStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (InjectLiveFault) throw new InvalidOperationException("Injected live update fault (--inject-fault usn).");
        IFileMetadataSource source = MftMetadataSource.IsApplicable(store)
            ? new MftMetadataSource(store, _dirIndexAllocation)
            : NativeFileMetadataSource.ForStore(store);
        bool dispose = false;
        lock (_lock)
        {
            // Until the watcher has stopped (also after Dispose) it may use the source, which is released with the
            // others then; once released, nothing can use it any more.
            if (_resourcesReleased) dispose = true;
            else _owned.Add((IDisposable)source);
        }
        if (dispose) ((IDisposable)source).Dispose();
        return source;
    }

    /// <summary>
    /// Stops the watcher; blocking (see <see cref="DisposeInBackground"/>). The metadata sources and the store reference
    /// are released when <see cref="LiveUpdateService.Stopped"/> completes: here, when the service has stopped its
    /// watcher, or (a call on the watcher's own thread) as soon as that thread has exited.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Service.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Not expected (the watchers record handler and I/O errors instead of throwing). Stopped stays the only
            // signal that the store is free.
            DisposeFailure = ex;
        }
        var stopped = Service.Stopped;
        if (stopped.IsCompleted)
        {
            ReleaseResources();
            return;
        }
        ReleaseDeferred = true;
        stopped.ContinueWith(static (_, state) => ((LiveHost)state!).ReleaseResources(), this, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Runs once, after the watcher has stopped: disposes the metadata sources, then drops the store reference.</summary>
    private void ReleaseResources()
    {
        IDisposable[] owned;
        StoreLease? lease;
        lock (_lock)
        {
            if (_resourcesReleased) return;
            _resourcesReleased = true;
            owned = [.. _owned];
            _owned.Clear();
            lease = _lease;
            _lease = null;
        }
        try
        {
            foreach (var d in owned)
            {
                try { d.Dispose(); }
                catch (ObjectDisposedException) { }
            }
            lease?.Release();
        }
        finally
        {
            _released.TrySetResult();
        }
    }
}

/// <summary>
/// Runs an engine with <see cref="ScanRequest.NodeCapacityHint"/> set (the subtree rescanner builds its own request
/// without one, and the default capacity reserves 2^28 nodes per temporary store). The store is forwarded to the
/// outer session as soon as the inner engine publishes it.
/// </summary>
internal sealed class CapacityHintEngine : IScanEngine
{
    private readonly IScanEngine _inner;
    private readonly uint _capacity;

    public CapacityHintEngine(IScanEngine inner, uint capacity)
    {
        _inner = inner;
        _capacity = capacity;
    }

    public string Name => _inner.Name;

    public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason) => _inner.CanScan(request, volume, out reason);

    public async Task RunAsync(ScanSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        var request = session.Request.NodeCapacityHint != 0 ? session.Request : session.Request with { NodeCapacityHint = _capacity };
        var inner = new ScanSession(request, session.Volume);
        inner.StoreAvailable += (_, store) => session.PublishStore(store);
        try
        {
            await _inner.RunAsync(inner, ct).ConfigureAwait(false);
        }
        finally
        {
            if (inner.Notice != null) session.Notice = inner.Notice;
            session.UsnJournalId = inner.UsnJournalId;
            session.StartUsn = inner.StartUsn;
        }
    }
}

/// <summary>
/// <see cref="IFileMetadataSource"/> over <see cref="MftFileRecordReader"/> (FSCTL_GET_NTFS_FILE_RECORD): a changed FRN is
/// re-read from the NTFS cache and decoded with the MFT engine's size rules, so nothing is opened (no sharing
/// violations, no cloud hydration) and allocated sizes include ADS and WOF streams exactly like the bulk scan. Any
/// failure (reader unavailable, record unreadable) falls back to the default <see cref="NativeFileMetadataSource"/>.
/// Path queries always use the fallback (metadata only).
/// </summary>
internal sealed class MftMetadataSource : IFileMetadataSource, IVolumeHandleOwner, IDisposable
{
    private readonly VolumeInfo _volume;
    private readonly bool _dirIndex;
    private readonly NativeFileMetadataSource _fallback;
    private readonly Lock _lock = new();
    private MftFileRecordReader? _reader;
    private bool _suspended;
    private bool _failed;
    private bool _disposed;
    private long _mftQueries, _fallbackQueries;

    public MftMetadataSource(NodeStore store, bool includeDirIndexAllocation = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        _volume = store.Volume ?? throw new ArgumentException("The store has no volume.", nameof(store));
        _dirIndex = includeDirIndexAllocation;
        _fallback = NativeFileMetadataSource.ForStore(store);
    }

    /// <summary>Elevated, a local NTFS volume with a device path, and a store built by the MFT engine (same size semantics).</summary>
    public static bool IsApplicable(NodeStore store) =>
        EngineCatalog.IsElevated &&
        string.Equals(store.EngineName, "MFT", StringComparison.Ordinal) &&
        store.Volume is { IsNtfs: true, IsLocal: true } v && v.DevicePath != null;

    /// <summary>Queries answered from the MFT / by the fallback (diagnostics).</summary>
    public long MftQueries => Interlocked.Read(ref _mftQueries);
    public long FallbackQueries => Interlocked.Read(ref _fallbackQueries);

    public MetadataStatus TryQuery(ulong fileId, uint attributesHint, out FileMetadata meta)
    {
        var reader = GetReader();
        if (reader != null)
        {
            try
            {
                // Records whose attribute list is not resident are only partly decodable: the fallback then has the truth.
                if (reader.TryRead(fileId, out var info, _dirIndex) && info.IsComplete)
                {
                    ushort seq = (ushort)(fileId >> 48);
                    meta = default;
                    meta.LinkCount = 1;
                    Interlocked.Increment(ref _mftQueries);
                    // The record was reused by another file: the requested one is gone.
                    if (seq != 0 && info.SequenceNumber != seq) return meta.Status = MetadataStatus.NotFound;
                    meta = Map(in info);
                    return meta.Status;
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException)
            {
                // Handle closed for device removal, or a decode problem: use the fallback below.
            }
        }
        Interlocked.Increment(ref _fallbackQueries);
        return _fallback.TryQuery(fileId, attributesHint, out meta);
    }

    public MetadataStatus TryQuery(string fullPath, out FileMetadata meta) => _fallback.TryQuery(fullPath, out meta);

    internal static FileMetadata Map(in MftRecordInfo info)
    {
        bool dir = info.IsDirectory;
        return new FileMetadata
        {
            Status = MetadataStatus.Ok,
            IsDirectory = dir,
            Attributes = info.Attributes,
            ReparseTag = info.ReparseTag,
            Size = dir ? 0 : info.Size,
            Alloc = dir ? 0 : info.Allocated,
            MTime = info.LastWriteTime,
            LinkCount = (ushort)Math.Clamp(info.LinkCount, 1, ushort.MaxValue),
            FileId = info.Frn,
            Flags = (info.Flags & MetadataFlags.DerivedMask) | (dir ? NodeFlags.IsDir : NodeFlags.None),
        };
    }

    private MftFileRecordReader? GetReader()
    {
        lock (_lock)
        {
            if (_reader != null || _suspended || _failed || _disposed) return _reader;
            try
            {
                _reader = MftFileRecordReader.Open(_volume);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MftValidationException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _failed = true;
            }
            return _reader;
        }
    }

    public void ReleaseHandles()
    {
        MftFileRecordReader? r;
        lock (_lock)
        {
            _suspended = true;
            r = _reader;
            _reader = null;
        }
        r?.Dispose();
        _fallback.ReleaseHandles();
    }

    public void ReacquireHandles()
    {
        lock (_lock) _suspended = false; // the reader is reopened lazily
        _fallback.ReacquireHandles();
    }

    public void Dispose()
    {
        MftFileRecordReader? r;
        lock (_lock)
        {
            _disposed = true;
            r = _reader;
            _reader = null;
        }
        r?.Dispose();
        _fallback.Dispose();
    }
}
