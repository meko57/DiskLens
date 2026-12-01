using System.Globalization;
using DiskLens.Setup.Core.Locations;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Text;

namespace DiskLens.Setup.Core.Engine;

public sealed record UninstallResult(string InstallDir, bool FolderRemoved, IReadOnlyList<string> UnknownLeftovers, bool SettingsRemoved);

/// <summary>
/// Removes exactly what the installer created: the files listed in install-manifest.json, our shortcuts, our Explorer
/// verb keys and the Apps &amp; Features key, then empty folders. Unknown files are never deleted (the folder stays,
/// marked as a former install folder so the next setup can use it again). Settings (%APPDATA%\DiskLens,
/// %LOCALAPPDATA%\DiskLens) only on request. With <c>--test-root</c> nothing outside the test root is touched.
/// </summary>
public sealed class UninstallEngine
{
    private readonly SetupContext _ctx;

    public UninstallEngine(SetupContext ctx) => _ctx = ctx;

    /// <summary>
    /// Folder (on any volume) that the running <c>Uninstall.exe</c> of the install is moved into at the end, when it
    /// cannot be deleted because it is the waiting parent of this relocated copy. Null: it is simply deleted.
    /// </summary>
    public string? RunningUninstallerParkDir { get; init; }

    /// <summary>Validates that <paramref name="dir"/> is a DiskLens install and returns its manifest.</summary>
    public InstallManifest Inspect(string dir)
    {
        if (!Path.IsPathFullyQualified(dir)) throw new SetupException(SetupExitCode.NotInstalled, StringId.ErrorNotInstalled, [], detail: "not a full path: " + dir);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (_ctx.Env.TestRoot is string root && !SetupEnvironment.IsSameOrUnder(full, root))
            throw new SetupException(SetupExitCode.NotInstalled, StringId.ErrorNotInstalled, [], detail: full + " is outside the test root " + root);
        if (full.Length <= 3 || FileOps.IsReparse(full))
            throw new SetupException(SetupExitCode.NotInstalled, StringId.ErrorNotInstalled, [], detail: "refusing " + full);
        return InstallManifest.TryRead(full)
               ?? throw new SetupException(SetupExitCode.NotInstalled, StringId.ErrorNotInstalled, [], detail: "no install manifest in " + full);
    }

    /// <summary>Install directory of the registered install (validated), or null.</summary>
    public string? FindRegisteredInstall()
    {
        string? loc = UninstallRegistration.RegisteredLocation(_ctx.Env.Registry);
        if (loc == null || !Path.IsPathFullyQualified(loc)) return null;
        if (_ctx.Env.TestRoot is string root && !SetupEnvironment.IsSameOrUnder(loc, root)) return null;
        return InstallManifest.TryRead(loc) != null ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(loc)) : null;
    }

    public UninstallResult Uninstall(string installDir, bool removeSettings, SetupProgress? progress = null, CancellationToken ct = default)
    {
        progress ??= new SetupProgress();
        var log = _ctx.Log;
        var manifest = Inspect(installDir);
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        log.Info("Uninstall " + manifest.Version + " from " + dir + " (remove settings: " + (removeSettings ? "yes" : "no") + ")");

        var blocking = _ctx.FindBlockingProcesses(dir);
        if (blocking.Count > 0)
            throw new SetupException(SetupExitCode.AppRunning, StringId.ErrorRunning, [],
                detail: string.Join(", ", blocking.Select(p => p.Name + "#" + p.Pid.ToString(CultureInfo.InvariantCulture))));
        ct.ThrowIfCancellationRequested();
        progress.CanCancel = false;
        StaleCleanup.Run(dir, log, _ctx.IsElevated);
        progress.Report(0.05);

        // 1. Our files except the uninstaller (kept until everything else is gone, so a failed run can be repeated).
        var owned = new List<string>();
        foreach (string f in manifest.Files)
        {
            if (!PathRules.TryNormalize(f, out string rel, out string? err)) { log.Warn("Skipping invalid manifest entry '" + f + "': " + err); continue; }
            if (string.Equals(rel, SetupConstants.UninstallExeName, StringComparison.OrdinalIgnoreCase)) continue;
            owned.Add(rel);
        }
        var failed = new List<string>();
        for (int i = 0; i < owned.Count; i++)
        {
            string full = PathRules.ResolveInside(dir, owned[i]);
            if (FileOps.HasReparseAncestor(dir, full)) { log.Warn("Skipping " + owned[i] + " (behind a link)"); continue; }
            if ((File.Exists(full) || FileOps.IsReparse(full)) && !FileOps.TryDeleteFile(full, log)) failed.Add(owned[i]);
            progress.Report(0.05, 0.8, (i + 1) / (double)owned.Count);
        }
        if (failed.Count > 0)
        {
            log.Error(failed.Count.ToString(CultureInfo.InvariantCulture) + " file(s) could not be deleted: " + string.Join(", ", failed.Take(10)));
            throw new SetupException(SetupExitCode.Error, StringId.ErrorPartialUninstall, []);
        }

        // 2. Shortcuts, Explorer verb, Apps & Features entry (only ours).
        string exe = Path.Combine(dir, SetupConstants.AppExeName);
        foreach (string link in new[] { _ctx.Env.StartMenuShortcut, _ctx.Env.DesktopShortcut })
        {
            if (!File.Exists(link)) continue;
            string? target = _ctx.Shortcuts.TryGetTarget(link);
            if (target != null && UninstallRegistration.PathsEqual(target, exe))
            {
                FileOps.TryDeleteFile(link, log);
                log.Info("Removed shortcut " + link);
            }
            else log.Info("Kept foreign shortcut " + link + " -> " + (target ?? "?"));
        }
        foreach (string key in ShellVerbCleanup.RemoveOwned(_ctx.Env.Registry, dir)) log.Info("Removed Explorer verb " + key);
        if (UninstallRegistration.PointsTo(_ctx.Env.Registry, dir))
        {
            _ctx.Env.Registry.DeleteTree(SetupConstants.UninstallKeyPath);
            log.Info("Removed " + SetupConstants.UninstallKeyPath);
        }
        else log.Info("Uninstall key does not point to " + dir + "; left alone.");
        progress.Report(0.88);

        // 3. The uninstaller and the manifest, then empty folders.
        RemoveUninstaller(dir);
        FileOps.TryDeleteFile(InstallManifest.PathIn(dir), log);
        FileOps.DeleteEmptyDirectories(dir, includeSelf: true);
        var leftovers = Directory.Exists(dir)
            ? FileOps.Walk(dir).Where(e => (!e.IsDirectory || e.IsReparse) && !IsMarker(e.Relative)).Select(e => e.Relative).ToList()
            : [];
        bool removed = !Directory.Exists(dir);
        if (!removed && leftovers.Count > 0)
        {
            log.Warn("Install folder kept (" + leftovers.Count.ToString(CultureInfo.InvariantCulture) + " unknown item(s)): " + string.Join(", ", leftovers.Take(10)));
            MarkFormerInstall(dir);
        }
        else if (!removed)
        {
            log.Warn("The empty install folder could not be removed (another program may be using it): " + dir);
        }
        progress.Report(0.93);

        // 4. Settings, only on request, and never a folder that overlaps the install (its unknown files stay).
        bool settingsRemoved = false;
        if (removeSettings)
        {
            settingsRemoved = true;
            foreach (string s in new[] { _ctx.Env.RoamingSettingsDir, _ctx.Env.LocalSettingsDir })
            {
                if (!Directory.Exists(s)) continue;
                if (SetupEnvironment.IsSameOrUnder(s, dir) || SetupEnvironment.IsSameOrUnder(dir, s))
                {
                    log.Warn("Settings folder " + s + " overlaps the install folder " + dir + "; left alone.");
                    settingsRemoved = false;
                    continue;
                }
                if (FileOps.IsReparse(s)) { Directory.Delete(s); continue; } // unlink, never follow
                if (FileOps.TryDeleteTree(s, log)) log.Info("Removed settings " + s);
                else settingsRemoved = false;
            }
        }
        progress.Report(1);
        log.Info("Uninstall completed" + (removed ? "" : " (folder kept)"));
        return new UninstallResult(dir, removed, leftovers, settingsRemoved);
    }

    private static bool IsMarker(string rel) =>
        string.Equals(rel, SetupConstants.FormerInstallMarkerName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(rel, SetupConstants.StagingMarkerName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Deletes <c>&lt;dir&gt;\Uninstall.exe</c>. When it is running (the parent of this relocated copy waits for our exit
    /// code) it cannot be deleted, but it can be renamed: it is moved into <see cref="RunningUninstallerParkDir"/>
    /// (removed with that folder after both processes exited) or, on another volume, into a marked
    /// <c>&lt;dir&gt;.old-xxxxxxxx</c> sibling that the next setup run removes.
    /// </summary>
    private void RemoveUninstaller(string dir)
    {
        var log = _ctx.Log;
        string uninstaller = Path.Combine(dir, SetupConstants.UninstallExeName);
        if (!File.Exists(uninstaller)) return;
        if (RunningUninstallerParkDir == null)
        {
            FileOps.TryDeleteFile(uninstaller, log);
            return;
        }
        if (FileOps.TryDeleteFile(uninstaller, null, attempts: 1)) return; // not running after all
        if (TryMove(uninstaller, Path.Combine(RunningUninstallerParkDir, "parent-" + FileOps.RandomToken() + "-" + SetupConstants.UninstallExeName)))
        {
            log.Info("Moved the running " + SetupConstants.UninstallExeName + " to " + RunningUninstallerParkDir);
            return;
        }
        string sibling = StaleCleanup.BackupName(dir);
        try
        {
            Directory.CreateDirectory(sibling);
            File.WriteAllBytes(Path.Combine(sibling, SetupConstants.StagingMarkerName), []);
            if (TryMove(uninstaller, Path.Combine(sibling, SetupConstants.UninstallExeName)))
            {
                log.Warn("Moved the running " + SetupConstants.UninstallExeName + " to " + sibling + "; it is removed by the next setup run.");
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn("Could not create " + sibling + ": " + ex.Message);
        }
        FileOps.TryDeleteOwnedTree(sibling, null, attempts: 1);
        log.Warn("Could not move the running " + SetupConstants.UninstallExeName + " out of " + dir);
    }

    /// <summary>Renames a (possibly running) file; false when the source is still there (a move to another volume copies).</summary>
    private static bool TryMove(string from, string to)
    {
        try
        {
            if (!string.Equals(Path.GetPathRoot(Path.GetFullPath(from)), Path.GetPathRoot(Path.GetFullPath(to)), StringComparison.OrdinalIgnoreCase)) return false;
            File.Move(from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        if (!File.Exists(from)) return true;
        FileOps.TryDeleteFile(to, null, attempts: 1); // a copy was made but the source stayed
        return false;
    }

    private void MarkFormerInstall(string dir)
    {
        string marker = Path.Combine(dir, SetupConstants.FormerInstallMarkerName);
        try
        {
            File.WriteAllText(marker, SetupConstants.ProductName + " former install folder (kept because of user files)\r\n");
            File.SetAttributes(marker, FileAttributes.Hidden);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ctx.Log.Warn("Could not mark " + dir + " as a former install folder: " + ex.Message);
        }
    }
}
