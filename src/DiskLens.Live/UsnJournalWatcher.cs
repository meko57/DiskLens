using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Apply;
using DiskLens.Live.Interop;
using DiskLens.Live.Metadata;
using DiskLens.Live.Usn;

namespace DiskLens.Live;

/// <summary>State of a volume's change journal (FSCTL_QUERY_USN_JOURNAL).</summary>
public readonly record struct UsnJournalInfo(ulong JournalId, long FirstUsn, long NextUsn, long LowestValidUsn, long MaxUsn,
    ushort MinSupportedMajorVersion, ushort MaxSupportedMajorVersion);

/// <summary>
/// Live updates from the NTFS change journal (elevated only; needs a store with an FRN map).
/// </summary>
/// <remarks>
/// <para>The volume (<see cref="VolumeInfo.DevicePath"/>) is opened for overlapped I/O; a dedicated thread issues
/// FSCTL_QUERY_USN_JOURNAL (journal id / FirstUsn check before every read) and FSCTL_READ_USN_JOURNAL with
/// READ_USN_JOURNAL_DATA_V1 {ReasonMask = <see cref="UsnReason.ReadMask"/>, ReturnOnlyOnClose = 0,
/// Timeout = 0, BytesToWaitFor = 1, MinMajorVersion = 2, MaxMajorVersion = 3} using a real OVERLAPPED with an
/// event, waited with timeouts so batches are flushed every <see cref="LiveOptions.CoalesceWindow"/> and open-hot
/// files are polled every <see cref="LiveOptions.OpenHotPollInterval"/>. Dispose / device removal cancels the read
/// with CancelIoEx. ERROR_JOURNAL_ENTRY_DELETED (1181), ERROR_JOURNAL_DELETE_IN_PROGRESS (1178),
/// ERROR_JOURNAL_NOT_ACTIVE (1179), a changed journal id or StartUsn &lt; FirstUsn mark the store
/// <see cref="LiveState.Stale"/>. FSCTL_CREATE_USN_JOURNAL is never called.</para>
/// <para><see cref="StartEarly"/> only records the journal position (the journal itself buffers the changes);
/// <see cref="Attach"/> replays from there, so nothing done during the scan is lost.</para>
/// <para><b>Lifetime.</b> The reading thread owns the volume handle it reads with and closes it when it exits, so no
/// other thread ever closes a handle that thread may still use. <see cref="Dispose"/> cancels its I/O and waits for it
/// without a time limit (see <see cref="ILiveWatcher"/>). <see cref="CloseVolumeHandles"/> waits a bounded time; a
/// thread that is still busy then closes its handle as it exits, and <see cref="Reopen"/> starts the next thread only
/// after it has exited, so two threads never apply to one store.</para>
/// </remarks>
public sealed unsafe class UsnJournalWatcher : ILiveWatcher
{
    /// <summary>How long device removal waits for the reading thread before it lets that thread close its own handle.</summary>
    private static readonly TimeSpan DeviceStopWait = TimeSpan.FromSeconds(5);

    private readonly LiveOptions _opt;
    private readonly SubtreeRescanner _rescanner;
    private readonly Func<NodeStore, IFileMetadataSource>? _metadataFactory;
    private readonly LiveCounters _counters = new();
    private readonly HashSet<ulong> _openHot = new();
    /// <summary>Guards the handle fields (<see cref="_volumeHandle"/>, <see cref="_queryEvent"/>, <see cref="_threadVolume"/>).</summary>
    private readonly Lock _handleLock = new();
    /// <summary>Serializes start, attach, the device-removal hooks and thread starts (never taken inside <see cref="_handleLock"/>).</summary>
    private readonly Lock _lifeLock = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _cts = new();

    private VolumeInfo? _volume;
    private ScanSession? _session;
    /// <summary>Opened by StartEarly / Reopen for the journal query; handed over to the reading thread when it starts.</summary>
    private nint _volumeHandle;
    private nint _queryEvent;
    /// <summary>The running thread's volume handle: only that thread closes it (when it exits).</summary>
    private nint _threadVolume;
    private ulong _journalId;
    private bool _positionKnown;
    private long _committedUsn;   // first USN not yet applied
    private long _ownStartUsn;    // NextUsn captured by StartEarly (before the scan)
    private volatile NodeStore? _store;
    private LiveUpdateApplier? _applier;
    private IFileMetadataSource? _metadata;
    private bool _ownsMetadata;
    private WorkerThread? _worker;
    private volatile bool _threadStop;
    private bool _holdCommit; // USN thread only (reset before it starts)
    private volatile bool _frnsRegistered;
    /// <summary>Reopen came while the previous thread was still finishing: start the next one when it exits.</summary>
    private bool _restartPending;
    private string? _preClosedVolume;
    private volatile bool _closedForDevice;
    private volatile bool _stale;
    private int _state;
    private int _disposed;
    private int _released;

    public UsnJournalWatcher(LiveOptions? options = null, SubtreeRescanner? rescanner = null,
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

    /// <summary>Journal id this watcher follows.</summary>
    public ulong JournalId => _journalId;

    /// <summary>First USN that has not been applied yet.</summary>
    public long CommittedUsn => Interlocked.Read(ref _committedUsn);

    /// <summary>Number of files currently polled because their last record lacked CLOSE.</summary>
    public int OpenHotCount { get { lock (_openHot) return _openHot.Count; } }

    /// <summary>The volume's handles are closed for device removal (state <see cref="LiveState.Off"/> until <see cref="Reopen"/>).</summary>
    internal bool IsClosedForDevice => _closedForDevice;

    // ---- static helpers ------------------------------------------------------------------------

    /// <summary>Queries the journal of a volume (<c>\\.\C:</c> or <c>\\?\Volume{GUID}</c>). Needs elevation.</summary>
    public static bool TryQueryJournal(string devicePath, out UsnJournalInfo info, out int error)
    {
        info = default;
        nint h = OpenVolume(devicePath, out error);
        if (h == 0) return false;
        nint evt = LiveNative.CreateEvent(0, 1, 0, 0);
        try
        {
            return QueryJournal(h, evt, out info, out error);
        }
        finally
        {
            if (evt != 0) Kernel32.CloseHandle(evt);
            Kernel32.CloseHandle(h);
        }
    }

    private static nint OpenVolume(string devicePath, out int error)
    {
        nint h = Kernel32.CreateFileRaw(devicePath.TrimEnd('\\'), NtAccess.GenericRead, NtAccess.ShareRead | NtAccess.ShareWrite, 0,
            NtAccess.OpenExisting, NtAccess.FlagOverlapped, 0);
        if (h == Kernel32.InvalidHandle)
        {
            error = Marshal.GetLastPInvokeError();
            return 0;
        }
        error = 0;
        return h;
    }

    /// <summary>FSCTL_QUERY_USN_JOURNAL on an overlapped handle (a real OVERLAPPED is required; waited synchronously).</summary>
    private static bool QueryJournal(nint volume, nint evt, out UsnJournalInfo info, out int error)
    {
        info = default;
        USN_JOURNAL_DATA_V2 data = default;
        NativeOverlapped ov = default;
        ov.EventHandle = evt;
        if (evt != 0) LiveNative.ResetEvent(evt);
        uint bytes;
        int ok = Kernel32.DeviceIoControlRaw(volume, IoCtl.FsctlQueryUsnJournal, null, 0, &data, (uint)sizeof(USN_JOURNAL_DATA_V2), out bytes, &ov);
        if (ok == 0)
        {
            error = Marshal.GetLastPInvokeError();
            if (error != Win32Error.IoPending) return false;
            if (Kernel32.GetOverlappedResult(volume, &ov, out bytes, 1) == 0)
            {
                error = Marshal.GetLastPInvokeError();
                return false;
            }
        }
        else if (Kernel32.GetOverlappedResult(volume, &ov, out uint b2, 0) != 0) bytes = b2;
        error = 0;
        if (bytes < 56)
        {
            error = Win32Error.InvalidParameter;
            return false;
        }
        info = new UsnJournalInfo(data.UsnJournalID, data.FirstUsn, data.NextUsn, data.LowestValidUsn, data.MaxUsn,
            bytes >= 60 ? data.MinSupportedMajorVersion : (ushort)2, bytes >= 60 ? data.MaxSupportedMajorVersion : (ushort)2);
        return true;
    }

    // ---- ILiveWatcher --------------------------------------------------------------------------

    /// <summary>Opens the volume and records the journal position (or uses the one the MFT engine stored in the session).</summary>
    public void StartEarly(ScanSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_lifeLock)
        {
            if (_volume != null) throw new InvalidOperationException("The watcher was already started.");
            _session = session;
            _volume = session.Volume;
            bool preClosed = _preClosedVolume != null && MatchesVolume(_preClosedVolume);
            _preClosedVolume = null;
            if (preClosed)
            {
                // Device removal of this volume was announced first: open nothing; Reopen captures the position.
                _closedForDevice = true;
                SetState(LiveState.Off);
                return;
            }
            if (!OpenHandles(out var info)) return;
            CapturePosition(session, info);
        }
        SetState(LiveState.Usn);
    }

    private void CapturePosition(ScanSession session, in UsnJournalInfo info)
    {
        _journalId = info.JournalId;
        long start = info.NextUsn;
        if (session.UsnJournalId == info.JournalId && session.StartUsn > 0 && session.StartUsn < start) start = session.StartUsn;
        if (session.UsnJournalId == 0)
        {
            session.UsnJournalId = info.JournalId;
            session.StartUsn = start;
        }
        Interlocked.Exchange(ref _committedUsn, start);
        _ownStartUsn = info.NextUsn;
        _positionKnown = true;
    }

    public void Start(NodeStore store, ScanSession session)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(session);
        if (_volume == null) StartEarly(session);
        Attach(store);
    }

    /// <summary>Attaches the finalized store (must have <see cref="NodeStore.Frn"/>) and starts replay + live reading.</summary>
    public void Attach(NodeStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (store.Frn == null) throw new InvalidOperationException("The USN watcher needs a store with an FRN map (MFT engine or directory engine on NTFS).");
        if (_store != null) throw new InvalidOperationException("A store is already attached.");
        if (_volume == null)
        {
            var vol = store.Volume ?? VolumeInspector.Inspect(store.RootPath);
            StartEarly(new ScanSession(new ScanRequest { RootPath = store.RootPath }, vol));
        }
        lock (_lifeLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_store != null) throw new InvalidOperationException("A store is already attached.");
            if (State == LiveState.Off && !_closedForDevice) return; // StartEarly failed (see Counters.LastError)

            // A later (MFT-engine) capture of the position may be earlier than ours: over-replay is idempotent.
            var s = _session;
            if (_positionKnown && s != null && s.UsnJournalId == _journalId && s.StartUsn > 0 && s.StartUsn < Interlocked.Read(ref _committedUsn))
                Interlocked.Exchange(ref _committedUsn, s.StartUsn);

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
            _store = store;
            if (_stale) store.Phase = StorePhase.Stale;
            if (!_closedForDevice) StartThreadLocked();
        }
    }

    /// <summary>The journal covers the whole volume: a re-root never changes what is watched.</summary>
    public Task<bool> RefreshWatchScope() => Task.FromResult(false);

    public void CloseVolumeHandles(string volumeGuidPath)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrEmpty(volumeGuidPath)) return;
        lock (_lifeLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_volume == null)
            {
                _preClosedVolume = volumeGuidPath; // not started yet: applied by StartEarly
                return;
            }
            if (_closedForDevice || !MatchesVolume(volumeGuidPath)) return;
            _closedForDevice = true;
            (_metadata as IVolumeHandleOwner)?.ReleaseHandles(); // in-flight queries fail fast
        }
        // Bounded: a thread still busy then closes its own volume handle as it exits.
        StopThread(unbounded: false);
        lock (_handleLock) CloseHandlesLocked();
        SetState(LiveState.Off);
    }

    public void Reopen()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        LiveState state;
        lock (_lifeLock)
        {
            _preClosedVolume = null;
            if (!_closedForDevice || Volatile.Read(ref _disposed) != 0) return;
            (_metadata as IVolumeHandleOwner)?.ReacquireHandles();
            if (!OpenHandles(out var info)) return;
            _closedForDevice = false;
            if (!_positionKnown)
            {
                // Closed before StartEarly could capture the position: changes made while closed are not replayed.
                if (_session != null) CapturePosition(_session, info);
            }
            else if (info.JournalId != _journalId)
            {
                MarkStale("The change journal was recreated while the volume handles were closed.");
                return;
            }
            state = _stale ? LiveState.Stale : LiveState.Usn;
            if (_applier != null && !_stale) StartThreadLocked();
        }
        SetState(state);
    }

    /// <summary>
    /// Stops the reading thread: cancels the journal read (CancelIoEx), subtree rescans and grafts (their token) and the
    /// thread's synchronous I/O (CancelSynchronousIo), then waits for the thread <b>without a time limit</b>. When it
    /// returns the store is no longer read or written by this watcher (see <see cref="ILiveWatcher"/> for a call made on
    /// the reading thread itself).
    /// </summary>
    /// <remarks>A second call (e.g. from another owner while the first still waits) waits for the thread too.</remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            WorkerThread? w;
            lock (_lifeLock) w = _worker; // an Attach/Reopen in progress has published its thread, or sees the dispose
            if (w != null && !w.IsCurrent) w.JoinUnbounded(CancelThreadIo);
            return;
        }
        bool exited = StopThread(unbounded: true);
        lock (_handleLock) CloseHandlesLocked();
        SetState(LiveState.Off);
        if (exited) ReleaseResources(); // otherwise the thread does it as it exits
    }

    /// <summary>Releases what the reading thread used and completes <see cref="Stopped"/> (once, after it stopped).</summary>
    private void ReleaseResources()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        if (_ownsMetadata) (_metadata as IDisposable)?.Dispose();
        _cts.Dispose();
        _stopped.TrySetResult();
    }

    // ---- handles / thread ----------------------------------------------------------------------

    private bool OpenHandles(out UsnJournalInfo info)
    {
        info = default;
        string? device = _volume?.DevicePath;
        if (device == null)
        {
            Fail("The volume has no device path.");
            return false;
        }
        lock (_handleLock)
        {
            CloseHandlesLocked();
            nint h = OpenVolume(device, out int err);
            if (h == 0)
            {
                Fail($"Cannot open volume {device} (error {err}).");
                return false;
            }
            _volumeHandle = h;
            _queryEvent = LiveNative.CreateEvent(0, 1, 0, 0);
            if (!QueryJournal(h, _queryEvent, out info, out err))
            {
                CloseHandlesLocked();
                if (err is Win32Error.JournalNotActive or Win32Error.JournalDeleteInProgress)
                    MarkStale($"The change journal is not active (error {err}).");
                else Fail($"FSCTL_QUERY_USN_JOURNAL failed (error {err}).");
                return false;
            }
            return true;
        }
    }

    /// <summary>Closes the handles no thread owns (the reading thread's own handle is closed by that thread).</summary>
    private void CloseHandlesLocked()
    {
        if (_volumeHandle != 0) { Kernel32.CloseHandle(_volumeHandle); _volumeHandle = 0; }
        if (_queryEvent != 0) { Kernel32.CloseHandle(_queryEvent); _queryEvent = 0; }
    }

    /// <summary>Starts the reading thread, or (previous thread still finishing) defers that to its exit. Holds <see cref="_lifeLock"/>.</summary>
    private void StartThreadLocked()
    {
        if (_worker is { HasExited: false })
        {
            _restartPending = true;
            return;
        }
        StartThreadCore();
    }

    private void StartThreadCore()
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _cts, cts).Dispose(); // the previous thread has exited: nobody observes it any more
        if (_applier != null) _applier.Cancellation = cts.Token;
        _threadStop = false;
        _holdCommit = false;
        lock (_handleLock)
        {
            _threadVolume = _volumeHandle; // ownership moves to the thread
            _volumeHandle = 0;
        }
        bool register = !_frnsRegistered;
        var worker = new WorkerThread("DL-Live-USN", () => Run(register), OnThreadFault);
        _worker = worker;
        worker.Start();
    }

    /// <summary>Stops the reading thread; true once it has exited (false: still running, or called on that thread).</summary>
    private bool StopThread(bool unbounded)
    {
        WorkerThread? worker;
        lock (_lifeLock)
        {
            worker = _worker;
            _restartPending = false;
        }
        _threadStop = true;
        CancelThreadIo();
        if (worker == null) return true;
        if (worker.IsCurrent) return false;
        return unbounded ? worker.JoinUnbounded(CancelThreadIo) : worker.Join(DeviceStopWait, CancelThreadIo);
    }

    /// <summary>Cancels the reading thread's rescans (token) and its journal read (CancelIoEx on its own handle).</summary>
    private void CancelThreadIo()
    {
        try { Volatile.Read(ref _cts).Cancel(); } catch (ObjectDisposedException) { }
        lock (_handleLock)
            if (_threadVolume != 0) Kernel32.CancelIoEx(_threadVolume, null);
    }

    /// <summary>End of a reading thread: close its handle; release everything after Dispose, or start a deferred restart.</summary>
    private void OnThreadExit(nint volume)
    {
        lock (_handleLock)
        {
            if (volume != 0 && _threadVolume == volume) _threadVolume = 0;
            if (volume != 0) Kernel32.CloseHandle(volume);
        }
        if (Volatile.Read(ref _disposed) != 0)
        {
            ReleaseResources();
            return;
        }
        lock (_lifeLock)
        {
            if (!_restartPending) return;
            _restartPending = false;
            if (!_closedForDevice && !_stale && _applier != null && Volatile.Read(ref _disposed) == 0) StartThreadCore();
        }
    }

    private void Run(bool registerFrns)
    {
        nint volume;
        lock (_handleLock) volume = _threadVolume;
        nint evt = 0;
        byte* buffer = null;
        NativeOverlapped* ov = null;
        try
        {
            var applier = _applier!;
            try { LiveUpdateApplier.Prewarm(); } catch (Exception ex) when (ex is not OutOfMemoryException) { _counters.AddError(ex.Message); }
            if (volume == 0) return;
            var batch = new UsnChangeBatch();
            if (registerFrns)
            {
                applier.RegisterDirectoryFrns();
                _frnsRegistered = true;
            }
            int size = Math.Max(4096, _opt.UsnBufferSize);
            buffer = (byte*)NativeMemory.AlignedAlloc((nuint)size, 8);
            ov = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
            evt = LiveNative.CreateEvent(0, 1, 0, 0);
            ov->EventHandle = evt;
            long freq = Stopwatch.Frequency;
            long window = (long)(_opt.CoalesceWindow.TotalSeconds * freq);
            long pollEvery = (long)(_opt.OpenHotPollInterval.TotalSeconds * freq);
            long flushAt = 0, nextPoll = Stopwatch.GetTimestamp() + pollEvery;
            long next = Interlocked.Read(ref _committedUsn);
            long readEnd = next;
            bool first = registerFrns;

            while (!_threadStop)
            {
                if (!QueryJournal(volume, evt, out var info, out int qerr))
                {
                    HandleError(qerr);
                    break;
                }
                if (info.JournalId != _journalId)
                {
                    MarkStale("The change journal id changed.");
                    break;
                }
                if (first && next < info.FirstUsn && _ownStartUsn >= info.FirstUsn)
                    next = info.FirstUsn; // only part of an intentional over-replay was overwritten; our own capture is intact
                first = false;
                if (next < info.FirstUsn)
                {
                    MarkStale("Journal records were overwritten before they were read.");
                    break;
                }

                var rd = new READ_USN_JOURNAL_DATA_V1
                {
                    StartUsn = next,
                    ReasonMask = UsnReason.ReadMask,
                    ReturnOnlyOnClose = 0,
                    Timeout = 0,
                    BytesToWaitFor = 1,
                    UsnJournalID = _journalId,
                    MinMajorVersion = 2,
                    MaxMajorVersion = 3,
                };
                LiveNative.ResetEvent(evt);
                int ok = Kernel32.DeviceIoControlRaw(volume, IoCtl.FsctlReadUsnJournal, &rd, (uint)sizeof(READ_USN_JOURNAL_DATA_V1),
                    buffer, (uint)size, out _, ov);
                int err = ok != 0 ? 0 : Marshal.GetLastPInvokeError();
                if (err != 0 && err != Win32Error.IoPending)
                {
                    HandleError(err);
                    break;
                }

                // Wait for records; flush the batch and poll open-hot files on the way.
                bool stopped = false;
                while (true)
                {
                    long now = Stopwatch.GetTimestamp();
                    long due = nextPoll;
                    if (!batch.IsEmpty && flushAt < due) due = flushAt;
                    uint timeout = (uint)Math.Clamp((due - now) * 1000 / freq, 0, 1000);
                    if (LiveNative.WaitForSingleObject(evt, timeout) == LiveNative.WaitObject0) break;
                    if (_threadStop)
                    {
                        Kernel32.CancelIoEx(volume, ov);
                        Kernel32.GetOverlappedResult(volume, ov, out _, 1); // the read must be finished before ov/buffer are freed
                        stopped = true;
                        break;
                    }
                    now = Stopwatch.GetTimestamp();
                    if (!batch.IsEmpty && now >= flushAt) { Flush(applier, batch, readEnd); flushAt = 0; }
                    if (now >= nextPoll) { PollHot(applier); nextPoll = now + pollEvery; }
                }
                if (stopped) break;

                if (Kernel32.GetOverlappedResult(volume, ov, out uint bytes, 0) == 0)
                {
                    int rerr = Marshal.GetLastPInvokeError();
                    if (rerr != Win32Error.OperationAborted) HandleError(rerr);
                    break;
                }
                if (bytes >= 8)
                {
                    var reader = new UsnBufferReader(new ReadOnlySpan<byte>(buffer, (int)bytes));
                    while (reader.MoveNext()) batch.Add(reader.Current, reader.CurrentName);
                    if (reader.NextUsn > next) next = reader.NextUsn;
                    readEnd = next;
                    if (!batch.IsEmpty && flushAt == 0) flushAt = Stopwatch.GetTimestamp() + window;
                }
                long t = Stopwatch.GetTimestamp();
                if (_threadStop) break; // a batch read while stopping is replayed from the committed position later
                if (!batch.IsEmpty && (t >= flushAt || batch.RecordCount >= _opt.MaxBatchRecords)) { Flush(applier, batch, readEnd); flushAt = 0; }
                else if (batch.IsEmpty) Commit(readEnd);
                if (t >= nextPoll) { PollHot(applier); nextPoll = t + pollEvery; }
            }
        }
        catch (Exception ex)
        {
            OnThreadFault(ex); // every exception: one escaping this thread would end the process
        }
        finally
        {
            if (ov != null) NativeMemory.Free(ov);
            if (buffer != null) NativeMemory.AlignedFree(buffer);
            if (evt != 0) Kernel32.CloseHandle(evt);
            // From here on this thread never touches the store again.
            OnThreadExit(volume);
        }
    }

    /// <summary>
    /// An exception that ended the reading thread's loop (or escaped its handlers, see <see cref="WorkerThread"/>). Out of
    /// memory (InsufficientMemoryException too: a store pool's capacity, a failed commit) while a batch was applied leaves a
    /// consistent store (every edit is complete; Apply's finally released the write lock) that may miss the rest of the
    /// batch, whose journal position was not committed: the store is marked <see cref="LiveState.Stale"/> (offered for a
    /// rescan). Anything else turns live updates off.
    /// </summary>
    internal void OnThreadFault(Exception ex)
    {
        if (ex is OutOfMemoryException) MarkStale("Out of memory while applying changes: " + ex.Message);
        else Fail(ex.ToString());
    }

    private void Flush(LiveUpdateApplier applier, UsnChangeBatch batch, long readEnd)
    {
        bool complete;
        lock (_openHot) complete = applier.Apply(batch, _openHot);
        batch.Clear();
        if (applier.RootLost)
        {
            MarkStale("The scanned folder was renamed, moved or deleted.");
            _threadStop = true; // nothing more can be applied safely
            return;
        }
        if (applier.StaleReason != null)
        {
            // A subtree rescan stopped early (out of memory / capacity) and was not merged (reason already recorded). A
            // stale USN watcher stops reading: the App then edits the store itself.
            MarkStale(null);
            _threadStop = true;
            return;
        }
        // A batch cut short by cancellation (device removal / dispose skipped its rescans) is replayed from the
        // committed position after Reopen: never move past it in this run.
        if (!complete) _holdCommit = true;
        Commit(readEnd);
    }

    private void Commit(long usn)
    {
        if (!_holdCommit) Interlocked.Exchange(ref _committedUsn, usn);
    }

    private void PollHot(LiveUpdateApplier applier)
    {
        lock (_openHot)
            if (_openHot.Count > 0) applier.PollOpenHot(_openHot);
    }

    private void HandleError(int error)
    {
        if (error is Win32Error.JournalEntryDeleted or Win32Error.JournalDeleteInProgress or Win32Error.JournalNotActive)
            MarkStale($"Change journal error {error}.");
        else if (error != Win32Error.OperationAborted)
            Fail($"FSCTL_READ_USN_JOURNAL failed (error {error}).");
    }

    private void MarkStale(string? reason)
    {
        _stale = true;
        if (reason != null) _counters.AddError(reason);
        var store = _store;
        if (store != null) store.Phase = StorePhase.Stale;
        SetState(LiveState.Stale);
    }

    private void Fail(string reason)
    {
        _counters.AddError(reason);
        if (!_stale) SetState(LiveState.Off);
    }

    private void SetState(LiveState state)
    {
        if (Volatile.Read(ref _disposed) != 0) state = LiveState.Off;
        if (Interlocked.Exchange(ref _state, (int)state) == (int)state) return;
        // Raised on the reading thread too: a throwing handler must not end it (its catch would rethrow from Fail and
        // take the process down) or skip committing the journal position.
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
}
