using System.Diagnostics;
using System.Runtime;
using DiskLens.Core.Model;

namespace DiskLens.Core.Scanning;

/// <summary>
/// Runs a scan on a dedicated thread: tries the engines in order (fallback when one fails before it publishes a
/// store), then finalizes the store (sorted child blocks) and sets the final phase. Never throws; failures land in
/// <see cref="ScanSession.Fault"/>. A session publishes at most one store: an engine that fails after
/// <see cref="ScanSession.PublishStore"/> is not replaced; its partial store is still finalized and the session ends
/// <see cref="ScanPhase.Failed"/>.
/// </summary>
public static class ScanRunner
{
    /// <param name="engines">Primary engine first, then fallbacks.</param>
    /// <param name="configure">Called before the scan starts (subscribe to session events here).</param>
    public static ScanSession Start(ScanRequest request, IReadOnlyList<IScanEngine> engines, Action<ScanSession>? configure = null) =>
        Start(request, VolumeInspector.Inspect(request.RootPath), engines, configure);

    /// <summary>Starts a scan with an already inspected <paramref name="volume"/> (avoids a second volume query).</summary>
    public static ScanSession Start(ScanRequest request, VolumeInfo volume, IReadOnlyList<IScanEngine> engines, Action<ScanSession>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(volume);
        if (engines.Count == 0) throw new ArgumentException("At least one engine is required.", nameof(engines));
        var session = new ScanSession(request, volume);
        configure?.Invoke(session);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Completion = tcs.Task;
        var thread = new Thread(() =>
        {
            try { RunCore(session, engines).GetAwaiter().GetResult(); }
            catch (Exception ex) { session.Fault = ex; session.SetPhase(ScanPhase.Failed, ex.Message); }
            finally { tcs.TrySetResult(); }
        })
        {
            IsBackground = true,
            Name = "DL-ScanRunner",
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
        return session;
    }

    /// <summary>Synchronous variant for tools and tests.</summary>
    public static ScanSession Run(ScanRequest request, IReadOnlyList<IScanEngine> engines, Action<ScanSession>? configure = null)
    {
        var s = Start(request, engines, configure);
        s.Completion.GetAwaiter().GetResult();
        return s;
    }

    private static async Task RunCore(ScanSession session, IReadOnlyList<IScanEngine> engines)
    {
        var ct = session.Cancellation.Token;
        session.Elapsed.Start();
        session.SetPhase(ScanPhase.Preparing);
        bool ran = false;
        Exception? afterPublish = null;
        var notes = new List<string>();
        for (int i = 0; i < engines.Count; i++)
        {
            var engine = engines[i];
            if (!engine.CanScan(session.Request, session.Volume, out string? reason))
            {
                if (reason != null) notes.Add($"{engine.Name}: {reason}");
                continue;
            }
            session.EngineName = engine.Name;
            try
            {
                await engine.RunAsync(session, ct).ConfigureAwait(false);
                ran = true;
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ran = true;
                break;
            }
            catch (Exception ex) when (session.Store != null)
            {
                // The engine failed AFTER publishing its store: never fall back. The UI and live updates already hold
                // that store, and a second one on the same session would leave a watcher on a store nobody leases.
                // Keep the partial results (finalized below) and fail the session with the engine's exception.
                afterPublish = ex;
                ran = true;
                break;
            }
            catch (Exception ex) when (i < engines.Count - 1)
            {
                notes.Add($"{engine.Name}: {ex.Message}");
            }
        }

        if (notes.Count > 0)
        {
            // Keep the engine's own notice (e.g. the Dir engine's out-of-memory note) after the fallback notes.
            string joined = string.Join(" | ", notes);
            string? own = session.Notice;
            session.Notice = string.IsNullOrEmpty(own) ? joined : joined + " | " + own;
        }
        if (!ran)
        {
            session.Elapsed.Stop();
            session.Fault ??= new InvalidOperationException(session.Notice ?? "No engine could scan the target.");
            session.SetPhase(ScanPhase.Failed, session.Fault.Message);
            return;
        }

        var store = session.Store;
        if (store != null)
        {
            store.EngineName = session.EngineName;
            store.Volume ??= session.Volume;
            session.SetPhase(ScanPhase.Finalizing);
            StoreFinalizer.Finalize(store, out var stats);
            session.FinalizeStats = stats;
        }
        session.Elapsed.Stop();
        if (store != null && session.Request.Options.ReleaseMemoryAfterScan) session.ReleaseMemoryMs = ReleaseMemory();
        if (afterPublish != null)
        {
            session.Fault = afterPublish;
            session.SetPhase(ScanPhase.Failed, afterPublish.Message);
            return;
        }
        session.SetPhase(ct.IsCancellationRequested ? ScanPhase.Cancelled : ScanPhase.Complete);
    }

    /// <summary>
    /// One aggressive, blocking, compacting full collection (LOH included): the garbage a scan leaves behind (the name
    /// de-duplication cache, hard-link pass arrays, side-table resizes, finalize scratch) is returned to the OS before
    /// the UI and live updates start allocating, instead of lingering until the next gen-2 GC. Never throws.
    /// </summary>
    private static double ReleaseMemory()
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        catch (Exception)
        {
            // Purely an optimization: never fail a finished scan over it.
        }
        return Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }
}
