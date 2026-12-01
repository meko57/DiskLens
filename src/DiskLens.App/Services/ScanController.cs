using DiskLens.App.Localization;
using DiskLens.App.Startup;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live;

namespace DiskLens.App.Services;

/// <summary>Live update state shown in the status bar ("Canlı: USN | İzleyici | Kapalı | Bayat").</summary>
internal enum LiveMode { Off = 0, Usn = 1, Watcher = 2, Stale = 3 }

/// <summary>
/// Owns the current scan session and store. Starts scans through <see cref="ScanRunner.Start(ScanRequest, VolumeInfo, IReadOnlyList{IScanEngine}, Action{ScanSession})"/>
/// with the engines from <see cref="EngineCatalog"/> (the volume is inspected once), swaps stores safely (the previous
/// store is released only after the UI switched to the new one and the old session finished), owns the live watcher
/// of the shown store (<see cref="LiveHost"/>), and raises its events on the UI synchronization context.
/// </summary>
internal sealed class ScanController : IDisposable
{
    private readonly SynchronizationContext _ui;
    private readonly HashSet<LiveHost> _hosts = [];
    private int _generation;
    private int _stopGeneration = -1;
    private bool _preparing;
    private bool _disposed;
    private LiveHost? _live;

    public ScanController(SynchronizationContext ui) => _ui = ui;

    public ScanSession? Session { get; private set; }

    /// <summary>The lease of the store the UI shows (null before the first scan publishes one).</summary>
    public StoreLease? Current { get; private set; }

    public NodeStore? Store => Current?.Store;

    /// <summary>Root path of the last started scan (or re-root).</summary>
    public string? CurrentPath { get; private set; }

    public ScanRequest? CurrentRequest { get; private set; }

    /// <summary>Engine decision of the current scan (null while preparing).</summary>
    public EngineChoice? CurrentChoice { get; private set; }

    public bool IsPreparing => _preparing;

    public bool IsScanning => _preparing || (Session != null && !IsTerminal(Session.Phase));

    /// <summary>Live update state of the shown store (settable for tests).</summary>
    public LiveMode Live { get; set; } = LiveMode.Off;

    /// <summary>Why live updates fell back or are off (localized by the UI).</summary>
    public LiveFallbackReason LiveFallback { get; private set; }

    /// <summary>English diagnostic text of the fallback (shown with <see cref="LiveFallback"/>).</summary>
    public string? LiveNotice { get; private set; }

    /// <summary>The live watcher host of the shown store (null: live updates off or not attached).</summary>
    internal LiveHost? LiveHost => _live;

    /// <summary>
    /// True when a live watcher keeps the store current. ShellActions then never edits the store itself after a recycle:
    /// the watcher applies the deletion (it is the store's single writer after attach).
    /// </summary>
    /// <remarks>A stale USN watcher has stopped reading the journal (nothing more is applied), so the store is edited
    /// directly then; a stale directory watcher (overflows) keeps applying events.</remarks>
    public bool LiveWatcherActive => Live switch
    {
        LiveMode.Usn or LiveMode.Watcher => true,
        LiveMode.Stale => _live is { IsDisposed: false } h && h.Service.Kind == LiveWatcherKind.Directory,
        _ => false,
    };

    /// <summary>Preparing / phase changes (UI thread).</summary>
    public event Action? StateChanged;

    /// <summary>A new store became <see cref="Current"/> (UI thread). The previous store may be disposed afterwards.</summary>
    public event Action<NodeStore>? StoreAttached;

    /// <summary>A scan reached Complete, Cancelled or Failed (UI thread).</summary>
    public event Action<ScanSession>? ScanFinished;

    /// <summary>A scan could not start (path missing: <see cref="DirectoryNotFoundException"/>; volume query failed) (UI thread).</summary>
    public event Action<string, Exception>? StartFailed;

    /// <summary><see cref="FreeBytesOf"/> changed for the shown store's volume (re-queried after live batches) (UI thread).</summary>
    public event Action? FreeSpaceChanged;

    /// <summary>The engines of the starting scan were chosen (UI thread).</summary>
    public event Action<EngineChoice>? EngineChosen;

    /// <summary><see cref="Live"/>, <see cref="LiveFallback"/> or <see cref="LiveNotice"/> changed (UI thread).</summary>
    public event Action? LiveStateChanged;

    /// <summary>The live watcher applied a batch to the shown store (UI thread): store version, affected DirIds.</summary>
    public event Action<long, IReadOnlyCollection<uint>>? LiveBatchApplied;

    public static bool IsTerminal(ScanPhase p) => p is ScanPhase.Complete or ScanPhase.Cancelled or ScanPhase.Failed;

    /// <summary>How long DBT_DEVICEQUERYREMOVE waits for a cancelled scan on the departing volume to close its handles.</summary>
    internal static readonly TimeSpan QueryRemoveScanWait = TimeSpan.FromSeconds(3);

    /// <param name="request">What to scan.</param>
    /// <param name="live">Start a live watcher for the scan (before it runs; attached when it completes).</param>
    public void Start(ScanRequest request, bool live = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed) return;
        int gen = Interlocked.Increment(ref _generation);
        Session?.Cancellation.Cancel();
        // A new scan of a volume whose removal was announced: the device is evidently still there (a REMOVEPENDING
        // without REMOVECOMPLETE, or a re-inserted device), so its live watcher must not start closed.
        lock (_hosts) _removing.RemoveAll(v => IsOnVolume(request.RootPath, v));
        _preparing = true;
        CurrentPath = request.RootPath;
        CurrentRequest = request;
        CurrentChoice = null;
        // The UI language of the scan names the synthetic MFT nodes: a re-root must not reuse a store named in another.
        string language = Loc.Language;
        TraceTiming.MarkScanStart();
        StateChanged?.Invoke();

        Task.Run(() =>
        {
            LiveHost? host = null;
            try
            {
                if (!Directory.Exists(request.RootPath))
                    throw new DirectoryNotFoundException(request.RootPath);
                var volume = VolumeInspector.Inspect(request.RootPath);
                var choice = EngineCatalog.Choose(request, volume);
                var engines = EngineCatalog.CreateEngines(choice);
                if (live) host = CreateHost(volume, request.Options);
                var h = host;
                var session = ScanRunner.Start(request, volume, engines, s =>
                {
                    // Stop pressed while the target was still being checked (slow network path): cancel right away.
                    if (Volatile.Read(ref _stopGeneration) == gen) s.Cancellation.Cancel();
                    s.StoreAvailable += (ss, store) => OnStoreAvailable(gen, ss, store, h, language);
                    s.PhaseChanged += (ss, phase) => _ui.Post(_ => OnPhase(gen, ss, phase, h), null);
                    // Live capture starts before the scan, so nothing changed during it is missed (plan §3).
                    if (h != null) StartLive(h, s);
                });
                _ui.Post(_ =>
                {
                    if (gen != _generation || _disposed)
                    {
                        session.Cancellation.Cancel();
                        return;
                    }
                    if (_stopGeneration == gen) session.Cancellation.Cancel();
                    Session = session;
                    CurrentChoice = choice;
                    _preparing = false;
                    EngineChosen?.Invoke(choice);
                    StateChanged?.Invoke();
                    // ScanFinished is raised only by OnPhase: every terminal phase change posts there too, so raising
                    // it here as well (fast scans finish before this post runs) fired it twice (double save/trace).
                }, null);
            }
            catch (Exception ex)
            {
                if (host != null) RetireHost(host);
                // Any failure here must reach the UI: otherwise IsPreparing stays true and Scan/Refresh stay disabled.
                _ui.Post(_ =>
                {
                    if (gen != _generation || _disposed) return;
                    _preparing = false;
                    StateChanged?.Invoke();
                    StartFailed?.Invoke(request.RootPath, ex);
                }, null);
            }
        });
    }

    /// <summary>
    /// Re-root without scanning (plan §2a.6): the shown complete MFT store already contains <paramref name="path"/>
    /// (node <paramref name="node"/>); only <see cref="NodeStore.ScanRoot"/> and the current path change. The live
    /// watcher is told right after (<see cref="ILiveWatcher.RefreshWatchScope"/>): the directory watcher moves its watch
    /// to the new root when that is not inside the watched folder (re-root to a parent or a sibling) and rescans it once;
    /// the USN watcher covers the whole volume and ignores it.
    /// </summary>
    public void ReRoot(string path, ScanRequest request, uint node)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(request);
        var store = Store ?? throw new InvalidOperationException("No store to re-root.");
        store.ScanRoot = node;
        CurrentPath = path;
        CurrentRequest = request;
        RefreshLiveScope(store, node);
        StateChanged?.Invoke();
    }

    /// <summary>The last <see cref="ILiveWatcher.RefreshWatchScope"/> a re-root started (true: the watch moved). Tests, diagnostics.</summary>
    internal Task<bool>? LastWatchScopeRefresh { get; private set; }

    private void RefreshLiveScope(NodeStore store, uint node)
    {
        var host = _live;
        if (host == null || host.IsDisposed || !ReferenceEquals(host.Target?.Store, store))
        {
            LastWatchScopeRefresh = null;
            return;
        }
        // A moved watch rescans the new root once, into a temporary store: give it room for that whole subtree (the
        // default rescan capacity is 2^20 nodes; a volume root holds far more). The counts are read without the lock
        // (aligned 64-bit reads; an estimate is enough).
        host.EnsureRescanCapacity(store.GetFileCount(node) + store.GetDirCount(node) + 1);
        Task<bool> refresh;
        try { refresh = host.Service.RefreshWatchScope(); }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            refresh = Task.FromResult(false);
        }
        LastWatchScopeRefresh = refresh;
        if (refresh.IsCompleted) return;
        // Completes on the watcher thread after its next scope check; the moved watch shows up as a normal batch.
        refresh.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Requests cancellation of the running (or still preparing) scan; partial results stay visible.</summary>
    public void Stop()
    {
        if (_preparing) Volatile.Write(ref _stopGeneration, _generation);
        Session?.Cancellation.Cancel();
    }

    /// <summary>
    /// Test seam: runs on the pool thread of a <see cref="StartLiveForCurrent"/> start, right before the watcher starts
    /// (to hold the start open and observe that the UI thread was never blocked by it).
    /// </summary>
    internal Action<LiveHost>? BeforeLiveStart { get; set; }

    /// <summary>
    /// Starts live updates for the shown, finished store (live option switched on after the scan). The host is created,
    /// bound and made <see cref="LiveHost"/> here (so <see cref="StopLive"/> and device removal reach it at once); the
    /// watcher itself starts on a pool thread: it opens the scanned root (on a slow or unreachable SMB share that can
    /// block for the network timeout) and walks the store, which the UI thread must never wait for. True when a start
    /// was begun (its failure is reported through <see cref="LiveFallback"/> later).
    /// </summary>
    public bool StartLiveForCurrent()
    {
        var lease = Current;
        var session = Session;
        if (_disposed || _live != null || lease == null || session == null || !IsTerminal(session.Phase) || session.Phase == ScanPhase.Failed) return false;
        // A previous watcher of this store is still stopping (option switched off and on again quickly): two appliers
        // must never write one store, so start once that one has stopped.
        LiveHost? stopping;
        lock (_hosts) stopping = _hosts.FirstOrDefault(h => ReferenceEquals(h.Target, lease));
        if (stopping != null)
        {
            _startAfter = stopping;
            return false;
        }
        var store = lease.Store;
        var volume = store.Volume ?? session.Volume;
        // The shown store may come from an earlier session (a later scan failed or was stopped before it published a
        // store): never hand the watcher another scan's journal position or root.
        if (!ReferenceEquals(session.Store, store))
            session = new ScanSession(new ScanRequest { RootPath = store.RootPath, Options = session.Request.Options }, volume);
        var host = CreateHost(volume, session.Request.Options);
        if (!host.Bind(lease))
        {
            RetireHost(host);
            return false;
        }
        _live = host;
        var before = BeforeLiveStart;
        var start = session;
        Task.Run(() =>
        {
            Exception? failure = null;
            try
            {
                before?.Invoke(host);
                host.Service.Start(store, start);
            }
            catch (ObjectDisposedException) when (host.IsDisposed)
            {
                // Retired while starting (live switched off, a new store, device removal, exit): a quiet cancel.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failure = ex;
            }
            try { _ui.Post(_ => OnLiveStarted(host, failure), null); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) // incl. ObjectDisposed, InvalidAsynchronousState
            {
                // The UI context is gone (exit): Dispose retires every host.
            }
        });
        UpdateLive();
        return true;
    }

    /// <summary>A <see cref="StartLiveForCurrent"/> start finished on its pool thread (UI thread).</summary>
    private void OnLiveStarted(LiveHost host, Exception? failure)
    {
        if (_disposed) return;
        if (failure != null)
        {
            if (ReferenceEquals(host, _live))
            {
                LiveFallback = LiveFallbackReason.AttachFailed;
                LiveNotice = failure.Message;
                _live = null;
            }
            if (!host.IsDisposed) RetireHost(host);
        }
        UpdateLive();
    }

    /// <summary>Stops live updates for the shown store (option switched off).</summary>
    public void StopLive()
    {
        var host = _live;
        _live = null;
        _startAfter = null;
        if (host != null) RetireHost(host);
        LiveFallback = LiveFallbackReason.None;
        LiveNotice = null;
        UpdateLive();
    }

    // ---- device removal ------------------------------------------------------------------------

    /// <summary>
    /// Volumes between DBT_DEVICEQUERYREMOVE and its outcome (guarded by <see cref="_hosts"/>): a live host created
    /// meanwhile (a deferred live start, the option switched on) starts with its handles closed.
    /// </summary>
    private readonly List<VolumeInfo> _removing = [];

    /// <summary>
    /// DBT_DEVICEQUERYREMOVE for <paramref name="volume"/>, in this order: a scan running on it is cancelled and waited
    /// for (bounded, <see cref="QueryRemoveScanWait"/>), then every live handle on it is closed (also of a watcher still
    /// capturing for that scan), so the device can be ejected. A watcher attached afterwards (the cancelled scan's
    /// attach, a watcher still stopping) opens nothing before <see cref="OnDeviceQueryRemoveFailed"/>: Live keeps a
    /// closed volume closed across Attach, and hosts created later start closed.
    /// </summary>
    public void OnDeviceQueryRemove(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        lock (_hosts)
        {
            if (!_removing.Exists(v => EngineSelector.SameVolume(v, volume))) _removing.Add(volume);
        }
        // A scan still being prepared on that volume (no session yet) is cancelled as soon as it starts.
        if (_preparing && CurrentPath != null && IsOnVolume(CurrentPath, volume)) Stop();
        var session = Session;
        if (session != null && !IsTerminal(session.Phase) && EngineSelector.SameVolume(session.Volume, volume))
        {
            session.Cancellation.Cancel();
            // The engine threads keep their directory / volume handles until they return, and any open handle vetoes
            // the removal: wait (bounded) for the scan to wind down before the request is answered. Nothing on the scan
            // path needs the UI thread (its events are posted), so this cannot deadlock.
            try { session.Completion.Wait(QueryRemoveScanWait); }
            catch (AggregateException) { }
        }
        string id = VolumeId(volume);
        LiveHost[] hosts;
        lock (_hosts) hosts = [.. _hosts];
        foreach (var host in hosts)
        {
            if (!EngineSelector.SameVolume(host.Volume, volume)) continue;
            try { host.Service.CloseVolumeHandles(id); }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
        }
        UpdateLive();
    }

    /// <summary>DBT_DEVICEQUERYREMOVEFAILED: the device stays; reopen the live handles.</summary>
    public void OnDeviceQueryRemoveFailed(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        LiveHost[] hosts;
        lock (_hosts)
        {
            _removing.RemoveAll(v => EngineSelector.SameVolume(v, volume));
            hosts = [.. _hosts];
        }
        foreach (var host in hosts)
        {
            if (!EngineSelector.SameVolume(host.Volume, volume)) continue;
            try { host.Service.Reopen(); }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
        }
        UpdateLive();
    }

    /// <summary>DBT_DEVICEREMOVECOMPLETE: the device is gone; a later scan of a re-inserted device starts normally.</summary>
    public void OnDeviceRemoveComplete(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        lock (_hosts) _removing.RemoveAll(v => EngineSelector.SameVolume(v, volume));
    }

    /// <summary>True while <paramref name="volume"/> is between DBT_DEVICEQUERYREMOVE and its outcome (tests).</summary>
    internal bool IsRemoving(VolumeInfo volume)
    {
        lock (_hosts) return _removing.Exists(v => EngineSelector.SameVolume(v, volume));
    }

    private static string VolumeId(VolumeInfo volume) => volume.VolumeGuidPath ?? volume.RootPath;

    /// <summary>Whether <paramref name="path"/> lies under the volume's root path (textual; mount folders included).</summary>
    internal static bool IsOnVolume(string path, VolumeInfo volume)
    {
        if (string.IsNullOrEmpty(volume.RootPath)) return false;
        string root = volume.RootPath.TrimEnd('\\');
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && (path.Length == root.Length || path[root.Length] == '\\');
    }

    // ---- internals -----------------------------------------------------------------------------

    private LiveHost CreateHost(VolumeInfo volume, ScanOptions? options)
    {
        var host = new LiveHost(_ui, volume, options);
        VolumeInfo? removing;
        lock (_hosts)
        {
            // Same lock as OnDeviceQueryRemove: the host is either in its snapshot (closed there) or sees the volume here.
            _hosts.Add(host);
            removing = _removing.Find(v => EngineSelector.SameVolume(v, volume));
        }
        // Before anything starts: the service remembers the close, so the watcher it creates opens no handle on the
        // departing volume until OnDeviceQueryRemoveFailed reopens it.
        if (removing != null) host.Service.CloseVolumeHandles(VolumeId(removing));
        host.Service.StateChanged += _ => { if (ReferenceEquals(host, _live)) UpdateLive(); };
        host.Service.BatchApplied += (version, dirs) =>
        {
            if (!ReferenceEquals(host, _live) || _disposed) return;
            LiveBatchApplied?.Invoke(version, dirs);
            RefreshFreeSpace(); // the batch may have added or freed space on the volume
        };
        return host;
    }

    // ---- free space ------------------------------------------------------------------------------

    /// <summary>Free bytes of the shown store's volume re-queried after a scan or live batches (null: none yet).</summary>
    private (VolumeInfo Volume, long Free)? _liveFree;
    private bool _freeQueryRunning, _freeQueryPending;
    private long _lastFreeQueryMs = long.MinValue / 2;

    /// <summary>At most one free-space query per this interval (live batches can arrive many times a second).</summary>
    internal const int FreeSpaceRefreshMs = 1500;

    /// <summary>Test seam: the free-space query (volume root → free bytes, null on failure). Runs on a pool thread.</summary>
    internal Func<string, long?> FreeSpaceQuery { get; set; } = QueryFreeBytes;

    private static long? QueryFreeBytes(string root) =>
        Kernel32.GetDiskFreeSpaceEx(root, out _, out _, out ulong free) != 0 ? (long)free : null;

    /// <summary>
    /// Free bytes of <paramref name="volume"/>: the value re-queried for the shown store's volume once it changed
    /// (live updates, recycle), otherwise the scan-time <see cref="VolumeInfo.FreeBytes"/>.
    /// </summary>
    public long FreeBytesOf(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (_liveFree is { } lf && (ReferenceEquals(lf.Volume, volume) || EngineSelector.SameVolume(lf.Volume, volume))) return lf.Free;
        return volume.FreeBytes;
    }

    /// <summary>
    /// Re-queries the free space of the shown store's volume off the UI thread (throttled to one query per
    /// <see cref="FreeSpaceRefreshMs"/>; a request while one runs is folded into one more afterwards) and raises
    /// <see cref="FreeSpaceChanged"/> when it changed. UI thread.
    /// </summary>
    public void RefreshFreeSpace()
    {
        var lease = Current;
        var volume = lease?.Store.Volume ?? Session?.Volume;
        if (_disposed || lease == null || volume == null) return;
        if (_freeQueryRunning)
        {
            _freeQueryPending = true;
            return;
        }
        _freeQueryRunning = true;
        long wait = Math.Max(0, _lastFreeQueryMs + FreeSpaceRefreshMs - Environment.TickCount64);
        var query = FreeSpaceQuery;
        string root = volume.RootPath;
        Task.Run(async () =>
        {
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait)).ConfigureAwait(false);
            long? free = null;
            try { free = query(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
            try { _ui.Post(_ => OnFreeSpaceQueried(lease, volume, free), null); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { } // the UI context is gone (exit)
        });
    }

    private void OnFreeSpaceQueried(StoreLease lease, VolumeInfo volume, long? free)
    {
        _freeQueryRunning = false;
        _lastFreeQueryMs = Environment.TickCount64;
        if (_disposed) return;
        if (ReferenceEquals(lease, Current) && free is long f && f != FreeBytesOf(volume))
        {
            _liveFree = (volume, f);
            FreeSpaceChanged?.Invoke();
        }
        if (_freeQueryPending)
        {
            _freeQueryPending = false;
            RefreshFreeSpace();
        }
    }

    private static void StartLive(LiveHost host, ScanSession session)
    {
        try
        {
            host.Service.AttachWhenComplete(session);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Live updates must never stop the scan itself.
            host.StartFailure = ex;
        }
    }

    /// <summary>
    /// Disposes a host off the UI thread (the service waits for its watcher thread without a time limit) and forgets it
    /// once it has stopped: <see cref="LiveHost.DisposeInBackground"/> completes only after the watcher reported
    /// <see cref="LiveUpdateService.Stopped"/> and the host released its store reference. Until then it stays in
    /// <see cref="_hosts"/>: device removal still reaches it, and no second watcher is started on its store (two appliers
    /// writing one store). A watcher that never stops (a rescan stuck in a kernel call) keeps its store, which is the
    /// safe outcome.
    /// </summary>
    private void RetireHost(LiveHost host)
    {
        host.DisposeInBackground().ContinueWith(_ =>
        {
            lock (_hosts) _hosts.Remove(host);
            _ui.Post(_ => OnHostStopped(host), null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>A live start that waited for the previous watcher of the same store (UI thread).</summary>
    private LiveHost? _startAfter;

    private void OnHostStopped(LiveHost host)
    {
        if (!ReferenceEquals(_startAfter, host)) return;
        _startAfter = null;
        if (!_disposed) StartLiveForCurrent();
    }

    private void UpdateLive()
    {
        var host = _live;
        LiveMode mode = LiveMode.Off;
        if (host != null && !host.IsDisposed)
        {
            mode = host.Service.State switch
            {
                LiveState.Usn => LiveMode.Usn,
                LiveState.Watcher => LiveMode.Watcher,
                LiveState.Stale => LiveMode.Stale,
                _ => LiveMode.Off,
            };
            if (host.StartFailure is { } fail)
            {
                LiveFallback = LiveFallbackReason.AttachFailed;
                LiveNotice = fail.Message;
            }
            else
            {
                LiveFallback = host.Service.FallbackReason;
                LiveNotice = host.Service.Notice;
            }
        }
        Live = mode;
        if (!_disposed) LiveStateChanged?.Invoke();
    }

    private void OnStoreAvailable(int gen, ScanSession session, NodeStore store, LiveHost? host, string language)
    {
        // One reference for the UI, one for the running session (released when the session completes).
        var lease = new StoreLease(store, initialRefs: 2) { BuildOptions = session.Request.Options, BuildLanguage = language };
        // The live host takes its own reference right here, on the engine thread, before anything can release the
        // others: AttachWhenComplete attaches the watcher to this store when the session completes or is cancelled,
        // even if the scan was superseded before the UI post below ran. Binding only in the post left that watcher
        // without a reference, so the session's release at completion freed the store under the applier.
        bool bound = host != null && host.Bind(lease);
        session.Completion.ContinueWith(_ => lease.Release(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _ui.Post(_ =>
        {
            if (gen != _generation || _disposed)
            {
                lease.Release();
                if (host != null) RetireHost(host); // releases its reference once its watcher has stopped
                return;
            }
            Session = session;
            var old = Current;
            var oldLive = _live;
            Current = lease;
            _liveFree = null; // the new store's volume was inspected when its scan started
            _startAfter = null; // a deferred live start was for the previous store
            _live = bound ? host : null;
            if (host != null && _live == null) RetireHost(host);
            // The old watcher stops before its store can go (it holds its own lease reference until disposed).
            if (oldLive != null && !ReferenceEquals(oldLive, _live)) RetireHost(oldLive);
            if (_live == null)
            {
                LiveFallback = LiveFallbackReason.None;
                LiveNotice = null;
            }
            StoreAttached?.Invoke(store);
            UpdateLive();
            old?.Release();
        }, null);
    }

    private void OnPhase(int gen, ScanSession session, ScanPhase phase, LiveHost? host)
    {
        // Never shown: superseded, failed, or ended (Cancelled: stopped while preparing, or an MFT scan stopped before
        // it published) without a store. Nothing will attach it (AttachWhenComplete attaches only to a published store),
        // so its early capture (watcher thread, root or volume handle, a growing event queue) would otherwise run until exit.
        if (host != null && IsTerminal(phase) && !ReferenceEquals(host, _live) &&
            (gen != _generation || phase == ScanPhase.Failed || session.Store == null))
            RetireHost(host);
        if (gen != _generation || _disposed) return;
        Session = session;
        if (IsTerminal(phase)) _preparing = false;
        StateChanged?.Invoke();
        if (IsTerminal(phase))
        {
            if (ReferenceEquals(host, _live)) UpdateLive();
            // The volume's free space was read when the scan started; the scan's duration of changes is in the totals now.
            if (phase == ScanPhase.Complete && session.Store != null && ReferenceEquals(session.Store, Store)) RefreshFreeSpace();
            ScanFinished?.Invoke(session);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Session?.Cancellation.Cancel();
        // Live watchers stop first, on pool threads (each holds its own lease reference until its watcher has stopped).
        LiveHost[] hosts;
        lock (_hosts)
        {
            hosts = [.. _hosts];
            _hosts.Clear();
        }
        foreach (var h in hosts) h.DisposeInBackground();
        _live = null;
        // The process is exiting; the store's native memory is reclaimed by the OS. Releasing here would race with
        // a still-running engine thread, so only drop our UI reference when the session already finished.
        if (Session == null || IsTerminal(Session.Phase)) Current?.Release();
        Current = null;
    }
}
