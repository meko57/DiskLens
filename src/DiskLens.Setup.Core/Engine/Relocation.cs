using System.Diagnostics;

namespace DiskLens.Setup.Core.Engine;

/// <summary>
/// Uninstall.exe cannot delete itself while it runs from the install folder, so it copies itself to
/// <c>%TEMP%\DiskLensUninstall-xxxxxxxx\Uninstall.exe</c> (a fresh private folder, not %TEMP% itself, so no planted DLL
/// sits next to it), starts that copy with <c>--uninstall --target &lt;dir&gt; --parent-pid &lt;pid&gt;</c>, waits for it
/// and exits with its exit code (so a scripted <c>Uninstall.exe /S</c> returns only when the work is done, with the
/// real result). The copy does all the work; the parent's running image cannot be deleted but can be renamed, so the
/// copy moves it into its own folder, which it removes at the end with a hidden, delayed <c>cmd.exe</c>.
/// </summary>
public static class UninstallRelocation
{
    public static string CreateCopy(string selfPath, string tempDir)
    {
        Directory.CreateDirectory(tempDir);
        string dir = Path.Combine(tempDir, SetupConstants.RelocationDirPrefix + FileOps.RandomToken());
        Directory.CreateDirectory(dir);
        string copy = Path.Combine(dir, SetupConstants.UninstallExeName);
        File.Copy(selfPath, copy, overwrite: false);
        return copy;
    }

    public static bool IsRelocationDirName(string name)
    {
        string prefix = SetupConstants.RelocationDirPrefix;
        if (name.Length != prefix.Length + 8 || !name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        foreach (char c in name.AsSpan(prefix.Length)) if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    /// <summary>True when <paramref name="selfPath"/> is <c>&lt;tempDir&gt;\DiskLensUninstall-xxxxxxxx\&lt;exe&gt;</c>.</summary>
    public static bool IsRelocatedCopy(string selfPath, string tempDir)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(selfPath));
        string? parent = dir == null ? null : Path.GetDirectoryName(dir);
        return dir != null && parent != null && IsRelocationDirName(Path.GetFileName(dir)) && UninstallRegistration.PathsEqual(parent, tempDir);
    }

    /// <summary>
    /// <c>cmd.exe /d /q /c ""&lt;sys&gt;\PING.EXE" -n 3 127.0.0.1 &gt;nul &amp; rd /s /q "DiskLensUninstall-xxxxxxxx" &amp; ...</c>
    /// run hidden with the working directory set to the temp folder: the only path on the command line is our own
    /// fixed-format folder name (no user-controlled characters reach cmd), and PING/cmd come from System32 by full path.
    /// </summary>
    public static ProcessStartInfo BuildSelfDelete(string relocationDir, string systemDir)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(relocationDir));
        if (!IsRelocationDirName(name)) throw new ArgumentException("Not a relocation folder: " + relocationDir, nameof(relocationDir));
        if (systemDir.AsSpan().IndexOfAny("\"%^&|<>!") >= 0) throw new ArgumentException("Unexpected characters in the system folder.", nameof(systemDir));
        string parent = Path.GetDirectoryName(Path.GetFullPath(relocationDir))!;
        string ping = "\"" + Path.Combine(systemDir, "PING.EXE") + "\" -n 3 127.0.0.1 >nul";
        string rd = "rd /s /q \"" + name + "\"";
        // Second attempt a little later in case the process had not exited yet.
        string script = ping + " & " + rd + " & if exist \"" + name + "\" (" + ping + " & " + rd + ")";
        return new ProcessStartInfo
        {
            FileName = Path.Combine(systemDir, "cmd.exe"),
            Arguments = "/d /q /c \"" + script + "\"",
            WorkingDirectory = parent,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
    }
}
