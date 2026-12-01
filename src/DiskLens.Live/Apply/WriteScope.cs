using System.Diagnostics;
using DiskLens.Core.Model;

namespace DiskLens.Live.Apply;

/// <summary>
/// Holds <see cref="NodeStore.Lock"/> in write mode in short slices: after <see cref="LiveOptions.MaxOpsPerLock"/>
/// mutations or <see cref="LiveOptions.LockBudget"/> the slice ends (version bumped, lock released so readers
/// can paint), and a new one begins. Every slice boundary is between complete mutations, so readers always see a
/// consistent tree with exact totals. Single-threaded (the watcher's apply thread).
/// </summary>
internal sealed class WriteScope
{
    private readonly NodeStore _store;
    private readonly LiveCounters _counters;
    private readonly int _maxOps;
    private readonly long _budgetTicks;
    private bool _held;
    private bool _dirty;
    private int _ops;
    private long _since;
    private ThreadPriority _priority = ThreadPriority.Normal;

    public WriteScope(NodeStore store, LiveCounters counters, LiveOptions options)
    {
        _store = store;
        _counters = counters;
        _maxOps = Math.Max(1, options.MaxOpsPerLock);
        _budgetTicks = Math.Max(1, (long)(options.LockBudget.TotalSeconds * Stopwatch.Frequency));
    }

    public bool Held => _held;

    public void Enter()
    {
        if (_held) return;
        // The watcher threads run below normal priority; while they hold the write lock (blocking UI paints)
        // they must not be preempted by ordinary work, so the slice runs above normal.
        var thread = Thread.CurrentThread;
        _priority = thread.Priority;
        if (_priority < ThreadPriority.AboveNormal) thread.Priority = ThreadPriority.AboveNormal;
        _store.Lock.EnterWriteLock();
        _held = true;
        _ops = 0;
        _since = Stopwatch.GetTimestamp();
    }

    /// <summary>Records one completed mutation; may end the slice and start a new one.</summary>
    public void Mutated()
    {
        Debug.Assert(_held, "mutation outside the write lock");
        _dirty = true;
        if (++_ops >= _maxOps || Stopwatch.GetTimestamp() - _since >= _budgetTicks) Rotate();
    }

    /// <summary>Budget check between work items that may not mutate anything (no-op reconciles, merge lookups).</summary>
    public void Tick()
    {
        if (_held && Stopwatch.GetTimestamp() - _since >= _budgetTicks) Rotate();
    }

    private void Rotate()
    {
        Exit();
        Thread.Yield();
        Enter();
    }

    /// <summary>Marks the slice as changed without the slice-length check (one indivisible edit such as a compaction).</summary>
    public void MarkDirty() => _dirty = true;

    /// <summary>Ends the slice: bumps the version once if anything changed, releases the lock.</summary>
    /// <param name="compaction">The slice was a child-pool compaction (reported separately in the counters).</param>
    public void Exit(bool compaction = false)
    {
        if (!_held) return;
        if (_dirty)
        {
            _store.BumpVersion();
            _dirty = false;
        }
        long held = Stopwatch.GetTimestamp() - _since;
        _store.Lock.ExitWriteLock();
        _held = false;
        if (Thread.CurrentThread.Priority != _priority) Thread.CurrentThread.Priority = _priority;
        if (compaction) _counters.CompactionDone(held);
        else _counters.LockHeld(held);
    }
}
