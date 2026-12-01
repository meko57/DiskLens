using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Metadata;

namespace DiskLens.Live;

/// <summary>
/// Facade the App uses for live updates: picks <see cref="UsnJournalWatcher"/> when the process is elevated, the
/// volume is NTFS/ReFS with an active journal and the store has an FRN map; otherwise
/// <see cref="DirectoryChangeWatcher"/>. Forwards the watcher's events (posted to
/// <see cref="LiveOptions.EventContext"/> when set).
/// </summary>
/// <example>
/// <code>
/// var live = new LiveUpdateService(new LiveOptions { EventContext = SynchronizationContext.Current },
///                                  rescanEngineFactory: _ => new DirScanEngine());
/// var session = ScanRunner.Start(request, engines, configure: s => live.AttachWhenComplete(s));
/// live.BatchApplied += (version, dirs) => tree.Refresh(version, dirs);
/// // WM_DEVICECHANGE: DBT_DEVICEQUERYREMOVE → live.CloseVolumeHandles(guid); QUERYREMOVEFAILED → live.Reopen();
/// </code>
/// </example>
public sealed class LiveUpdateService : ILiveWatcher
{
    private readonly LiveOptions _opt;
    private readonly Func<ScanRequest, IScanEngine>? _rescanEngineFactory;
    private readonly Func<NodeStore, IFileMetadataSource>? _metadataFactory;
    private readonly Lock _lock = new();
    private readonly LiveCounters _emptyCounters = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ILiveWatcher? _current;
    /// <summary>The watcher <see cref="Dispose"/> took from <see cref="_current"/> (a second Dispose waits for it too).</summary>
    private ILiveWatcher? _last;
    private ScanSession? _session;
    private bool _attached;
    /// <summary>The volume path of a CloseVolumeHandles not yet followed by Reopen: every watcher created meanwhile starts closed.</summary>
    private string? _closedVolume;
    private int _disposed;

    /// <param name="rescanEngineFactory">Engine for subtree rescans (default Core <see cref="ReferenceWalker"/>; pass the directory engine).</param>
    /// <param name="metadataFactory">Metadata source per store (default <see cref="NativeFileMetadataSource.ForStore"/>; the MFT adapter can be plugged in here).</param>
    public LiveUpdateService(LiveOptions? options = null, Func<ScanRequest, IScanEngine>? rescanEngineFactory = null,
        Func<NodeStore, IFileMetadataSource>? metadataFactory = null)
    {
        _opt = options ?? new LiveOptions();
        _rescanEngineFactory = rescanEngineFactory;
        _metadataFactory = metadataFactory;
    }

    /// <summary>The active watcher (null before start).</summary>
    public ILiveWatcher? Current { get { lock (_lock) return _current; } }

    public LiveWatcherKind Kind => Current switch
    {
        UsnJournalWatcher => LiveWatcherKind.Usn,
        DirectoryChangeWatcher => LiveWatcherKind.Directory,
        _ => LiveWatcherKind.None,
    };

    /// <summary>Why a fallback happened (e.g. the journal could not be opened), for the status bar tooltip.</summary>
    public string? Notice { get; private set; }

    /// <summary>Machine-readable reason for <see cref="Notice"/> (the App localizes this, not the text).</summary>
    public LiveFallbackReason FallbackReason { get; private set; }

    public LiveState State => Current?.State ?? LiveState.Off;
    public LiveCounters Counters => Current?.Counters ?? _emptyCounters;

    /// <summary>True once the service was disposed and the watcher it used last has stopped (see <see cref="ILiveWatcher.IsStopped"/>).</summary>
    public bool IsStopped => _stopped.Task.IsCompleted;

    /// <inheritdoc/>
    public Task Stopped => _stopped.Task;
    public event Action<LiveState>? StateChanged;
    public event Action<long, IReadOnlyCollection<uint>>? BatchApplied;

    /// <summary>The selection rule (plan §3): USN only when elevated, NTFS/ReFS, journal active and an FRN map exists.</summary>
    public static LiveWatcherKind Choose(bool elevated, VolumeInfo? volume, bool journalActive, bool storeHasFrnMap)
    {
        if (volume == null) return LiveWatcherKind.Directory;
        return elevated && (volume.IsNtfs || volume.IsReFs) && journalActive && storeHasFrnMap
            ? LiveWatcherKind.Usn
            : LiveWatcherKind.Directory;
    }

    /// <summary>Picks the watcher for <paramref name="session"/> and starts capturing before the scan runs.</summary>
    public void StartEarly(ScanSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_lock)
        {
            if (_current != null) throw new InvalidOperationException("Live updates were already started.");
            _session = session;
        }
        var vol = session.Volume;
        bool elevated = Privileges.IsElevated;
        bool journal = false;
        if (elevated && (vol.IsNtfs || vol.IsReFs) && vol.DevicePath != null)
            journal = UsnJournalWatcher.TryQueryJournal(vol.DevicePath, out _, out _);
        // The FRN map is built by the MFT engine and by the directory engine on NTFS (not by the reference walker).
        bool expectFrn = vol.IsNtfs && session.Request.Engine != ScanEngineKind.Reference;

        if (Choose(elevated, vol, journal, expectFrn) == LiveWatcherKind.Usn)
        {
            var usn = new UsnJournalWatcher(_opt, NewRescanner(session), _metadataFactory);
            PreClose(usn);
            usn.StartEarly(session);
            if (usn.State != LiveState.Off || usn.IsClosedForDevice)
            {
                Use(usn);
                return;
            }
            Notice = usn.Counters.LastError;
            FallbackReason = LiveFallbackReason.JournalUnavailable;
            usn.Dispose();
        }
        var dir = new DirectoryChangeWatcher(_opt, NewRescanner(session), _metadataFactory);
        PreClose(dir);
        Use(dir);
        dir.StartEarly(session);
    }

    /// <summary>A watcher created after CloseVolumeHandles (and before Reopen) must not open any handle on that volume.</summary>
    private void PreClose(ILiveWatcher watcher)
    {
        string? closed;
        lock (_lock) closed = _closedVolume;
        if (closed != null) watcher.CloseVolumeHandles(closed);
    }

    /// <summary><see cref="StartEarly"/> now and <see cref="Attach"/> as soon as the scan completes (or is cancelled).
    /// Call it from <see cref="ScanRunner.Start"/>'s <c>configure</c> callback.</summary>
    public void AttachWhenComplete(ScanSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        StartEarly(session);
        void OnPhase(ScanSession s, ScanPhase phase)
        {
            if (phase is ScanPhase.Complete or ScanPhase.Cancelled)
            {
                s.PhaseChanged -= OnPhase;
                if (s.Store is { } store && Volatile.Read(ref _disposed) == 0) TryAttach(store);
            }
            else if (phase == ScanPhase.Failed)
            {
                s.PhaseChanged -= OnPhase;
                Current?.Dispose();
            }
        }
        session.PhaseChanged += OnPhase;
        if (session.Phase is ScanPhase.Complete or ScanPhase.Cancelled) OnPhase(session, session.Phase);
    }

    /// <summary>
    /// <see cref="Attach"/> from the scan runner's PhaseChanged callback: an exception there would be caught by
    /// <see cref="ScanRunner"/> and turn a successful scan into a failed one, so live failures only switch live
    /// updates off (<see cref="FallbackReason"/> = <see cref="LiveFallbackReason.AttachFailed"/>).
    /// </summary>
    private void TryAttach(NodeStore store)
    {
        try
        {
            Attach(store);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Disposed between the check and the attach.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice = ex.Message;
            FallbackReason = LiveFallbackReason.AttachFailed;
            ILiveWatcher? w;
            lock (_lock) w = _current;
            w?.Dispose(); // state → Off (forwarded to StateChanged)
        }
    }

    public void Attach(NodeStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ILiveWatcher? current;
        ScanSession? session;
        lock (_lock)
        {
            if (_attached) return;
            _attached = true;
            current = _current;
            session = _session;
        }
        if (current == null)
        {
            session ??= new ScanSession(new ScanRequest { RootPath = store.RootPath }, store.Volume ?? VolumeInspector.Inspect(store.RootPath));
            lock (_lock) _attached = false;
            StartEarly(session);
            lock (_lock)
            {
                _attached = true;
                current = _current;
            }
        }
        if (current is UsnJournalWatcher usn && store.Frn == null)
        {
            // The engine did not build an FRN map after all: fall back (changes made during the scan may be missed).
            Notice = "No FRN map in the store; using the directory watcher.";
            FallbackReason = LiveFallbackReason.NoFrnMap;
            usn.Dispose();
            var dir = new DirectoryChangeWatcher(_opt, NewRescanner(session), _metadataFactory);
            PreClose(dir);
            Use(dir);
            dir.Start(store, session!);
            return;
        }
        current!.Attach(store);
    }

    public void Start(NodeStore store, ScanSession session)
    {
        StartEarly(session);
        Attach(store);
    }

    /// <inheritdoc/>
    /// <remarks>Also remembered by the service: a watcher it creates before <see cref="Reopen"/> (a late start, the
    /// USN → directory-watcher fallback at attach) starts closed.</remarks>
    public void CloseVolumeHandles(string volumeGuidPath)
    {
        if (string.IsNullOrEmpty(volumeGuidPath)) return;
        ILiveWatcher? w;
        lock (_lock)
        {
            // Same lock as Use: a watcher is either current now (closed here) or sees the remembered volume in Use.
            _closedVolume = volumeGuidPath;
            w = _current;
        }
        w?.CloseVolumeHandles(volumeGuidPath);
    }

    public void Reopen()
    {
        ILiveWatcher? w;
        lock (_lock)
        {
            _closedVolume = null;
            w = _current;
        }
        w?.Reopen();
    }

    /// <inheritdoc/>
    public Task<bool> RefreshWatchScope() => Current?.RefreshWatchScope() ?? Task.FromResult(false);

    /// <summary>
    /// Disposes the current watcher: returns once its thread has stopped (no time limit; see <see cref="ILiveWatcher"/>),
    /// after which the store may be freed. <see cref="Stopped"/> completes when that watcher has stopped.
    /// </summary>
    /// <remarks>Every call waits, also a second one made while the first is still waiting (e.g. the scan thread's
    /// attach-failure path and the App's background dispose): each caller may free the store once its call returns.
    /// A watcher that <see cref="StartEarly"/> or the attach-time fallback creates concurrently is disposed by them
    /// (they throw <see cref="ObjectDisposedException"/>), so no watcher outlives the service.</remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            ILiveWatcher? last;
            lock (_lock) last = _last ?? _current;
            last?.Dispose(); // returns once that watcher's thread has exited (unless called on that thread)
            return;
        }
        ILiveWatcher? w;
        lock (_lock)
        {
            w = _current;
            _current = null;
            _last = w;
        }
        w?.Dispose();
        if (w == null || w.IsStopped) _stopped.TrySetResult();
        else w.Stopped.ContinueWith(_ => _stopped.TrySetResult(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private SubtreeRescanner NewRescanner(ScanSession? session) => new(_rescanEngineFactory, session?.Request.Options);

    /// <summary>Test hook: runs right before a new watcher becomes <see cref="Current"/> (to race a Dispose with it).</summary>
    internal Action<ILiveWatcher>? TestBeforeUse { get; set; }

    /// <summary>
    /// Makes <paramref name="watcher"/> the current one. After <see cref="Dispose"/> (which may run concurrently with
    /// <see cref="StartEarly"/> or the attach-time fallback) the watcher is disposed instead and the call throws: a
    /// watcher registered after Dispose took <see cref="_current"/> would never be stopped and could attach to, and
    /// write into, a store its owner has already freed. A <see cref="CloseVolumeHandles"/> that came after the caller's
    /// <see cref="PreClose"/> (it could not reach a watcher that was not current yet) is applied here, before the
    /// caller starts or attaches the watcher.
    /// </summary>
    private void Use(ILiveWatcher watcher)
    {
        TestBeforeUse?.Invoke(watcher);
        bool disposed;
        string? closed;
        lock (_lock)
        {
            disposed = Volatile.Read(ref _disposed) != 0;
            if (!disposed) _current = watcher;
            closed = _closedVolume;
        }
        if (disposed)
        {
            watcher.Dispose();
            throw new ObjectDisposedException(nameof(LiveUpdateService));
        }
        watcher.StateChanged += s => Post(() => StateChanged?.Invoke(s));
        watcher.BatchApplied += (v, dirs) => Post(() => BatchApplied?.Invoke(v, dirs));
        if (closed != null) watcher.CloseVolumeHandles(closed); // idempotent when PreClose already did it
        Post(() => StateChanged?.Invoke(watcher.State));
    }

    /// <summary>
    /// Raises an event on <see cref="LiveOptions.EventContext"/> (asynchronously: the watcher thread never waits for the
    /// UI thread, so a Dispose that blocks the UI thread cannot deadlock with it) or inline. A context that can no longer
    /// accept work (a WinForms context whose marshaling window is gone at shutdown) drops the event instead of throwing
    /// on a watcher or I/O completion thread, where an exception would end the process.
    /// </summary>
    private void Post(Action action)
    {
        var ctx = _opt.EventContext;
        if (ctx == null)
        {
            action();
            return;
        }
        try
        {
            ctx.Post(static a => ((Action)a!)(), action);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // ObjectDisposedException / InvalidOperationException (no window handle), InvalidAsynchronousStateException.
        }
    }
}
