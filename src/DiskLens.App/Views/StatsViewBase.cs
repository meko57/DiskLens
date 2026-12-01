using DiskLens.App.Controls;
using DiskLens.App.Services;
using DiskLens.App.Theming;
using DiskLens.Core.Model;

namespace DiskLens.App.Views;

/// <summary>
/// Shared plumbing of the bottom-pane views: scoped to the treemap root, recomputed off the UI thread with a
/// 300 ms debounce and only while the view is active (its tab selected), under the store read lock.
/// </summary>
internal abstract class StatsViewBase : UserControl, IThemedControl
{
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 300 };
    private CancellationTokenSource? _cts;
    private bool _dirty = true;
    private bool _active;
    private int _generation;

    protected StatsViewBase()
    {
        Grid = new FlatGrid { Dock = DockStyle.Fill };
        Controls.Add(Grid);
        _debounce.Tick += (_, _) => { _debounce.Stop(); StartCompute(); };
    }

    protected FlatGrid Grid { get; }
    protected StoreLease? Lease { get; private set; }

    /// <summary>
    /// Valid inside <see cref="Apply"/>: the rows being replaced came from the same store, so node and extension ids
    /// of the old and new rows are comparable (used to keep the focused row).
    /// </summary>
    protected bool SameStoreAsPrevious { get; private set; }

    private StoreLease? _appliedLease;
    protected uint Root { get; private set; } = NodeStore.None;
    protected bool Computing { get; private set; }

    /// <summary>True while the view's tab is selected; computing happens only then.</summary>
    public bool IsActive
    {
        get => _active;
        set
        {
            _active = value;
            if (value && _dirty) Schedule();
        }
    }

    public void SetContext(StoreLease? lease, uint root)
    {
        bool changed = !ReferenceEquals(lease, Lease) || root != Root;
        Lease = lease;
        Root = root;
        if (lease == null) { _cts?.Cancel(); _appliedLease = null; Clear(); return; }
        if (changed) MarkDirty();
    }

    /// <summary>Data changed (store version, scan progress, mode): recompute when active.</summary>
    public void MarkDirty()
    {
        _dirty = true;
        if (_active) Schedule();
    }

    private void Schedule()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private void StartCompute()
    {
        var lease = Lease;
        uint root = Root;
        if (lease == null || root == NodeStore.None) return;
        if (!lease.TryAddRef()) return;
        _dirty = false;
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        int gen = ++_generation;
        Computing = true;
        OnComputingChanged();
        var input = CaptureInput();
        Task.Run(() =>
        {
            object? result = null;
            try
            {
                var store = lease.Store;
                if (store.Lock.TryEnterReadLock(TimeSpan.FromSeconds(10)))
                {
                    try
                    {
                        if (root < store.ReadableNodeCount && store.IsLive(root))
                            result = Compute(store, root, input, cts.Token);
                    }
                    finally { store.Lock.ExitReadLock(); }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            finally { lease.Release(); }
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (gen != _generation) return;
                    Computing = false;
                    if (!cts.IsCancellationRequested && ReferenceEquals(lease, Lease))
                    {
                        if (result != null)
                        {
                            SameStoreAsPrevious = ReferenceEquals(lease, _appliedLease);
                            _appliedLease = lease;
                            Apply(result);
                        }
                        else MarkDirty(); // the lock wait timed out (long write batch): try again
                    }
                    OnComputingChanged();
                });
            }
            catch (InvalidOperationException) { }
        });
    }

    /// <summary>UI-thread values needed by <see cref="Compute"/> (e.g. TopN, mode).</summary>
    protected virtual object? CaptureInput() => null;

    /// <summary>Runs on a worker thread holding the read lock.</summary>
    protected abstract object Compute(NodeStore store, uint root, object? input, CancellationToken ct);

    /// <summary>UI thread: show the computed result.</summary>
    protected abstract void Apply(object result);

    protected abstract void Clear();

    protected virtual void OnComputingChanged() { }

    public virtual void ApplyStrings() => Grid.Invalidate();

    public virtual void ApplyTheme(Palette palette)
    {
        BackColor = palette.Back;
        Grid.ApplyTheme(palette);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _debounce.Dispose();
        }
        base.Dispose(disposing);
    }
}
