using DiskLens.Core.Interop;

namespace DiskLens.Live.Apply;

/// <summary>
/// A watcher's dedicated thread: keeps a real handle of the thread (so synchronous I/O it is blocked in can be cancelled
/// with CancelSynchronousIo) and signals its exit. Joining never times out: a caller that must free the store only
/// does so once this thread can no longer touch it. An exception that escapes the body (the bodies handle their own
/// failures; e.g. out of memory inside an error handler) is passed to the fault callback instead of ending the process.
/// </summary>
internal sealed class WorkerThread
{
    private static readonly TimeSpan CancelInterval = TimeSpan.FromMilliseconds(250);

    private readonly Thread _thread;
    private readonly Action _body;
    private readonly Action<Exception>? _fault;
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private nint _native;

    public WorkerThread(string name, Action body, Action<Exception>? fault = null)
    {
        _body = body;
        _fault = fault;
        _thread = new Thread(Run) { IsBackground = true, Name = name, Priority = ThreadPriority.BelowNormal };
    }

    /// <summary>Completes after the body has returned (the thread touches nothing of the watcher any more).</summary>
    public Task Exited => _exited.Task;

    public bool HasExited => _exited.Task.IsCompleted;

    /// <summary>True when called on this thread (it cannot wait for itself).</summary>
    public bool IsCurrent => Thread.CurrentThread == _thread;

    /// <summary>Starts the thread. If that fails (out of memory / thread creation), the worker counts as exited so a
    /// later join never waits for a thread that does not exist.</summary>
    public void Start()
    {
        try
        {
            _thread.Start();
        }
        catch
        {
            _exited.TrySetResult();
            throw;
        }
    }

    private void Run()
    {
        nint h = Kernel32.DuplicateCurrentThreadHandle();
        lock (_lock) _native = h;
        try
        {
            _body();
        }
        catch (Exception ex)
        {
            // Last line of defence: an unhandled exception on a dedicated thread ends the process.
            try { _fault?.Invoke(ex); }
            catch (Exception) { /* nothing left to report it to */ }
        }
        finally
        {
            lock (_lock)
            {
                _native = 0;
                if (h != 0) Kernel32.CloseHandle(h);
            }
            _exited.TrySetResult();
        }
    }

    /// <summary>Cancels the synchronous I/O the thread is blocked in, if any (CreateFile, a metadata query, a directory read).</summary>
    public void CancelSynchronousIo()
    {
        lock (_lock)
            if (_native != 0) Kernel32.CancelSynchronousIo(_native);
    }

    /// <summary>
    /// Waits until the thread has exited, without a time limit; every 250 ms <paramref name="cancel"/> runs and the
    /// thread's synchronous I/O is cancelled again (a call that started after the previous cancel). Returns false
    /// without waiting when called on the thread itself.
    /// </summary>
    public bool JoinUnbounded(Action? cancel = null)
    {
        if (IsCurrent) return false;
        if (_exited.Task.IsCompleted) return true;
        CancelSynchronousIo(); // a call the thread is blocked in right now (no 250 ms delay before the first cancel)
        while (!_exited.Task.Wait(CancelInterval))
        {
            cancel?.Invoke();
            CancelSynchronousIo();
        }
        return true;
    }

    /// <summary>Waits at most <paramref name="timeout"/> (cancelling as <see cref="JoinUnbounded"/> does); false if still running.</summary>
    public bool Join(TimeSpan timeout, Action? cancel = null)
    {
        if (IsCurrent) return false;
        if (_exited.Task.IsCompleted) return true;
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        CancelSynchronousIo();
        while (!_exited.Task.Wait(CancelInterval))
        {
            if (Environment.TickCount64 >= deadline) return false;
            cancel?.Invoke();
            CancelSynchronousIo();
        }
        return true;
    }
}
