using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskLens.Setup.Core.Interop;

namespace DiskLens.Setup.Core.Processes;

/// <summary>
/// One process: its image path is null when it could not be queried (<see cref="AccessDenied"/> or exited).
/// <see cref="SessionId"/> is the Terminal Services session (<see cref="UnknownSession"/> when not known).
/// </summary>
public readonly record struct ProcessEntry(int Pid, string Name, string? ImagePath, bool AccessDenied, int SessionId = ProcessEntry.UnknownSession)
{
    public const int UnknownSession = -1;
}

public interface IProcessSource
{
    IReadOnlyList<ProcessEntry> Snapshot();
}

/// <summary>Real processes: names from the process list, image paths via <c>QueryFullProcessImageNameW</c>.</summary>
public sealed unsafe class NativeProcessSource : IProcessSource
{
    public IReadOnlyList<ProcessEntry> Snapshot()
    {
        var list = new List<ProcessEntry>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                int pid = p.Id;
                if (pid is 0 or 4) continue; // Idle, System
                string name;
                int session;
                try
                {
                    name = p.ProcessName;
                    session = p.SessionId; // from the process list itself: no OpenProcess needed
                }
                catch (InvalidOperationException) { continue; } // exited
                list.Add(Query(pid, name, session));
            }
        }
        return list;
    }

    public static ProcessEntry Query(int pid, string name, int sessionId = ProcessEntry.UnknownSession)
    {
        nint h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, 0, (uint)pid);
        if (h == 0)
        {
            bool denied = Marshal.GetLastPInvokeError() == Native.ERROR_ACCESS_DENIED;
            return new ProcessEntry(pid, name, null, denied, sessionId);
        }
        try
        {
            char[] buffer = new char[32768];
            uint size = (uint)buffer.Length;
            fixed (char* b = buffer)
            {
                if (!Native.QueryFullProcessImageName(h, 0, b, ref size))
                    return new ProcessEntry(pid, name, null, Marshal.GetLastPInvokeError() == Native.ERROR_ACCESS_DENIED, sessionId);
                return new ProcessEntry(pid, name, new string(b, 0, (int)size), false, sessionId);
            }
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }
}

/// <summary>Decides which processes block an install/uninstall of a directory.</summary>
public static class RunningAppDetector
{
    /// <summary>
    /// Processes whose image lives inside <paramref name="installDir"/> (any exe there, not only DiskLens.exe), plus
    /// processes named DiskLens whose path could not be read because access was denied (for example an elevated copy
    /// of this user's DiskLens): they may be running from the install directory, so they block too. Such an
    /// unreadable process counts only in the caller's own session (<paramref name="currentSessionId"/>): in another
    /// session it belongs to another signed-in user (fast user switching, RDP) whose per-user DiskLens cannot run
    /// from this user's install folder. <paramref name="selfPid"/> (the setup itself) and
    /// <paramref name="ignoredPids"/> (the waiting parent Uninstall.exe) are ignored.
    /// </summary>
    public static IReadOnlyList<ProcessEntry> FindBlocking(IEnumerable<ProcessEntry> processes, string installDir, int selfPid,
        int currentSessionId = ProcessEntry.UnknownSession, IReadOnlyCollection<int>? ignoredPids = null)
    {
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        string prefix = dir + "\\";
        string appName = Path.GetFileNameWithoutExtension(SetupConstants.AppExeName);
        var result = new List<ProcessEntry>();
        foreach (var p in processes)
        {
            if (p.Pid == selfPid || (ignoredPids != null && ignoredPids.Contains(p.Pid))) continue;
            if (p.ImagePath is string path)
            {
                string full;
                try { full = Path.GetFullPath(path); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) result.Add(p);
            }
            else if (p.AccessDenied && IsAppName(p.Name, appName) &&
                     (p.SessionId == ProcessEntry.UnknownSession || currentSessionId == ProcessEntry.UnknownSession || p.SessionId == currentSessionId))
            {
                result.Add(p);
            }
        }
        return result;
    }

    private static bool IsAppName(string name, string appName) =>
        string.Equals(name, appName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, appName + ".exe", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Asks processes to close (WM_CLOSE to their visible top-level windows) and waits for processes to exit.</summary>
public static unsafe class AppCloser
{
    [ThreadStatic] private static HashSet<uint>? _targets;
    [ThreadStatic] private static List<nint>? _found;

    /// <summary>Posts WM_CLOSE to every visible, unowned top-level window of <paramref name="pids"/>; returns how many.</summary>
    public static int RequestClose(IEnumerable<int> pids)
    {
        _targets = [.. pids.Select(p => (uint)p)];
        _found = [];
        try
        {
            Native.EnumWindows(&EnumProc, 0);
            int posted = 0;
            foreach (nint hwnd in _found)
                if (Native.PostMessage(hwnd, Native.WM_CLOSE, 0, 0) != 0) posted++;
            return posted;
        }
        finally
        {
            _targets = null;
            _found = null;
        }
    }

    [UnmanagedCallersOnly]
    private static int EnumProc(nint hwnd, nint lParam)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (_targets!.Contains(pid) && Native.IsWindowVisible(hwnd) != 0 && Native.GetWindow(hwnd, Native.GW_OWNER) == 0)
            _found!.Add(hwnd);
        return 1;
    }

    /// <summary>Waits until process <paramref name="pid"/> has exited (true) or the timeout elapsed (false).</summary>
    public static bool WaitForExit(int pid, int timeoutMs)
    {
        nint h = Native.OpenProcess(Native.SYNCHRONIZE, 0, (uint)pid);
        if (h == 0) return true; // already gone (or not ours to wait for)
        try { return Native.WaitForSingleObject(h, (uint)Math.Max(0, timeoutMs)) == Native.WAIT_OBJECT_0; }
        finally { Native.CloseHandle(h); }
    }

    public static void AllowForeground(int pid) => Native.AllowSetForegroundWindow((uint)pid);
}
