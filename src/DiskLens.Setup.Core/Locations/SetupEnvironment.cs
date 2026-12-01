using System.Security.Cryptography;
using System.Text;
using DiskLens.Setup.Core.Registry;

namespace DiskLens.Setup.Core.Locations;

/// <summary>
/// Every location the installer and uninstaller write to. <see cref="CreateReal"/> uses the user's known folders and
/// HKCU; <see cref="CreateForTestRoot"/> (<c>--test-root</c>, test only) redirects every one of them into one folder
/// and uses a file-backed fake registry, so nothing outside that folder is touched.
/// </summary>
public sealed class SetupEnvironment
{
    private SetupEnvironment() { }

    /// <summary>Default install directory: FOLDERID_UserProgramFiles\DiskLens (normally %LOCALAPPDATA%\Programs\DiskLens).</summary>
    public required string DefaultInstallDir { get; init; }

    /// <summary>FOLDERID_Programs (Start Menu\Programs); the shortcut is <c>DiskLens.lnk</c> directly inside it.</summary>
    public required string StartMenuDir { get; init; }

    public required string DesktopDir { get; init; }

    /// <summary>The app's settings folder (%APPDATA%\DiskLens, see SettingsService.DefaultDirectory).</summary>
    public required string RoamingSettingsDir { get; init; }

    /// <summary>The app's local data folder (%LOCALAPPDATA%\DiskLens: crash reports).</summary>
    public required string LocalSettingsDir { get; init; }

    public required string TempDir { get; init; }

    /// <summary>
    /// Working directory of the shortcuts and of the DiskLens started after setup (the user profile). Never the install
    /// folder: every program DiskLens opens inherits its working directory, and a process whose current directory is
    /// inside the install folder blocks the folder rename of the next upgrade.
    /// </summary>
    public required string AppWorkingDir { get; init; }

    public required string LogFile { get; init; }
    public required IRegistry Registry { get; init; }
    public required string MutexName { get; init; }

    /// <summary>Non-null in <c>--test-root</c> mode.</summary>
    public string? TestRoot { get; init; }

    /// <summary>Folders (and everything below them) that can never be an install target.</summary>
    public required IReadOnlyList<string> ProtectedTrees { get; init; }

    /// <summary>Folders that can never be the install target themselves (their subfolders can).</summary>
    public required IReadOnlyList<string> ProtectedExact { get; init; }

    public string StartMenuShortcut => Path.Combine(StartMenuDir, SetupConstants.ShortcutName);
    public string DesktopShortcut => Path.Combine(DesktopDir, SetupConstants.ShortcutName);

    public static SetupEnvironment CreateReal(string? logOverride = null)
    {
        string local = KnownFolders.Get(KnownFolders.LocalAppData, () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        string roaming = KnownFolders.Get(KnownFolders.RoamingAppData, () => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        string userPrograms = KnownFolders.Get(KnownFolders.UserProgramFiles, () => Path.Combine(local, "Programs"));
        string startMenu = KnownFolders.Get(KnownFolders.Programs, () => Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        string desktop = KnownFolders.Get(KnownFolders.Desktop, () => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        string temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        return new SetupEnvironment
        {
            DefaultInstallDir = Path.Combine(userPrograms, SetupConstants.InstallFolderName),
            StartMenuDir = startMenu,
            DesktopDir = desktop,
            RoamingSettingsDir = Path.Combine(roaming, SetupConstants.SettingsFolderName),
            LocalSettingsDir = Path.Combine(local, SetupConstants.SettingsFolderName),
            TempDir = temp,
            AppWorkingDir = KnownFolders.Get(KnownFolders.Profile, () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            LogFile = logOverride ?? Path.Combine(temp, SetupConstants.DefaultLogFileName),
            Registry = new WindowsRegistry(),
            MutexName = SetupConstants.MutexBaseName,
            ProtectedTrees = Existing(KnownFolders.Windows, KnownFolders.ProgramFiles, KnownFolders.ProgramFilesX86),
            ProtectedExact = [.. Existing(KnownFolders.Profile, KnownFolders.Documents, KnownFolders.Downloads, KnownFolders.ProgramData, KnownFolders.Public),
                local, roaming, userPrograms, startMenu, desktop, temp],
        };
    }

    /// <summary>TEST ONLY: every location below <paramref name="root"/>; registry = <c>&lt;root&gt;\registry.json</c>.</summary>
    public static SetupEnvironment CreateForTestRoot(string root, string? logOverride = null, IRegistry? registry = null)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) throw new ArgumentException("--test-root needs an absolute path.", nameof(root));
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string programs = Path.Combine(root, "Programs");
        string appData = Path.Combine(root, "AppData");
        string startMenu = Path.Combine(root, "StartMenu");
        string desktop = Path.Combine(root, "Desktop");
        string temp = Path.Combine(root, "Temp");
        string log = logOverride ?? Path.Combine(root, "setup.log");
        if (!IsSameOrUnder(Path.GetFullPath(log), root)) throw new ArgumentException("With --test-root the log must be inside the test root.", nameof(logOverride));
        return new SetupEnvironment
        {
            TestRoot = root,
            DefaultInstallDir = Path.Combine(programs, SetupConstants.InstallFolderName),
            StartMenuDir = startMenu,
            DesktopDir = desktop,
            RoamingSettingsDir = Path.Combine(appData, "Roaming", SetupConstants.SettingsFolderName),
            LocalSettingsDir = Path.Combine(appData, "Local", SetupConstants.SettingsFolderName),
            TempDir = temp,
            AppWorkingDir = root,
            LogFile = log,
            Registry = registry ?? new FileRegistry(Path.Combine(root, "registry.json")),
            MutexName = SetupConstants.MutexBaseName + "-test-" + Hash(root),
            ProtectedTrees = Existing(KnownFolders.Windows, KnownFolders.ProgramFiles, KnownFolders.ProgramFilesX86),
            ProtectedExact = [root, programs, appData, Path.Combine(appData, "Roaming"), Path.Combine(appData, "Local"), startMenu, desktop, temp],
        };
    }

    /// <summary>Every path this environment may write to (tests assert they are all inside the test root).</summary>
    public IEnumerable<string> WritableLocations() =>
    [
        DefaultInstallDir, StartMenuDir, DesktopDir, RoamingSettingsDir, LocalSettingsDir, TempDir, LogFile,
        Registry is FileRegistry { FilePath: string f } ? f : "<real HKCU>",
    ];

    public static bool IsSameOrUnder(string path, string root)
    {
        string p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (string.Equals(p, r, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = r.EndsWith('\\') ? r : r + "\\";
        return p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string Hash(string root) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..16];

    private static List<string> Existing(params Guid[] ids)
    {
        var list = new List<string>();
        foreach (var id in ids)
            if (KnownFolders.TryGet(id) is string p) list.Add(p);
        return list;
    }
}
