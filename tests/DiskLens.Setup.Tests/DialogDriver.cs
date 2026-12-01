using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskLens.Setup.Tests;

/// <summary>
/// Drives the setup's TaskDialog from outside, like a user: finds the dialog window of a process, reads its buttons
/// (TaskDialog command buttons are real Button child windows) and clicks them with TDM_CLICK_BUTTON.
/// </summary>
internal static unsafe partial class DialogDriver
{
    private const uint WM_USER = 0x0400;
    private const uint TDM_CLICK_BUTTON = WM_USER + 102;

    public sealed record Button(nint Hwnd, string Text, bool Enabled);

    /// <summary>The visible top-level dialog (#32770) with <paramref name="title"/> of a process accepted by <paramref name="pidFilter"/>.</summary>
    public static nint WaitForDialog(Func<int, bool> pidFilter, string title, TimeSpan timeout, Process? watched = null)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            foreach (nint hwnd in TopLevelWindows())
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (IsWindowVisible(hwnd) != 0 && ClassName(hwnd) == "#32770" && WindowText(hwnd) == title && pidFilter((int)pid)) return hwnd;
            }
            if (watched is { HasExited: true }) throw new InvalidOperationException("The process exited with " + watched.ExitCode + " before showing '" + title + "'.");
            Thread.Sleep(100);
        }
        throw new TimeoutException("No dialog '" + title + "' after " + timeout.TotalSeconds + " s.");
    }

    public static IReadOnlyList<Button> Buttons(nint dialog) =>
        [.. ChildWindows(dialog).Where(h => ClassName(h) == "Button" && IsWindowVisible(h) != 0).Select(h => new Button(h, WindowText(h), IsWindowEnabled(h) != 0))];

    public static string[] ButtonTexts(nint dialog) => [.. Buttons(dialog).Select(b => b.Text)];

    /// <summary>Waits until the dialog shows a button with each of <paramref name="texts"/> (a page change).</summary>
    public static void WaitForButtons(nint dialog, TimeSpan timeout, params string[] texts)
    {
        var sw = Stopwatch.StartNew();
        string[] seen = [];
        while (sw.Elapsed < timeout)
        {
            seen = ButtonTexts(dialog);
            if (texts.All(t => seen.Contains(t))) return;
            Thread.Sleep(100);
        }
        throw new TimeoutException("Buttons [" + string.Join(", ", texts) + "] not shown; the dialog has [" + string.Join(", ", seen) + "].");
    }

    public static void Click(nint dialog, int buttonId) => PostMessageW(dialog, TDM_CLICK_BUTTON, (nuint)buttonId, 0);

    private static List<nint> TopLevelWindows()
    {
        var list = new List<nint>();
        var h = GCHandle.Alloc(list);
        try { EnumWindows(&Collect, GCHandle.ToIntPtr(h)); }
        finally { h.Free(); }
        return list;
    }

    private static List<nint> ChildWindows(nint parent)
    {
        var list = new List<nint>();
        var h = GCHandle.Alloc(list);
        try { EnumChildWindows(parent, &Collect, GCHandle.ToIntPtr(h)); }
        finally { h.Free(); }
        return list;
    }

    [UnmanagedCallersOnly]
    private static int Collect(nint hwnd, nint state)
    {
        ((List<nint>)GCHandle.FromIntPtr(state).Target!).Add(hwnd);
        return 1;
    }

    private static string WindowText(nint hwnd)
    {
        char* buf = stackalloc char[512];
        int n = GetWindowTextW(hwnd, buf, 512);
        return new string(buf, 0, Math.Max(0, n));
    }

    private static string ClassName(nint hwnd)
    {
        char* buf = stackalloc char[256];
        int n = GetClassNameW(hwnd, buf, 256);
        return new string(buf, 0, Math.Max(0, n));
    }

    [LibraryImport("user32.dll")]
    private static partial int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial int EnumChildWindows(nint parent, delegate* unmanaged<nint, nint, int> callback, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowTextW(nint hwnd, char* text, int max);

    [LibraryImport("user32.dll")]
    private static partial int GetClassNameW(nint hwnd, char* text, int max);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowEnabled(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);
}

/// <summary>Lists the modules a running process has mapped from a folder (DLL-planting checks).</summary>
internal static class ModuleProbe
{
    public static HashSet<string> MappedFrom(Process p, string folder, HashSet<string>? into = null)
    {
        into ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + "\\";
        try
        {
            p.Refresh();
            foreach (ProcessModule m in p.Modules)
                if (m.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) into.Add(m.FileName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // exited or not fully started: the next sample counts
        }
        return into;
    }

    public static string Describe(IEnumerable<string> modules) => string.Join(", ", modules.Select(Path.GetFileName));
}

internal static class TextFiles
{
    public static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs, Encoding.UTF8);
        return r.ReadToEnd();
    }
}
