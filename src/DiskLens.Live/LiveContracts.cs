using System.Diagnostics;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.Live;

/// <summary>What the status bar shows as "Canlı: USN | İzleyici | Kapalı" (+ stale info bar).</summary>
public enum LiveState
{
    /// <summary>Not watching (not started, disposed, handles closed for device removal, or a fatal watch error).</summary>
    Off = 0,
    /// <summary>USN change journal (elevated, NTFS).</summary>
    Usn = 1,
    /// <summary>ReadDirectoryChanges(Ex)W watcher.</summary>
    Watcher = 2,
    /// <summary>Events were lost (journal wrapped/deleted, repeated overflow). The store may be wrong; offer a rescan.</summary>
    Stale = 3,
}

/// <summary>Which watcher <see cref="LiveUpdateService"/> picked.</summary>
public enum LiveWatcherKind
{
    None = 0,
    Usn = 1,
    Directory = 2,
}

/// <summary>Why <see cref="LiveUpdateService"/> fell back to the directory watcher although USN was eligible.</summary>
public enum LiveFallbackReason
{
    None = 0,
    /// <summary>The volume or its change journal could not be opened/queried (see <see cref="LiveUpdateService.Notice"/>).</summary>
    JournalUnavailable = 1,
    /// <summary>The finished store had no FRN map; changes made during the scan may be missing.</summary>
    NoFrnMap = 2,
    /// <summary>Attaching the finished store failed (see <see cref="LiveUpdateService.Notice"/>); live updates are off.</summary>
    AttachFailed = 3,
}

/// <summary>How live re-queries compute a file's allocated size (must match the engine that built the store).</summary>
public enum AllocationPolicy
{
    /// <summary>Directory-engine semantics: FileStandardInfo.AllocationSize, FileCompressionInfo for
    /// compressed/sparse/WOF files, NTFS files with <c>0 &lt; alloc &lt; cluster</c> are resident (0).</summary>
    Reported = 0,
    /// <summary><see cref="ReferenceWalker"/> semantics: EOF (or compressed size for compressed/sparse) rounded up to the cluster size.</summary>
    ClusterRounded = 1,
}

/// <summary>
/// A live-update source for one scanned store. Implementations: <see cref="UsnJournalWatcher"/>,
/// <see cref="DirectoryChangeWatcher"/> and the facade <see cref="LiveUpdateService"/>.
/// </summary>
/// <remarks>
/// <para><b>Lifecycle.</b> Call <see cref="StartEarly"/> before (or as) the scan starts, so no change made during the
/// scan is missed: the USN watcher records the journal position, the directory watcher arms the notification
/// and queues events. After the scan has been finalized call <see cref="Attach"/>: queued events are replayed
/// (applying is idempotent — every value is re-queried from disk) and live application begins.
/// <see cref="Start"/> does both at once (no early capture).</para>
/// <para><b>Threads.</b> All store mutations happen on the watcher's own thread under
/// <see cref="NodeStore.Lock"/> (write mode, short slices). Events are raised on that thread (or an I/O completion
/// thread) unless <see cref="LiveOptions.EventContext"/> is set on the <see cref="LiveUpdateService"/>, which then posts
/// them. A handler that throws there is recorded in <see cref="LiveCounters.LastError"/>; the exception never ends the
/// watcher thread or the process.</para>
/// <para><b>Store lifetime.</b> <see cref="IDisposable.Dispose"/> cancels every I/O the watcher has in flight
/// (CancelIoEx on its handles, CancelSynchronousIo on its thread, the cancellation token of subtree rescans, which a
/// graft observes between two complete edits) and then waits for the watcher thread <b>without a time limit</b>.
/// When it returns, the watcher no longer reads or writes the store and never will again, so the caller may free it.
/// This holds for every call, also a second one made while the first is still waiting. Dispose never waits for the
/// thread that calls it or for <see cref="LiveOptions.EventContext"/>: the watcher thread only <i>posts</i> to that context
/// (never sends), so Dispose may block the UI thread without deadlocking with the events the watcher raises meanwhile
/// (they are delivered after it returns). It does block for as long as the watcher thread needs to see the cancellation
/// (normally milliseconds; a rescan stuck in a kernel call that cannot be cancelled keeps it waiting), so the App
/// disposes on a pool thread.
/// The only exception is a call made on the watcher's own thread (an event handler without an
/// <see cref="LiveOptions.EventContext"/>): it cannot wait for itself and returns at once; the thread finishes the
/// batch it is in (its rescans cancelled) and exits. <see cref="IsStopped"/> / <see cref="Stopped"/> report the moment the thread has exited
/// (also useful to a thread other than the one disposing, e.g. to defer releasing the store while a background
/// Dispose is still waiting on a thread stuck in a kernel call that cannot be cancelled). Never call Dispose while
/// holding <see cref="NodeStore.Lock"/> or from a thread that a synchronous event handler waits for.</para>
/// </remarks>
public interface ILiveWatcher : IDisposable
{
    LiveState State { get; }

    /// <summary>
    /// True once the watcher was disposed and its thread has exited: it will never touch the store again. False before
    /// <see cref="IDisposable.Dispose"/> (a watcher whose handles are closed for device removal is not stopped).
    /// </summary>
    bool IsStopped { get; }

    /// <summary>Completes when <see cref="IsStopped"/> becomes true (never faults or cancels).</summary>
    Task Stopped { get; }

    /// <summary>
    /// Re-derives what to watch from the attached store's <see cref="NodeStore.ScanRoot"/> after the App re-rooted a
    /// whole-volume store. The directory watcher keeps its watch when the new root is the watched folder or below it;
    /// otherwise it moves the watch to the new root and rescans that root once (changes made outside the old folder
    /// were never seen). Runs on the watcher thread after any batch in progress; the task completes after a check that
    /// read <see cref="NodeStore.ScanRoot"/> after this call (so a re-root made before the call is covered), with true
    /// when that check moved the watch. Completes with false after Dispose. The USN watcher covers the whole volume and
    /// always completes with false.
    /// </summary>
    Task<bool> RefreshWatchScope();

    /// <summary>Diagnostic counters (tests, status bar tooltips).</summary>
    LiveCounters Counters { get; }

    /// <summary>Raised whenever <see cref="State"/> changes.</summary>
    event Action<LiveState>? StateChanged;

    /// <summary>
    /// Raised once per applied batch with the store version after the batch and the DirIds whose child list or
    /// direct children changed (their ancestors' totals changed too).
    /// </summary>
    event Action<long, IReadOnlyCollection<uint>>? BatchApplied;

    /// <summary>Begins capturing changes for <paramref name="session"/>'s root before the store exists.</summary>
    void StartEarly(ScanSession session);

    /// <summary>Attaches the finalized store: replays captured changes, then applies live ones.</summary>
    void Attach(NodeStore store);

    /// <summary><see cref="StartEarly"/> + <see cref="Attach"/>.</summary>
    void Start(NodeStore store, ScanSession session);

    /// <summary>
    /// Device-removal hook (DBT_DEVICEQUERYREMOVE): closes every handle this watcher holds on the volume
    /// (<c>\\?\Volume{GUID}\</c>, or the volume root such as <c>E:\</c>). State becomes <see cref="LiveState.Off"/>.
    /// No-op for other volumes. Until <see cref="Reopen"/> nothing opens a handle on that volume again: not
    /// <see cref="StartEarly"/>/<see cref="Attach"/> called afterwards (a call made before the watcher knows its volume
    /// is remembered and applied when it starts), not the metadata source, not a rescan, and no batch is applied (events
    /// already captured stay queued; work cut short by the close is redone after <see cref="Reopen"/>).
    /// </summary>
    void CloseVolumeHandles(string volumeGuidPath);

    /// <summary>Re-opens the handles closed by <see cref="CloseVolumeHandles"/> (DBT_DEVICEQUERYREMOVEFAILED).</summary>
    void Reopen();
}

/// <summary>Tuning knobs. Defaults follow the plan (§3 / design §4).</summary>
public sealed record LiveOptions
{
    /// <summary>Events are coalesced for this long before a batch is applied.</summary>
    public TimeSpan CoalesceWindow { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>ReadDirectoryChanges buffer for local volumes.</summary>
    public int DirectoryBufferSize { get; init; } = 512 * 1024;

    /// <summary>ReadDirectoryChanges buffer for network shares (SMB limits it to 64 KB).</summary>
    public int RemoteDirectoryBufferSize { get; init; } = 64 * 1024;

    /// <summary>Use ReadDirectoryChangesExW (extended information) on NTFS. Falls back automatically.</summary>
    public bool UseExtendedNotifications { get; init; } = true;

    /// <summary>
    /// Directory watcher: a batch that ends with the first half of a rename (RENAMED_OLD_NAME) leaves it for the next
    /// batch, for at most this long after it arrived, so a rename whose second half comes in a later completion still
    /// keeps the node (and a renamed folder is not rescanned). After that it counts as a removal.
    /// </summary>
    public TimeSpan RenamePairWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>FSCTL_READ_USN_JOURNAL output buffer.</summary>
    public int UsnBufferSize { get; init; } = 256 * 1024;

    /// <summary>Directories with events this recent form the "hot set" rescanned after an overflow.</summary>
    public TimeSpan HotSetWindow { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>More than this many overflows within <see cref="OverflowWindow"/> marks the store stale.</summary>
    public int MaxOverflows { get; init; } = 3;

    public TimeSpan OverflowWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>USN: files whose last record lacked CLOSE are re-queried at this interval until CLOSE arrives.</summary>
    public TimeSpan OpenHotPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound of the USN open-hot set.</summary>
    public int MaxOpenHot { get; init; } = 4096;

    /// <summary>A write-lock slice is released (and the version bumped) after this many mutations...</summary>
    public int MaxOpsPerLock { get; init; } = 512;

    /// <summary>...or after holding the lock this long.</summary>
    public TimeSpan LockBudget { get; init; } = TimeSpan.FromMilliseconds(1);

    /// <summary>Events queued before <see cref="ILiveWatcher.Attach"/> beyond this count are dropped (their directories get rescanned).</summary>
    public int MaxPendingEvents { get; init; } = 1_000_000;

    /// <summary>USN batches are flushed early once they hold this many records.</summary>
    public int MaxBatchRecords { get; init; } = 50_000;

    /// <summary>Allocation semantics for re-queries; null = derived from <see cref="NodeStore.EngineName"/>.</summary>
    public AllocationPolicy? Allocation { get; init; }

    /// <summary><see cref="LiveUpdateService"/> posts its events through this context (typically the UI thread's).</summary>
    public SynchronizationContext? EventContext { get; init; }
}

/// <summary>Thread-safe diagnostic counters of a watcher.</summary>
public sealed class LiveCounters
{
    private long _events, _batches, _operations, _queries, _rescans, _overflows, _errors, _lastBatchTicks, _maxLockTicks, _lockSlices,
        _compactions, _maxCompactionTicks, _slowSlices;
    private volatile string? _lastError;

    /// <summary>Raw events/records received (including those outside the store).</summary>
    public long Events => Volatile.Read(ref _events);
    public long Batches => Volatile.Read(ref _batches);
    /// <summary>Structural or value mutations applied to the store.</summary>
    public long Operations => Volatile.Read(ref _operations);
    /// <summary>Metadata re-queries issued.</summary>
    public long Queries => Volatile.Read(ref _queries);
    /// <summary>Subtree rescans executed.</summary>
    public long Rescans => Volatile.Read(ref _rescans);
    /// <summary>Notification overflows (ERROR_NOTIFY_ENUM_DIR / zero-byte completions).</summary>
    public long Overflows => Volatile.Read(ref _overflows);
    public long Errors => Volatile.Read(ref _errors);
    public int LockSlices => (int)Volatile.Read(ref _lockSlices);
    /// <summary>Write-lock slices that took longer than 2 ms (GC pauses and OS scheduling included).</summary>
    public int SlowLockSlices => (int)Volatile.Read(ref _slowSlices);
    public string? LastError => _lastError;

    /// <summary>Longest single write-lock hold (child-pool compactions excluded, see <see cref="MaxCompaction"/>).</summary>
    public TimeSpan MaxLockHold => ToTimeSpan(Volatile.Read(ref _maxLockTicks));

    /// <summary>Child-pool compactions (<see cref="StoreMutator.CompactIfNeeded"/>) performed.</summary>
    public long Compactions => Volatile.Read(ref _compactions);

    /// <summary>Longest compaction (one write-lock hold, O(directories)).</summary>
    public TimeSpan MaxCompaction => ToTimeSpan(Volatile.Read(ref _maxCompactionTicks));

    private static TimeSpan ToTimeSpan(long stopwatchTicks) =>
        TimeSpan.FromTicks((long)(stopwatchTicks * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency)));

    internal void CompactionDone(long ticks)
    {
        Interlocked.Increment(ref _compactions);
        long cur;
        while (ticks > (cur = Volatile.Read(ref _maxCompactionTicks)))
            if (Interlocked.CompareExchange(ref _maxCompactionTicks, ticks, cur) == cur) break;
    }

    /// <summary><see cref="Stopwatch.GetTimestamp"/> of the last applied batch (0 = none).</summary>
    public long LastBatchTimestamp => Volatile.Read(ref _lastBatchTicks);

    internal void AddEvents(long n) => Interlocked.Add(ref _events, n);
    internal void AddOperations(long n) => Interlocked.Add(ref _operations, n);
    internal void AddQuery() => Interlocked.Increment(ref _queries);
    internal void AddRescan() => Interlocked.Increment(ref _rescans);
    internal void AddOverflow() => Interlocked.Increment(ref _overflows);
    internal void AddError(string message)
    {
        Interlocked.Increment(ref _errors);
        _lastError = message;
    }

    internal void BatchDone()
    {
        Interlocked.Increment(ref _batches);
        Volatile.Write(ref _lastBatchTicks, Stopwatch.GetTimestamp());
    }

    internal void LockHeld(long ticks)
    {
        Interlocked.Increment(ref _lockSlices);
        if (ticks > Stopwatch.Frequency / 500) Interlocked.Increment(ref _slowSlices); // > 2 ms
        long cur;
        while (ticks > (cur = Volatile.Read(ref _maxLockTicks)))
            if (Interlocked.CompareExchange(ref _maxLockTicks, ticks, cur) == cur) break;
    }
}
