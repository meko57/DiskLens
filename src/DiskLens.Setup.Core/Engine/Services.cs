using DiskLens.Setup.Core.Interop;
using DiskLens.Setup.Core.Locations;
using DiskLens.Setup.Core.Logging;
using DiskLens.Setup.Core.Processes;
using DiskLens.Setup.Core.Shell;

namespace DiskLens.Setup.Core.Engine;

public interface IDiskSpace
{
    /// <summary>Bytes available to the caller on the volume of <paramref name="path"/> (or its nearest existing parent).</summary>
    long GetAvailableBytes(string path);
}

public sealed class NativeDiskSpace : IDiskSpace
{
    public long GetAvailableBytes(string path)
    {
        string? p = Path.GetFullPath(path);
        while (p != null && !Directory.Exists(p)) p = Path.GetDirectoryName(p);
        if (p == null) return long.MaxValue; // unknown volume: let the copy itself fail
        if (!Native.GetDiskFreeSpaceEx(p.EndsWith('\\') ? p : p + "\\", out ulong free, out _, out _)) return long.MaxValue;
        return free > long.MaxValue ? long.MaxValue : (long)free;
    }
}

/// <summary>Test hooks (failure injection); null in production.</summary>
public sealed class SetupHooks
{
    /// <summary>Called after each extracted file (relative path); throwing aborts the install.</summary>
    public Action<string>? AfterFileExtracted { get; init; }

    /// <summary>Called right before the install directory swap.</summary>
    public Action? BeforeSwap { get; init; }

    /// <summary>Called after the registry was written (before the shortcuts).</summary>
    public Action? AfterRegistry { get; init; }
}

/// <summary>Everything the engines need, injectable for tests.</summary>
public sealed class SetupContext
{
    public SetupContext(SetupEnvironment env, SetupLog log)
    {
        Env = env;
        Log = log;
    }

    public SetupEnvironment Env { get; }
    public SetupLog Log { get; }
    public IShortcutService Shortcuts { get; init; } = new ShellLinkShortcutService();
    public IProcessSource Processes { get; init; } = new NativeProcessSource();
    public IDiskSpace DiskSpace { get; init; } = new NativeDiskSpace();
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
    public SetupHooks? Hooks { get; init; }
    public int SelfPid { get; init; } = Environment.ProcessId;

    /// <summary>Our Terminal Services session (unreadable processes of other sessions never block).</summary>
    public int SessionId { get; init; } = CurrentSessionId();

    /// <summary>
    /// Processes that never block: the Uninstall.exe in the install folder that started this relocated copy and waits
    /// for its exit code.
    /// </summary>
    public IReadOnlyCollection<int> IgnoredPids { get; init; } = [];

    /// <summary>
    /// The process token is elevated (and this is not a <c>--test-root</c> run): the known folders and HKCU then belong
    /// to the elevating account, so the UI warns, stale-folder cleanup is skipped and the app is not started from here.
    /// </summary>
    public bool IsElevated { get; init; }

    /// <summary>Processes running from <paramref name="dir"/> (empty when the directory does not exist).</summary>
    public IReadOnlyList<ProcessEntry> FindBlockingProcesses(string dir) =>
        Directory.Exists(dir) ? RunningAppDetector.FindBlocking(Processes.Snapshot(), dir, SelfPid, SessionId, IgnoredPids) : [];

    private static int CurrentSessionId()
    {
        using var p = System.Diagnostics.Process.GetCurrentProcess();
        return p.SessionId;
    }
}

/// <summary>Progress shared between the worker thread and the UI timer (lock-free).</summary>
public sealed class SetupProgress
{
    private int _permille;
    private volatile bool _canCancel = true;

    /// <summary>0..1000.</summary>
    public int Permille => Volatile.Read(ref _permille);

    /// <summary>False once the install passed its point of no return (the swap).</summary>
    public bool CanCancel
    {
        get => _canCancel;
        set => _canCancel = value;
    }

    public void Report(double fraction)
    {
        int v = (int)Math.Clamp(fraction * 1000, 0, 1000);
        int cur;
        do
        {
            cur = Volatile.Read(ref _permille);
            if (v <= cur) return; // monotonic
        } while (Interlocked.CompareExchange(ref _permille, v, cur) != cur);
    }

    /// <summary>Reports <paramref name="part"/> of the [<paramref name="from"/>, <paramref name="to"/>] span.</summary>
    public void Report(double from, double to, double part) => Report(from + (to - from) * Math.Clamp(part, 0, 1));
}

/// <summary>Named mutex that keeps two setup/uninstall instances from running at once.</summary>
public sealed class SetupMutex : IDisposable
{
    private readonly Mutex _mutex;

    private SetupMutex(Mutex m) => _mutex = m;

    public static SetupMutex? TryAcquire(string name, int timeoutMs = 0)
    {
        var m = new Mutex(false, name, out _);
        try
        {
            if (!m.WaitOne(timeoutMs))
            {
                m.Dispose();
                return null;
            }
        }
        catch (AbandonedMutexException)
        {
            // the previous owner died: we own it now
        }
        return new SetupMutex(m);
    }

    public void Dispose()
    {
        try { _mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        _mutex.Dispose();
    }
}
