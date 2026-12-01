using System.Globalization;
using DiskLens.Setup.Core.Registry;

namespace DiskLens.Setup.Core.Engine;

/// <summary>The Apps &amp; Features entry (HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\DiskLens).</summary>
public static class UninstallRegistration
{
    public static void Write(IRegistry reg, string installDir, string version, long estimatedBytes, DateTime now)
    {
        string key = SetupConstants.UninstallKeyPath;
        string uninstaller = Path.Combine(installDir, SetupConstants.UninstallExeName);
        int kb = (int)Math.Min(int.MaxValue, (estimatedBytes + 1023) / 1024);
        reg.SetValue(key, RegValue.String("DisplayName", SetupConstants.ProductName));
        reg.SetValue(key, RegValue.String("DisplayVersion", version));
        reg.SetValue(key, RegValue.String("Publisher", SetupConstants.Publisher));
        reg.SetValue(key, RegValue.String("DisplayIcon", Path.Combine(installDir, SetupConstants.AppExeName) + ",0"));
        reg.SetValue(key, RegValue.String("InstallLocation", installDir));
        reg.SetValue(key, RegValue.String("UninstallString", Quote(uninstaller)));
        reg.SetValue(key, RegValue.String("QuietUninstallString", Quote(uninstaller) + " --silent"));
        reg.SetValue(key, RegValue.DWord("EstimatedSize", kb));
        reg.SetValue(key, RegValue.DWord("NoModify", 1));
        reg.SetValue(key, RegValue.DWord("NoRepair", 1));
        reg.SetValue(key, RegValue.String("InstallDate", now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
    }

    /// <summary>InstallLocation of the registered install, or null.</summary>
    public static string? RegisteredLocation(IRegistry reg) => reg.GetString(SetupConstants.UninstallKeyPath, "InstallLocation");

    /// <summary>True when the registered InstallLocation is <paramref name="installDir"/>.</summary>
    public static bool PointsTo(IRegistry reg, string installDir) =>
        RegisteredLocation(reg) is string loc && PathsEqual(loc, installDir);

    public static string Quote(string path) => "\"" + path + "\"";

    public static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

/// <summary>
/// The per-user Explorer verb written by the app itself (DiskLens.App.Services.ShellIntegration). The installer never
/// registers it; the uninstaller removes a target's key only when its command points into the install directory.
/// </summary>
public static class ShellVerbCleanup
{
    /// <summary>The executable of a command line such as <c>"C:\x\DiskLens.exe" "%V"</c>.</summary>
    public static string? ParseCommandExe(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string c = command.TrimStart();
        if (c[0] == '"')
        {
            int end = c.IndexOf('"', 1);
            return end > 1 ? c[1..end] : null;
        }
        int space = c.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? c : c[..space];
    }

    public static bool CommandPointsInto(string? command, string installDir)
    {
        string? exe = ParseCommandExe(command);
        if (exe == null) return false;
        try
        {
            string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(exe));
            string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
            return full.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Deletes our verb keys; returns the removed key paths.</summary>
    public static List<string> RemoveOwned(IRegistry reg, string installDir)
    {
        var removed = new List<string>();
        foreach (string target in SetupConstants.ShellVerbTargets)
        {
            string key = SetupConstants.ShellVerbKeyPath(target);
            string? cmd = reg.GetString(key + "\\command", "");
            if (CommandPointsInto(cmd, installDir))
            {
                reg.DeleteTree(key);
                removed.Add(key);
            }
        }
        return removed;
    }
}
