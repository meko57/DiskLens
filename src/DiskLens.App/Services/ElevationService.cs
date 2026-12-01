using System.ComponentModel;
using System.Diagnostics;
using DiskLens.App.Startup;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Services;

/// <summary>Restarts DiskLens elevated ("runas") with the current path, keeping argv quoting correct.</summary>
internal static class ElevationService
{
    public const int ErrorCancelled = 1223;

    public static bool IsElevated => Privileges.IsElevated;

    /// <summary>
    /// Builds the start info: flags first (<c>--restarted</c> plus the session overrides), the path last, through
    /// <see cref="ProcessStartInfo.ArgumentList"/> so <c>C:\</c> and <c>D:\a b\</c> survive CommandLineToArgvW.
    /// </summary>
    public static ProcessStartInfo BuildStartInfo(string exePath, CommandLineOptions session, string? path, bool elevate = true)
    {
        var o = session with { Restarted = true, NewWindow = false, Path = path, TraceTimingFile = null, ExitWhenDone = false, InjectFault = null, EchoArgsFile = null, ScreenshotFile = null, ExpandLevel = null };
        var psi = new ProcessStartInfo(exePath) { UseShellExecute = true };
        if (elevate) psi.Verb = "runas";
        foreach (string a in CommandLine.ToArgumentList(o)) psi.ArgumentList.Add(a);
        return psi;
    }

    public enum RestartResult { Started, Cancelled, Failed }

    /// <summary>
    /// The path to hand to the elevated instance. SUBST drives and mapped network drives are DOS-device mappings of
    /// this (non-elevated) logon session: the elevated token belongs to another logon session and does not see them,
    /// so <c>S:\x</c> would not be found there. The path is resolved to its final form here, where the mapping is
    /// visible (<c>S:\x</c> → <c>C:\Data\x</c>; a mapped share → <c>\\server\share\x</c>). A path that cannot be opened
    /// is passed on unchanged (the elevated instance reports it).
    /// </summary>
    /// <param name="resolve">Test seam: the final-path resolver (default <see cref="PathNormalizer.ResolveFinalPath"/>).</param>
    internal static string? PathForElevatedInstance(string? path, Func<string, string>? resolve = null)
    {
        // UNC paths are no session mapping (and resolving them would be network I/O on the UI thread).
        if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return path;
        try
        {
            string final = (resolve ?? PathNormalizer.ResolveFinalPath)(path);
            return string.IsNullOrEmpty(final) ? path : final;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    /// <summary>
    /// Starts the elevated instance. The single-instance pipe is released first so the new process can become the
    /// primary; it is re-acquired when the user cancels UAC (error 1223) or the start fails.
    /// </summary>
    public static RestartResult RestartElevated(CommandLineOptions session, string? path, SingleInstance? singleInstance, out string? error)
    {
        error = null;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) { error = "ProcessPath"; return RestartResult.Failed; }
        var psi = BuildStartInfo(exe, session, PathForElevatedInstance(path));
        singleInstance?.Release();
        try
        {
            using var p = Process.Start(psi);
            return RestartResult.Started;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            singleInstance?.TryReacquire();
            return RestartResult.Cancelled;
        }
        catch (Win32Exception ex)
        {
            singleInstance?.TryReacquire();
            error = ex.Message;
            return RestartResult.Failed;
        }
    }
}
