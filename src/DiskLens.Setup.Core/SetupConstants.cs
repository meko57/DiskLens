namespace DiskLens.Setup.Core;

/// <summary>Names shared by the installer, the uninstaller, the packer and the tests.</summary>
public static class SetupConstants
{
    public const string ProductName = "DiskLens";
    public const string Publisher = "DiskLens";

    /// <summary>The application executable (AssemblyName of DiskLens.App).</summary>
    public const string AppExeName = "DiskLens.exe";

    /// <summary>The uninstaller written into the install directory (the setup exe without its payload overlay).</summary>
    public const string UninstallExeName = "Uninstall.exe";

    /// <summary>Written into the install directory; lists every file the installer owns.</summary>
    public const string InstallManifestName = "install-manifest.json";

    /// <summary>First entry of the payload tar.</summary>
    public const string PayloadManifestName = "manifest.json";

    /// <summary>
    /// Marker of a folder that is ours and disposable: a staging directory (removed just before the swap), or an old
    /// install / staging folder being deleted (written first, deleted last, so a half-deleted folder is still
    /// recognized and removed on the next run).
    /// </summary>
    public const string StagingMarkerName = ".disklens-staging";

    /// <summary>
    /// Left by the uninstaller in an install folder it had to keep because of unknown (user) files: the next setup run
    /// recognizes the folder as DiskLens's former install folder and installs into it, keeping those files.
    /// </summary>
    public const string FormerInstallMarkerName = ".disklens-former-install";

    public const string ShortcutName = "DiskLens.lnk";
    public const string InstallFolderName = "DiskLens";

    /// <summary>HKCU-relative Apps &amp; Features key.</summary>
    public const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DiskLens";

    // Explorer verb (kept in sync with DiskLens.App.Services.ShellIntegration; a parity test checks it).
    public const string ShellVerbName = "DiskLens";
    public const string ShellClassesPath = @"Software\Classes";
    public static readonly IReadOnlyList<string> ShellVerbTargets = ["Directory", @"Directory\Background", "Drive"];

    public static string ShellVerbKeyPath(string target) => ShellClassesPath + "\\" + target + "\\shell\\" + ShellVerbName;

    public const string SettingsFolderName = "DiskLens";
    public const string DefaultLogFileName = "DiskLensSetup.log";

    /// <summary>Prefix of the temp folder the uninstaller relocates itself into.</summary>
    public const string RelocationDirPrefix = "DiskLensUninstall-";

    public const string MutexBaseName = @"Local\DiskLensSetup";
}
