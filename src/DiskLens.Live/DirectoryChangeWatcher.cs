using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Apply;
using DiskLens.Live.Interop;
using DiskLens.Live.Metadata;
using DiskLens.Live.Notify;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Live;

/// <summary>
/// Live updates from ReadDirectoryChangesExW (extended information, NTFS) or ReadDirectoryChangesW (ReFS, exFAT,
/// FAT, SMB, or when Ex fails with ERROR_INVALID_FUNCTION/INVALID_PARAMETER) on the store root, watching the
/// whole subtree. Works without elevation.
/// </summary>
/// <remarks>
/// <para>The root is opened with FILE_LIST_DIRECTORY and BACKUP_SEMANTICS|OVERLAPPED and bound to a
/// <see cref="ThreadPoolBoundHandle"/>; the read is re-issued from the completion callback right after the
/// buffer is copied. Buffer: <see cref="LiveOptions.DirectoryBufferSize"/> (64 KB on network shares). A
/// zero-byte completion before any data with a buffer over 64 KB is retried once with 64 KB (the system may
/// have failed to allocate the large buffer); otherwise zero bytes or ERROR_NOTIFY_ENUM_DIR is an overflow:
/// the hot set (directories with events in the last <see cref="LiveOptions.HotSetWindow"/>) is rescanned
/// with <see cref="SubtreeRescanner"/>; more than <see cref="LiveOptions.MaxOverflows"/> overflows within
/// <see cref="LiveOptions.OverflowWindow"/> mark the store <see cref="LiveState.Stale"/>.</para>
/// <para>Notification sizes are never applied: every touched path is re-queried
/// (<see cref="IFileMetadataSource"/>). Paths map to nodes through Core's <see cref="PathResolver"/>
/// (8.3 names via GetLongPathNameW, FileId → FRN map as a fallback).</para>
/// <para><b>Watched folder of a whole-volume store.</b> An MFT store is rooted at the volume; the watch covers the
/// scanned folder. Its place in the store is found by the folder's FileId through the FRN map (exact through
/// junctions, and independent of a re-root that happened before <see cref="Attach"/>), else by its path text, else by
/// <see cref="NodeStore.ScanRoot"/>. After a re-root call <see cref="RefreshWatchScope"/>.</para>
/// <para><b>Lifetime.</b> See <see cref="ILiveWatcher"/>: <see cref="Dispose"/> returns only once the apply thread
/// has exited (no time limit), so the store may be freed right after it.</para>
/// </remarks>
public sealed unsafe class DirectoryChangeWatcher : ILiveWatcher
{
    private const int SmallBuffer = 64 * 1024;
    private static readonly IOCompletionCallback s_ioCallback = OnIoCompleted;

    private readonly LiveOptions _opt;
    private readonly SubtreeRescanner _rescanner;
    private readonly Func<NodeStore, IFileMetadataSource>? _metadataFactory;
    private readonly LiveCounters _counters = new();
    private readonly Lock _ioLock = new();
    private readonly Lock _queueLock = new();
    /// <summary>Serializes start, attach, the device-removal hooks and moves of the watch (never taken inside the other locks).</summary>
    private readonly Lock _deviceLock = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly ManualResetEventSlim _stopEvent = new(false);
    private readonly ManualResetEventSlim _ioIdle = new(true);
    /// <summary>Reset while the apply thread processes a batch (device removal waits for it).</summary>
    private readonly ManualResetEventSlim _applyIdle = new(true);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _cts = new();

    private VolumeInfo? _volume;
    /// <summary>The current watch: root path, its place in the store, its FileId. Replaced (never mutated) by a scope move.</summary>
    private volatile WatchScope? _scope;
    /// <summary>A CloseVolumeHandles call that came before the watcher knew its volume (applied when it starts).</summary>
    private string? _preClosedVolume;

    /// <summary>One watched folder. Queued events keep the scope they were captured in, so a move of the watch never
    /// maps an old event with the new prefix.</summary>
    private sealed class WatchScope(string root)
    {
        public readonly string Root = root;
        /// <summary>Store-relative path of <see cref="Root"/> ("" = store root); set at attach for the first scope.</summary>
        public volatile string? Prefix;
        /// <summary>FileId of the watched folder (0 = unknown), from the open watch handle.</summary>
        public ulong RootFileId;

        /// <summary>Watched-root-relative → store-relative.</summary>
        public string ToStore(string rel)
        {
            string prefix = Prefix ?? "";
            if (prefix.Length == 0) return rel;
            rel = rel.Trim('\\');
            return rel.Length == 0 ? prefix : string.Concat(prefix, "\\", rel);
        }
    }

    /// <summary>One open of the root: handle, IOCP binding, overlapped and native buffer. A completion that
    /// arrives for an abandoned channel (cancel timed out) frees only that channel's resources.</summary>
    private sealed class IoChannel(DirectoryChangeWatcher owner, SafeFileHandle handle, ThreadPoolBoundHandle bound, WatchScope scope)
    {
        public readonly DirectoryChangeWatcher Owner = owner;
        public readonly SafeFileHandle Handle = handle;
        public readonly ThreadPoolBoundHandle Bound = bound;
        public readonly WatchScope Scope = scope;
        public PreAllocatedOverlapped? Pre;
        public byte* Buffer;
        public bool Abandoned;

        public void Release()
        {
            Pre?.Dispose();
            Pre = null;
            Bound.Dispose();
            Handle.Dispose();
            if (Buffer != null)
            {
                NativeMemory.AlignedFree(Buffer);
                Buffer = null;
            }
        }
    }

    // ---- I/O state (guarded by _ioLock) ----
    private IoChannel? _channel;
    private int _bufferSize;
    private bool _ioPending;
    private bool _pendingIsEx;
    private bool _closing;
    private bool _useEx;
    private bool _gotData;
    private bool _shrunk;
    private byte[] _copy = [];
    private readonly List<DirChangeEvent> _parsed = new();

    // ---- queue (guarded by _queueLock) ----
    private List<(DirChangeEvent Event, long Tick, WatchScope Scope)> _queue = new();
    private List<(DirChangeEvent Event, long Tick, WatchScope Scope)>? _spareQueue;
    private readonly List<long> _overflowTicks = new();
    /// <summary>Zero-byte completions retried with a smaller buffer: events were lost (hot-set rescan) but they do not count as overflows.</summary>
    private readonly List<long> _lostTicks = new();
    private readonly HashSet<(WatchScope Scope, string Dir)> _droppedDirs = new(DroppedComparer.Instance);
    private bool _droppedAll;
    private bool _hotRescanRequested;
    private List<TaskCompletionSource<bool>>? _scopeWaiters;

    // ---- apply thread ----
    private WorkerThread? _worker;
    private volatile bool _stop;
    private volatile NodeStore? _store;
    private LiveUpdateApplier? _applier;
    private IFileMetadataSource? _metadata;
    private bool _ownsMetadata;
    private volatile bool _replayPending;
    private volatile bool _scopeCheck;
    private readonly Dictionary<string, long> _hot = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<long> _overflowHistory = new();
    /// <summary>Store-relative directories whose rescan (or whole batch) device removal cut short: redone once open again.</summary>
    private readonly HashSet<string> _pendingRescans = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _closedForDevice;
    /// <summary>Incremented by every CloseVolumeHandles: a batch that saw it change ran (partly) with closed handles.</summary>
    private int _deviceGeneration;
    private volatile bool _stale;
    private int _state;
    private int _disposed;
    private volatile bool _selfDisposed;
    private int _released;

    /// <param name="options">Tuning; defaults follow the plan.</param>
    /// <param name="rescanner">Subtree rescanner (default: Core <see cref="ReferenceWalker"/>).</param>
    /// <param name="metadataFactory">Metadata source for the attached store (default <see cref="NativeFileMetadataSource.ForStore"/>, owned and disposed by the watcher).</param>
    public DirectoryChangeWatcher(LiveOptions? options = null, SubtreeRescanner? rescanner = null,
        Func<NodeStore, IFileMetadataSource>? metadataFactory = null)
    {
        _opt = options ?? new LiveOptions();
        _rescanner = rescanner ?? new SubtreeRescanner();
        _metadataFactory = metadataFactory;
    }

    public LiveState State => (LiveState)Volatile.Read(ref _state);
    public LiveCounters Counters => _counters;
    public event Action<LiveState>? StateChanged;
    public event Action<long, IReadOnlyCollection<uint>>? BatchApplied;

    /// <inheritdoc/>
    public bool IsStopped => _stopped.Task.IsCompleted;

    /// <inheritdoc/>
    public Task Stopped => _stopped.Task;

    /// <summary>True while ReadDirectoryChangesExW (extended information) is in use.</summary>
    public bool UsingExtendedNotifications { get { lock (_ioLock) return _useEx; } }
    public int BufferSize { get { lock (_ioLock) return _bufferSize; } }

    /// <summary>The folder currently watched (changes after <see cref="RefreshWatchScope"/> moved the watch).</summary>
    public string? RootPath => _scope?.Root;
    public NodeStore? Store => _store;

    /// <summary>Test hook: delay before re-arming the read, so a burst overflows the kernel buffer deterministically.</summary>
    internal int TestRearmDelayMs { get; set; }

    /// <summary>Test hook: runs on the apply thread right after a scope check read <see cref="NodeStore.ScanRoot"/>.</summary>
    internal Action? TestAfterScopeRead { get; set; }

    /// <summary>Test hook: a ReadDirectoryChanges handle is open.</summary>
    internal bool HasWatchHandle { get { lock (_ioLock) return _channel != null; } }

    /// <summary>Test hook: store-relative path of the watched folder.</summary>
    internal string? WatchPrefixInStore => _scope?.Prefix;

    /// <summary>Test hook: queues <paramref name="events"/> (paths relative to the watched folder) as if one completion
    /// had delivered them.</summary>
    internal void TestInject(params DirChangeEvent[] events) =>
        Enqueue([.. events], _scope ?? throw new InvalidOperationException("The watcher has not started."));

    // ---- ILiveWatcher --------------------------------------------------------------------------

    public void StartEarly(ScanSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        StartWatching(session.Request.RootPath, session.Volume);
    }

    public void Start(NodeStore store, ScanSession session)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_scope == null) StartWatching(store.RootPath, session?.Volume ?? store.Volume);
        Attach(store);
    }

    public void Attach(NodeStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_store != null) throw new InvalidOperationException("A store is already attached.");
        if (_scope == null) StartWatching(store.RootPath, store.Volume);
        lock (_deviceLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_store != null) throw new InvalidOperationException("A store is already attached.");
            var scope = _scope!;
            scope.Prefix = ResolveWatchPrefix(store, scope) ??
                throw new ArgumentException($"Store root '{store.RootPath}' does not contain the watched root '{scope.Root}'.", nameof(store));

            IFileMetadataSource metadata;
            bool owns;
            if (_metadataFactory != null)
            {
                metadata = _metadataFactory(store);
                owns = false;
            }
            else
            {
                metadata = NativeFileMetadataSource.ForStore(store, _opt.Allocation);
                owns = true;
            }
            // Device removal already closed this volume's handles: the new source must not open one before Reopen.
            if (_closedForDevice) (metadata as IVolumeHandleOwner)?.ReleaseHandles();
            _metadata = metadata;
            _ownsMetadata = owns;
            var applier = new LiveUpdateApplier(store, metadata, _rescanner, _opt, _counters) { Cancellation = _cts.Token };
            applier.BatchApplied += RaiseBatchApplied;
            _applier = applier;
            if (_stale) store.Phase = StorePhase.Stale;
            _replayPending = true;
            _scopeCheck = true; // the store may have been re-rooted before it was attached
            _store = store; // publish (volatile) after the applier
        }
        Signal();
    }

    /// <inheritdoc/>
    public Task<bool> RefreshWatchScope()
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.FromResult(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_queueLock) (_scopeWaiters ??= new()).Add(tcs);
        _scopeCheck = true;
        try { _signal.Set(); }
        catch (ObjectDisposedException) { tcs.TrySetResult(false); }
        if (Volatile.Read(ref _disposed) != 0) CompleteScopeWaiters(false);
        return tcs.Task;
    }

    public void CloseVolumeHandles(string volumeGuidPath)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrEmpty(volumeGuidPath)) return;
        lock (_deviceLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_volume == null)
            {
                _preClosedVolume = volumeGuidPath; // not started yet: applied by StartWatching
                return;
            }
            if (_closedForDevice || !MatchesVolume(volumeGuidPath)) return;
            _closedForDevice = true;
            Interlocked.Increment(ref _deviceGeneration);
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            CloseIo();
            (_metadata as IVolumeHandleOwner)?.ReleaseHandles();
        }
        // A batch in flight may still hold handles on the volume (metadata opens, a subtree rescan's directory
        // handles). Its rescans are cancelled and its queries now fail fast: wait (bounded) until it returns.
        var worker = _worker;
        if (worker != null && !worker.IsCurrent)
        {
            worker.CancelSynchronousIo();
            try { _applyIdle.Wait(TimeSpan.FromSeconds(3)); }
            catch (ObjectDisposedException) { }
        }
        SetState(LiveState.Off);
    }

    public void Reopen()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_deviceLock)
        {
            _preClosedVolume = null;
            if (!_closedForDevice || Volatile.Read(ref _disposed) != 0) return;
            // The old source stays undisposed: a batch still running may hold its (cancelled) token.
            var cts = new CancellationTokenSource();
            Interlocked.Exchange(ref _cts, cts);
            if (_applier != null) _applier.Cancellation = cts.Token;
            (_metadata as IVolumeHandleOwner)?.ReacquireHandles();
            if (!OpenAndArm()) return;
            _closedForDevice = false;
        }
        SetState(_stale ? LiveState.Stale : LiveState.Watcher);
        // Changes made while the handles were closed are lost: rescan what was recently active (and what the close cut short).
        lock (_queueLock) _hotRescanRequested = true;
        Signal();
    }

    /// <summary>
    /// Stops the watcher: cancels the notification read (CancelIoEx), subtree rescans and grafts (their token) and the
    /// apply thread's synchronous I/O (CancelSynchronousIo, repeated), then waits for the apply thread to exit
    /// <b>without a time limit</b>. When it returns the store is no longer read or written by this watcher. Called on
    /// the apply thread itself (an event handler), it returns at once; the thread finishes the batch it is in (its
    /// rescans already cancelled) and exits, and <see cref="Stopped"/> completes then.
    /// </summary>
    /// <remarks>A second call (e.g. from another owner while the first still waits) waits for the thread too.</remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            // Under the lock: a StartWatching/Attach in progress has either published its thread and store (we wait
            // for that thread) or will throw because the watcher is disposed.
            WorkerThread? w;
            lock (_deviceLock) w = _worker;
            if (w != null && !w.IsCurrent) w.JoinUnbounded(CancelRescans);
            return;
        }
        _stop = true;
        CancelRescans();
        _stopEvent.Set();
        _signal.Set();
        lock (_deviceLock) CloseIo();
        CompleteScopeWaiters(false);
        WorkerThread? worker;
        lock (_deviceLock) worker = _worker;
        bool joined = true;
        if (worker != null)
        {
            if (worker.IsCurrent)
            {
                _selfDisposed = true; // the thread releases everything when this handler returns
                joined = false;
            }
            else
            {
                worker.JoinUnbounded(CancelRescans);
            }
        }
        SetState(LiveState.Off);
        if (joined)
        {
            ReleaseResources();
            DisposeWaitHandles();
        }
    }

    private void CancelRescans()
    {
        try { Volatile.Read(ref _cts).Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Releases what the apply thread used and completes <see cref="Stopped"/> (once; after the thread stopped).</summary>
    private void ReleaseResources()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        if (_ownsMetadata) (_metadata as IDisposable)?.Dispose();
        _stopped.TrySetResult();
    }

    private void DisposeWaitHandles()
    {
        _signal.Dispose();
        _stopEvent.Dispose();
        _applyIdle.Dispose();
    }

    // ---- watching ------------------------------------------------------------------------------

    private void StartWatching(string root, VolumeInfo? volume)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var vol = volume ?? VolumeInspector.Inspect(root);
        bool armed;
        lock (_deviceLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_scope != null) throw new InvalidOperationException("The watcher was already started.");
            _volume = vol;
            _scope = new WatchScope(root);
            bool remote = vol.DriveType == VolumeDriveType.Remote;
            lock (_ioLock)
            {
                _useEx = _opt.UseExtendedNotifications && vol.IsNtfs && !remote;
                _bufferSize = Math.Max(256, remote ? Math.Min(_opt.RemoteDirectoryBufferSize, SmallBuffer) : _opt.DirectoryBufferSize);
            }
            if (_preClosedVolume != null && MatchesVolume(_preClosedVolume))
            {
                // Device removal of this volume was announced before the watcher started: open nothing until Reopen.
                _closedForDevice = true;
                Interlocked.Increment(ref _deviceGeneration);
                _cts.Cancel();
            }
            _preClosedVolume = null;
            var worker = new WorkerThread("DL-Live-RDCW", Run, OnThreadFault);
            _worker = worker;
            worker.Start();
            armed = !_closedForDevice && OpenAndArm();
        }
        SetState(armed ? LiveState.Watcher : LiveState.Off);
    }

    /// <summary>Opens and arms the current scope's root (caller holds <see cref="_deviceLock"/>).</summary>
    private bool OpenAndArm()
    {
        var scope = _scope!;
        lock (_ioLock)
        {
            if (_channel != null) return true;
            var h = Kernel32.CreateFile(PathNormalizer.ToExtended(scope.Root), LiveNative.FileListDirectory, NtAccess.ShareAll, 0,
                NtAccess.OpenExisting, NtAccess.FlagBackupSemantics | NtAccess.FlagOverlapped, 0);
            if (h.IsInvalid)
            {
                _counters.AddError($"Cannot open '{scope.Root}' for change notifications (error {Marshal.GetLastPInvokeError()}).");
                h.Dispose();
                return false;
            }
            if (scope.RootFileId == 0) scope.RootFileId = QueryFileId(h);
            ThreadPoolBoundHandle bound;
            try
            {
                bound = ThreadPoolBoundHandle.BindHandle(h);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException)
            {
                _counters.AddError(ex.Message);
                h.Dispose();
                return false;
            }
            var ch = new IoChannel(this, h, bound, scope);
            ch.Pre = new PreAllocatedOverlapped(s_ioCallback, ch, null);
            AllocBufferLocked(ch, _bufferSize);
            _channel = ch;
            _closing = false;
            if (IssueLocked(ch)) return true;
            _channel = null;
            ch.Release();
            return false;
        }
    }

    private static ulong QueryFileId(SafeFileHandle h)
    {
        IO_STATUS_BLOCK iosb;
        ulong id;
        return NtDll.NtQueryInformationFile(h.DangerousGetHandle(), &iosb, &id, sizeof(ulong), FileInfoClass.Internal) == NtStatus.Success ? id : 0;
    }

    private bool IssueLocked(IoChannel ch)
    {
        while (true)
        {
            NativeOverlapped* ov = ch.Bound.AllocateNativeOverlapped(ch.Pre!);
            bool ex = _useEx;
            int ok = ex
                ? LiveNative.ReadDirectoryChangesExW(ch.Handle, ch.Buffer, (uint)_bufferSize, 1, NotifyFilter.Default, null, ov, 0,
                    LiveNative.ReadDirectoryNotifyExtendedInformation)
                : LiveNative.ReadDirectoryChangesW(ch.Handle, ch.Buffer, (uint)_bufferSize, 1, NotifyFilter.Default, null, ov, 0);
            if (ok != 0)
            {
                _ioPending = true;
                _pendingIsEx = ex;
                _ioIdle.Reset();
                return true;
            }
            int err = Marshal.GetLastPInvokeError();
            ch.Bound.FreeNativeOverlapped(ov);
            if (ex && err is Win32Error.InvalidFunction or Win32Error.InvalidParameter or Win32Error.NotSupported)
            {
                _useEx = false; // Ex is NTFS-only: ReFS / exFAT / FAT / SMB need the plain call
                continue;
            }
            _counters.AddError($"ReadDirectoryChanges failed (error {err}).");
            return false;
        }
    }

    private static void OnIoCompleted(uint errorCode, uint numBytes, NativeOverlapped* ov)
    {
        var ch = (IoChannel)ThreadPoolBoundHandle.GetNativeOverlappedState(ov)!;
        ch.Owner.OnIo(ch, errorCode, numBytes, ov);
    }

    private void OnIo(IoChannel ch, uint errorCode, uint numBytes, NativeOverlapped* ov)
    {
        bool overflow = false, broken = false, lost = false;
        lock (_ioLock)
        {
            ch.Bound.FreeNativeOverlapped(ov);
            if (ch.Abandoned)
            {
                ch.Release(); // late completion of a channel whose cancel timed out
                return;
            }
            if (!ReferenceEquals(ch, _channel)) return;
            _ioPending = false;
            if (_closing || _stop)
            {
                _ioIdle.Set();
                return;
            }
            int len = 0;
            bool ex = _pendingIsEx;
            if (errorCode == 0 && numBytes > 0)
            {
                len = (int)Math.Min(numBytes, (uint)_bufferSize);
                if (_copy.Length < len) _copy = new byte[Math.Max(len, 4096)];
                new ReadOnlySpan<byte>(ch.Buffer, len).CopyTo(_copy);
                _gotData = true;
            }
            else if (errorCode == 0)
            {
                if (!_gotData && !_shrunk && _bufferSize > SmallBuffer)
                {
                    // The system may have failed to allocate the large buffer: retry once with 64 KB. The changes
                    // behind this completion were not recorded either way, so the hot set is still rescanned.
                    _shrunk = true;
                    lost = true;
                    AllocBufferLocked(ch, SmallBuffer);
                }
                else overflow = true;
            }
            else if (errorCode == Win32Error.NotifyEnumDir) overflow = true;
            else if (errorCode == Win32Error.OperationAborted)
            {
                _ioIdle.Set();
                return;
            }
            else
            {
                broken = true; // e.g. ERROR_ACCESS_DENIED when the watched directory is deleted, network loss
                _counters.AddError($"Change notification failed (error {errorCode}).");
            }

            if (TestRearmDelayMs > 0) Thread.Sleep(TestRearmDelayMs);
            if (!broken && !IssueLocked(ch)) broken = true;
            if (broken) _ioIdle.Set();

            // Parse while holding the lock so completions are queued strictly in order.
            if (len > 0)
            {
                _parsed.Clear();
                NotifyParser.Parse(_copy.AsSpan(0, len), ex, _parsed);
                Enqueue(_parsed, ch.Scope);
            }
        }
        if (overflow)
        {
            _counters.AddOverflow();
            lock (_queueLock) _overflowTicks.Add(Environment.TickCount64);
            Signal();
        }
        else if (lost)
        {
            lock (_queueLock) _lostTicks.Add(Environment.TickCount64);
            Signal();
        }
        if (broken) SetState(LiveState.Off);
    }

    private void Enqueue(List<DirChangeEvent> events, WatchScope scope)
    {
        if (events.Count == 0) return;
        long now = Environment.TickCount64;
        lock (_queueLock)
        {
            int room = Math.Max(0, _opt.MaxPendingEvents - _queue.Count);
            for (int i = 0; i < events.Count; i++)
            {
                if (i < room) _queue.Add((events[i], now, scope));
                else if (_droppedDirs.Count < 4096) _droppedDirs.Add((scope, LiveUpdateApplier.ParentOf(events[i].RelativePath)));
                else _droppedAll = true;
            }
        }
        Signal();
    }

    private void Signal()
    {
        try { _signal.Set(); }
        catch (ObjectDisposedException) { } // a late completion after Dispose
    }

    /// <summary>Closes the watch handle (caller holds <see cref="_deviceLock"/>); waits at most 5 s for the cancelled read.</summary>
    private void CloseIo()
    {
        IoChannel? ch;
        lock (_ioLock)
        {
            _closing = true;
            ch = _channel;
            if (ch == null) return;
            if (_ioPending) Kernel32.CancelIoEx(ch.Handle.DangerousGetHandle(), null);
        }
        bool idle = _ioIdle.Wait(TimeSpan.FromSeconds(5));
        lock (_ioLock)
        {
            _channel = null;
            _ioPending = false;
            if (idle) ch.Release();
            else ch.Abandoned = true; // freed by its completion, never under a pending read (touches no store)
            _ioIdle.Set();
        }
    }

    private void AllocBufferLocked(IoChannel ch, int size)
    {
        if (ch.Buffer != null) NativeMemory.AlignedFree(ch.Buffer);
        ch.Buffer = (byte*)NativeMemory.AlignedAlloc((nuint)size, 8);
        _bufferSize = size;
    }

    // ---- apply thread --------------------------------------------------------------------------

    private void Run()
    {
        try
        {
            try { LiveUpdateApplier.Prewarm(); } catch (Exception ex) when (ex is not OutOfMemoryException) { _counters.AddError(ex.Message); }
            var batch = new PathChangeBatch();
            while (!_stop)
            {
                try
                {
                    _signal.WaitOne(500);
                    if (_stop) break;
                    if (_store == null || _applier == null) continue;
                    bool closed = _closedForDevice;
                    bool scope = _scopeCheck;
                    // Handles closed for device removal: nothing is applied (captured events stay queued) until Reopen.
                    if (closed && !scope) continue;
                    bool replay = _replayPending;
                    if (!closed && !replay && !scope)
                    {
                        if (!HasPending()) continue;
                        // Coalescing window: let a burst finish before applying it.
                        if (_stopEvent.Wait(_opt.CoalesceWindow)) break;
                    }
                    _applyIdle.Reset();
                    try
                    {
                        // CloseVolumeHandles may have run since the check above (it saw this thread idle).
                        if (!_closedForDevice)
                        {
                            _replayPending = false;
                            ProcessPending(batch, replay);
                        }
                        if (scope && !_stop)
                        {
                            _scopeCheck = false;
                            // Only callers registered before this check reads ScanRoot are answered by it; a later
                            // RefreshWatchScope (whose re-root this check may not see) waits for the next one.
                            var waiters = TakeScopeWaiters();
                            bool moved = false;
                            try
                            {
                                moved = RefreshScope();
                                if (moved && !_closedForDevice && !_stop) ProcessPending(batch, replay: false); // rescan the new root now
                            }
                            finally
                            {
                                CompleteScopeWaiters(waiters, moved);
                            }
                        }
                    }
                    finally
                    {
                        _applyIdle.Set();
                    }
                }
                catch (ObjectDisposedException) when (_stop)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _counters.AddError(ex.ToString()); // never let the watcher thread die
                    // Out of memory (InsufficientMemoryException too: a store pool's capacity or the commit limit) cut the
                    // batch short: every applied edit is complete, but the rest of the batch is lost.
                    if (ex is OutOfMemoryException) MarkStale();
                }
            }
        }
        finally
        {
            // From here on this thread never touches the store again.
            if (Volatile.Read(ref _disposed) != 0)
            {
                CompleteScopeWaiters(false);
                ReleaseResources();
                if (_selfDisposed) DisposeWaitHandles(); // Dispose ran on this thread and has returned
            }
        }
    }

    /// <summary>An exception that escaped the apply thread's own handlers (see <see cref="WorkerThread"/>): the thread ended.</summary>
    private void OnThreadFault(Exception ex)
    {
        _counters.AddError(ex.ToString());
        SetState(LiveState.Off);
    }

    private bool HasPending()
    {
        if (_pendingRescans.Count > 0) return true;
        lock (_queueLock)
            return _queue.Count > 0 || _overflowTicks.Count > 0 || _lostTicks.Count > 0 || _droppedDirs.Count > 0 || _droppedAll || _hotRescanRequested;
    }

    /// <summary>
    /// A rename inside one directory is reported as RENAMED_OLD_NAME immediately followed by RENAMED_NEW_NAME (a move
    /// between directories is Removed + Added), but the halves can come in two completions, and the second one can miss
    /// the batch (a busy thread pool, a renaming thread preempted between the two reports). Applied alone, the OLD half
    /// would remove the node and the NEW half add it again: a renamed folder rescanned, its subtree with new NodeIds.
    /// So a batch that ends with an OLD half gives it back to the queue (in front of anything newer) for the next batch,
    /// until <see cref="LiveOptions.RenamePairWait"/> after it arrived; only then does it count as a removal. Caller holds
    /// <see cref="_queueLock"/>; <see cref="_queue"/> holds only events newer than <paramref name="events"/>.
    /// </summary>
    private void HoldDanglingRenameLocked(List<(DirChangeEvent Event, long Tick, WatchScope Scope)> events)
    {
        if (events.Count == 0 || _stop) return;
        var last = events[^1];
        if (last.Event.Action != FileAction.RenamedOldName) return;
        if (Environment.TickCount64 - last.Tick >= (long)_opt.RenamePairWait.TotalMilliseconds) return;
        events.RemoveAt(events.Count - 1);
        _queue.Insert(0, last);
    }

    private void ProcessPending(PathChangeBatch batch, bool replay)
    {
        List<(DirChangeEvent Event, long Tick, WatchScope Scope)> events;
        long[] overflows, lost;
        (WatchScope Scope, string Dir)[] dropped;
        bool droppedAll, hotRequested;
        lock (_queueLock)
        {
            events = _queue;
            // Double-buffer the queue: recycling the lists avoids re-growing (LOH) arrays on every burst.
            _queue = _spareQueue ?? new List<(DirChangeEvent, long, WatchScope)>(1024);
            _spareQueue = null;
            overflows = [.. _overflowTicks];
            _overflowTicks.Clear();
            lost = [.. _lostTicks];
            _lostTicks.Clear();
            dropped = [.. _droppedDirs];
            _droppedDirs.Clear();
            droppedAll = _droppedAll;
            _droppedAll = false;
            hotRequested = _hotRescanRequested;
            _hotRescanRequested = false;
            HoldDanglingRenameLocked(events);
        }

        int generation = Volatile.Read(ref _deviceGeneration);
        var applier = _applier!;
        var current = _scope!;
        batch.Clear();
        foreach (var (e, tick, scope) in events)
        {
            string rel = scope.ToStore(e.RelativePath);
            batch.Add(e.Action, rel, e.FileId, e.Attributes);
            MarkHot(LiveUpdateApplier.ParentOf(rel), tick);
        }
        batch.Complete();
        bool complete = batch.IsEmpty || applier.Apply(batch, replay);
        if (applier.RootLost)
        {
            // The handle follows a renamed/moved root but the store's paths do not: stop applying (events are dropped).
            if (!_stale) _counters.AddError("The watched folder was renamed, moved or deleted.");
            MarkStale();
            events.Clear();
            return;
        }

        long now = Environment.TickCount64;
        long window = (long)_opt.HotSetWindow.TotalMilliseconds;
        string watched = current.Prefix ?? "";
        var rescan = new List<string>();
        if (overflows.Length > 0)
        {
            long overflowWindow = (long)_opt.OverflowWindow.TotalMilliseconds;
            foreach (long t in overflows) _overflowHistory.Enqueue(t);
            while (_overflowHistory.Count > 0 && _overflowHistory.Peek() < now - overflowWindow) _overflowHistory.Dequeue();
            if (_overflowHistory.Count > _opt.MaxOverflows) MarkStale();
        }
        if (overflows.Length > 0 || lost.Length > 0)
        {
            // Events were dropped (overflow, or a zero-byte completion of the oversized first buffer).
            long first = Math.Min(overflows.Length > 0 ? overflows.Min() : long.MaxValue, lost.Length > 0 ? lost.Min() : long.MaxValue);
            CollectHot(first - window, rescan);
            if (rescan.Count == 0) rescan.Add(watched); // nothing known: the watched root
        }
        if (hotRequested) CollectHot(now - window, rescan);
        foreach (var (scope, d) in dropped) rescan.Add(scope.ToStore(d));
        if (droppedAll) rescan.Add(watched);
        rescan.AddRange(_pendingRescans);
        _pendingRescans.Clear();
        if (rescan.Count > 0) complete &= applier.RescanDirectories(Minimize(rescan));
        foreach (string d in applier.TakeInterruptedRescans()) _pendingRescans.Add(d);
        if (Volatile.Read(ref _deviceGeneration) != generation)
        {
            // Device removal closed the handles while this batch ran: its queries failed and its rescans were skipped.
            // Redo the directories it touched (and every rescan it wanted) once the handles are open again.
            foreach (var (e, _, scope) in events) _pendingRescans.Add(LiveUpdateApplier.ParentOf(scope.ToStore(e.RelativePath)));
            foreach (string d in rescan) _pendingRescans.Add(d);
        }
        if (!complete) _counters.AddError("Subtree rescans were cancelled (device removal or dispose); they are redone after Reopen.");
        // A rescan that stopped early (out of memory / capacity) was not merged: the store misses its changes.
        if (applier.StaleReason != null && !_stale) MarkStale();

        events.Clear();
        if (events.Capacity <= 1 << 20) lock (_queueLock) _spareQueue ??= events;

        // Prune the hot set.
        List<string>? old = null;
        foreach (var kv in _hot)
            if (kv.Value < now - window) (old ??= new()).Add(kv.Key);
        if (old != null) foreach (string k in old) _hot.Remove(k);
    }

    /// <summary>
    /// Apply thread: compares the store's <see cref="NodeStore.ScanRoot"/> with the watched folder. When the scan root
    /// is the watched folder or below it, nothing changes. Otherwise the watch moves to the scan root: the old handle is
    /// closed (what it delivered stays queued with its own scope), the new root is opened and armed, and a rescan of the
    /// new root is queued (changes outside the old folder were never seen). Returns true when the watch moved.
    /// </summary>
    private bool RefreshScope()
    {
        var store = _store;
        var applier = _applier;
        var current = _scope;
        if (store == null || applier == null || current == null || applier.RootLost) return false;
        uint sr = store.ScanRoot;
        TestAfterScopeRead?.Invoke();
        if (sr >= store.NodeCount || !store.IsLive(sr) || !store.IsDir(sr)) return false;
        uint watched = applier.ResolveRelative(current.Prefix ?? "");
        if (watched != NodeStore.None && store.IsDir(watched) && PathBuilder.IsUnder(store, sr, watched)) return false;

        string prefix = sr == NodeStore.RootNode ? "" : PathBuilder.GetRelativePath(store, NodeStore.RootNode, sr);
        var next = new WatchScope(PathBuilder.GetFullPath(store, sr)) { Prefix = prefix };
        bool armed = false, restored = false, closed;
        lock (_deviceLock)
        {
            if (_stop) return false;
            CloseIo();
            lock (_ioLock)
            {
                _gotData = false;
                _shrunk = false;
            }
            _scope = next;
            closed = _closedForDevice;
            if (!closed)
            {
                armed = OpenAndArm();
                if (!armed)
                {
                    // The new root cannot be watched (e.g. access denied on a parent): keep watching the old folder.
                    _scope = current;
                    restored = OpenAndArm();
                }
            }
        }
        if (!closed && !armed)
        {
            if (restored) _pendingRescans.Add(current.Prefix ?? ""); // the moment it was closed
            SetState(restored ? LiveState.Watcher : LiveState.Off);
            return false;
        }
        // The gap: nothing below the new root (outside the old folder) was watched until now.
        _pendingRescans.Add(prefix);
        if (!closed) SetState(LiveState.Watcher);
        return true;
    }

    private void CompleteScopeWaiters(bool moved) => CompleteScopeWaiters(TakeScopeWaiters(), moved);

    private List<TaskCompletionSource<bool>>? TakeScopeWaiters()
    {
        lock (_queueLock)
        {
            var waiters = _scopeWaiters;
            _scopeWaiters = null;
            return waiters;
        }
    }

    private static void CompleteScopeWaiters(List<TaskCompletionSource<bool>>? waiters, bool moved)
    {
        if (waiters == null) return;
        foreach (var w in waiters) w.TrySetResult(moved);
    }

    private void MarkHot(string dir, long tick)
    {
        if (!_hot.TryGetValue(dir, out long t) || t < tick) _hot[dir] = tick;
    }

    private void CollectHot(long fromTick, List<string> output)
    {
        foreach (var kv in _hot)
            if (kv.Value >= fromTick) output.Add(kv.Key);
    }

    /// <summary>Drops directories contained in another one of the list ("" = root contains everything).</summary>
    internal static List<string> Minimize(List<string> dirs)
    {
        var sorted = dirs.Select(d => d.Trim('\\')).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d.Length).ToList();
        var result = new List<string>();
        foreach (string d in sorted)
        {
            bool covered = false;
            foreach (string r in result)
            {
                if (r.Length == 0 || (d.StartsWith(r, StringComparison.OrdinalIgnoreCase) && d.Length > r.Length && d[r.Length] == '\\'))
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) result.Add(d);
        }
        return result;
    }

    private void MarkStale()
    {
        _stale = true;
        var store = _store;
        if (store != null) store.Phase = StorePhase.Stale;
        SetState(LiveState.Stale);
    }

    private void SetState(LiveState state)
    {
        if (state == LiveState.Watcher && _stale) state = LiveState.Stale;
        if (Volatile.Read(ref _disposed) != 0) state = LiveState.Off;
        if (Interlocked.Exchange(ref _state, (int)state) == (int)state) return;
        // Raised on the apply thread or an I/O completion thread: a throwing handler must neither end the process nor
        // abort the batch in progress (its overflow / hot-set rescans would be lost).
        try { StateChanged?.Invoke(state); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _counters.AddError("A StateChanged handler threw: " + ex.Message); }
    }

    private void RaiseBatchApplied(long version, IReadOnlyCollection<uint> dirs)
    {
        try { BatchApplied?.Invoke(version, dirs); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _counters.AddError("A BatchApplied handler threw: " + ex.Message); }
    }

    private bool MatchesVolume(string volumePath)
    {
        if (_volume == null || string.IsNullOrEmpty(volumePath)) return false;
        string p = volumePath.TrimEnd('\\');
        return (_volume.VolumeGuidPath != null && string.Equals(p, _volume.VolumeGuidPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) ||
               string.Equals(p, _volume.RootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The watched folder's place in <paramref name="store"/>: by its FileId through the FRN map when both are known
    /// (exact through junctions and unaffected by a re-root), else <see cref="WatchPrefix"/>. Null if the store does
    /// not contain the watched root.
    /// </summary>
    private static string? ResolveWatchPrefix(NodeStore store, WatchScope scope)
    {
        string? byText = WatchPrefix(store, scope.Root);
        if (byText == null || byText.Length == 0 || scope.RootFileId == 0 || store.Frn is not { } map) return byText;
        uint n = map.GetExact(scope.RootFileId);
        if (n == NodeStore.None || n >= store.NodeCount || !store.IsLive(n) || !store.IsDir(n)) return byText;
        return n == NodeStore.RootNode ? "" : PathBuilder.GetRelativePath(store, NodeStore.RootNode, n);
    }

    /// <summary>
    /// Where the watched root lives in <paramref name="store"/>, relative to the store root: "" when it is the store
    /// root; otherwise the textual remainder below the store root when that resolves to a live directory that is not a
    /// reparse point; otherwise the scan root's path (the MFT engine builds <c>C:\</c> and points
    /// <see cref="NodeStore.ScanRoot"/> at the requested folder, with junctions already resolved); otherwise the
    /// textual remainder. Null if the store does not contain the watched root.
    /// </summary>
    internal static string? WatchPrefix(NodeStore store, string watchedRoot)
    {
        if (SamePath(store.RootPath, watchedRoot)) return "";
        string root = store.RootPath.TrimEnd('\\');
        string w = watchedRoot.TrimEnd('\\');
        if (w.Length <= root.Length + 1 || !w.StartsWith(root, StringComparison.OrdinalIgnoreCase) || w[root.Length] != '\\')
            return null;
        string text = w[(root.Length + 1)..];
        uint byText = new PathResolver(store).ResolveRelative(NodeStore.RootNode, text);
        if (byText != NodeStore.None && store.IsDir(byText) && !store.GetFlags(byText).Has(NodeFlags.Reparse)) return text;
        uint sr = store.ScanRoot;
        if (sr != NodeStore.RootNode && sr < store.NodeCount && store.IsLive(sr) && store.IsDir(sr))
            return PathBuilder.GetRelativePath(store, NodeStore.RootNode, sr);
        return text;
    }

    /// <summary>Dropped-directory keys: same scope object, same directory (case-insensitive).</summary>
    private sealed class DroppedComparer : IEqualityComparer<(WatchScope Scope, string Dir)>
    {
        public static readonly DroppedComparer Instance = new();

        public bool Equals((WatchScope Scope, string Dir) x, (WatchScope Scope, string Dir) y) =>
            ReferenceEquals(x.Scope, y.Scope) && string.Equals(x.Dir, y.Dir, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((WatchScope Scope, string Dir) obj) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Scope), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Dir));
    }
}
