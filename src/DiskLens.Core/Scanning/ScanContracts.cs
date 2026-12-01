using System.Collections.Concurrent;
using System.Diagnostics;
using DiskLens.Core.Model;

namespace DiskLens.Core.Scanning;

public enum ScanEngineKind
{
    Auto = 0,
    Mft = 1,
    Dir = 2,
    /// <summary>Simple single-threaded managed walker (tests / oracle / last resort).</summary>
    Reference = 3,
}

public enum ScanPhase
{
    Preparing = 0,
    ReadingMft = 1,
    Enumerating = 2,
    Building = 3,
    Finalizing = 4,
    Complete = 5,
    Cancelled = 6,
    Failed = 7,
}

/// <summary>User-facing scan options.</summary>
public sealed record ScanOptions
{
    /// <summary>0 = automatic (storage-aware).</summary>
    public int ThreadCount { get; init; }
    /// <summary>Do not descend into cloud folders whose listing is not local (RECALL_ON_OPEN).</summary>
    public bool SkipUnpopulatedCloudDirs { get; init; } = true;
    /// <summary>Count each hard-linked file once (secondaries excluded from totals).</summary>
    public bool CountHardLinksOnce { get; init; } = true;
    /// <summary>MFT engine: keep NTFS metafiles under a synthetic node.</summary>
    public bool ShowNtfsMetadata { get; init; }
    /// <summary>MFT engine: count $I30 index allocation as the directory's own allocated size.</summary>
    public bool IncludeDirIndexAllocation { get; init; }
    /// <summary>
    /// After a full scan is finalized (and before <see cref="ScanPhase.Complete"/> is published), run one aggressive full
    /// garbage collection: it compacts the large-object heap and decommits free GC memory, so the scan's transient
    /// buffers (name cache, hard-link pass, finalize scratch) leave the working set before consumers attach. A few ms.
    /// </summary>
    public bool ReleaseMemoryAfterScan { get; init; } = true;
}

/// <summary>What to scan and how.</summary>
public sealed record ScanRequest
{
    /// <summary>Normalized DOS path (see <see cref="PathNormalizer.Normalize"/>), e.g. <c>C:\</c> or <c>D:\Projects</c>.</summary>
    public required string RootPath { get; init; }
    public ScanOptions Options { get; init; } = new();
    public ScanEngineKind Engine { get; init; } = ScanEngineKind.Auto;

    /// <summary>Optional node-capacity hint for the store (0 = default 2^28). Small sub-tree rescans should pass e.g. 2^20.</summary>
    public uint NodeCapacityHint { get; init; }

    /// <summary>The capacity engines should pass to <see cref="NodeStore"/>.</summary>
    public uint EffectiveNodeCapacity => NodeCapacityHint == 0 ? NodeStore.DefaultNodeCapacity : Math.Max(1024u, NodeCapacityHint);
}

/// <summary>A directory that could not be read.</summary>
public readonly record struct ScanError(uint Node, int NtStatus, string? Detail = null);

/// <summary>A scan engine. Implementations must be re-entrant (one instance may run several sessions).</summary>
public interface IScanEngine
{
    /// <summary>Short display name: "MFT", "Dir", "Reference".</summary>
    string Name { get; }

    /// <summary>Returns false (with a localizable reason key/text) when this engine cannot scan the request.</summary>
    bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason);

    /// <summary>
    /// Runs the scan. Must create a <see cref="NodeStore"/>, call <see cref="ScanSession.PublishStore"/> as early
    /// as it is safe for the UI to read it, keep <see cref="ScanSession.ItemsProcessed"/> current, report
    /// inaccessible directories via <see cref="ScanSession.ReportError"/>, honor <paramref name="ct"/>, and
    /// return when every node is published (the runner then finalizes the store).
    /// Throwing before <see cref="ScanSession.PublishStore"/> lets the runner fall back to another engine; throwing
    /// after it fails the session (<see cref="ScanSession.Fault"/>, <see cref="ScanPhase.Failed"/>) with the published
    /// store kept and finalized (no fallback: a session has at most one store). Stop every writer before throwing.
    /// </summary>
    Task RunAsync(ScanSession session, CancellationToken ct);
}

/// <summary>State of one running or finished scan, shared between the engine, the runner and the UI.</summary>
public sealed class ScanSession
{
    private NodeStore? _store;
    private int _phase;
    private long _items;
    private long _bytes;
    private long _totalHint;
    private int _errorCount;
    private volatile string? _phaseDetail;
    private volatile string? _notice;

    public ScanSession(ScanRequest request, VolumeInfo volume)
    {
        Request = request;
        Volume = volume;
    }

    public ScanRequest Request { get; }
    public VolumeInfo Volume { get; }
    public Stopwatch Elapsed { get; } = new();
    public string EngineName { get; internal set; } = "";

    /// <summary>Timings of the runner's finalize step (write-lock time, slices, bytes released); default until it ran.</summary>
    public FinalizeStats FinalizeStats { get; internal set; }

    /// <summary>Milliseconds spent releasing memory after the scan (<see cref="ScanOptions.ReleaseMemoryAfterScan"/>); 0 if skipped.</summary>
    public double ReleaseMemoryMs { get; internal set; }

    /// <summary>The store (null until the engine publishes it).</summary>
    public NodeStore? Store => Volatile.Read(ref _store);

    /// <summary>Raised (on the engine thread) when the store becomes readable.</summary>
    public event Action<ScanSession, NodeStore>? StoreAvailable;
    /// <summary>Raised (on the engine/runner thread) when the phase changes.</summary>
    public event Action<ScanSession, ScanPhase>? PhaseChanged;

    public void PublishStore(NodeStore store)
    {
        Volatile.Write(ref _store, store);
        StoreAvailable?.Invoke(this, store);
    }

    public ScanPhase Phase => (ScanPhase)Volatile.Read(ref _phase);
    public string? PhaseDetail => _phaseDetail;

    public void SetPhase(ScanPhase phase, string? detail = null)
    {
        _phaseDetail = detail;
        Volatile.Write(ref _phase, (int)phase);
        PhaseChanged?.Invoke(this, phase);
    }

    /// <summary>Entries enumerated / MFT records parsed so far.</summary>
    public long ItemsProcessed => Volatile.Read(ref _items);
    public void AddItems(long n) => Interlocked.Add(ref _items, n);

    /// <summary>Bytes read from disk (MFT engine).</summary>
    public long BytesRead => Volatile.Read(ref _bytes);
    public void AddBytes(long n) => Interlocked.Add(ref _bytes, n);

    /// <summary>Expected total items (MFT record count) for a progress bar; 0 = unknown.</summary>
    public long TotalHint { get => Volatile.Read(ref _totalHint); set => Volatile.Write(ref _totalHint, value); }

    public ConcurrentQueue<ScanError> Errors { get; } = new();
    public int ErrorCount => Volatile.Read(ref _errorCount);

    public void ReportError(uint node, int ntStatus, string? detail = null)
    {
        Errors.Enqueue(new ScanError(node, ntStatus, detail));
        Interlocked.Increment(ref _errorCount);
    }

    /// <summary>Informational message for the status bar (e.g. "MFT failed, used directory engine").</summary>
    public string? Notice { get => _notice; set => _notice = value; }

    /// <summary>Fatal exception (Phase = Failed).</summary>
    public Exception? Fault { get; internal set; }

    /// <summary>Marks the session failed (e.g. from the App's crash-safety path). Also cancels the scan.</summary>
    public void Fail(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Fault = exception;
        try { Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        SetPhase(ScanPhase.Failed, exception.Message);
    }

    /// <summary>USN journal position captured before the scan (for live updates). 0 = none.</summary>
    public ulong UsnJournalId { get; set; }
    public long StartUsn { get; set; }

    /// <summary>Task that completes when the scan (including finalize) is done.</summary>
    public Task Completion { get; internal set; } = Task.CompletedTask;

    /// <summary>Cancels the scan.</summary>
    public CancellationTokenSource Cancellation { get; } = new();
}
