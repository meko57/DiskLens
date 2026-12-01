using System.Globalization;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Registry;
using DiskLens.Setup.Core.Text;

namespace DiskLens.Setup.Core.Engine;

public enum InstallKind
{
    Fresh,
    Upgrade,
    Reinstall,
    Downgrade,
}

/// <summary>What the installer is about to do (shown on the confirm page).</summary>
/// <param name="RequiredBytes">Free space the install needs on the target volume (files + uninstaller + margin), the same figure the free-space check uses.</param>
public sealed record InstallPlan(
    TargetDirInfo Target,
    ValidatedManifest Manifest,
    InstallKind Kind,
    string? ExistingVersion,
    long RequiredBytes,
    bool DesktopShortcutDefault)
{
    public string TargetDir => Target.FullPath;
    public string Version => Manifest.Version;
}

public sealed record InstallResult(string InstallDir, string Version, string? PreviousVersion, bool OldFolderLeftBehind);

/// <summary>
/// Transactional per-user install / upgrade:
/// verify payload → validate target → clean stale siblings → free-space check → extract into
/// <c>&lt;dir&gt;.new-xxxxxxxx</c> (every hash checked) → Uninstall.exe + carried-over user files + install-manifest.json →
/// re-validate the target → [point of no return] → rename the old dir to <c>.old-</c>, staging to <c>&lt;dir&gt;</c> →
/// registry → shortcuts → carry over user files that appeared meanwhile → delete the old dir. Any failure or cancel
/// before the end restores the previous state exactly.
/// </summary>
public sealed class InstallEngine
{
    /// <summary>Extra free space required on top of the files (temp copies, NTFS overhead).</summary>
    public const long SpaceMargin = 32L * 1024 * 1024;

    private readonly SetupContext _ctx;

    public InstallEngine(SetupContext ctx) => _ctx = ctx;

    /// <summary>Free space needed for <paramref name="manifest"/> (shown on the confirm page and checked before extracting).</summary>
    public static long RequiredBytes(ValidatedManifest manifest, SetupPackage package) => manifest.TotalSize + package.StubLength + SpaceMargin;

    /// <summary>The install directory to use when none was given: the registered one if valid, else the default.</summary>
    public string ResolveDefaultTarget()
    {
        string? registered = UninstallRegistration.RegisteredLocation(_ctx.Env.Registry);
        if (registered != null)
        {
            try
            {
                var info = TargetDirValidator.Validate(registered, _ctx.Env);
                if (info.State == TargetDirState.ExistingInstall) return info.FullPath;
            }
            catch (SetupException ex)
            {
                _ctx.Log.Warn("Ignoring registered InstallLocation " + registered + ": " + ex.Message);
            }
        }
        return _ctx.Env.DefaultInstallDir;
    }

    public InstallPlan Plan(SetupPackage package, ValidatedManifest manifest, string? requestedDir)
    {
        var target = TargetDirValidator.Validate(requestedDir ?? ResolveDefaultTarget(), _ctx.Env);
        InstallKind kind = InstallKind.Fresh;
        string? existing = target.Existing?.Version;
        if (existing != null)
        {
            int cmp = PayloadManifest.CompareVersions(manifest.Version, existing);
            kind = cmp > 0 ? InstallKind.Upgrade : cmp == 0 ? InstallKind.Reinstall : InstallKind.Downgrade;
        }
        // Upgrade: keep the user's earlier choice. Fresh: yes, unless a foreign DiskLens.lnk is there (it is never overwritten).
        string? registered = UninstallRegistration.RegisteredLocation(_ctx.Env.Registry);
        bool desktop = target.Existing != null
            ? OwnsShortcut(_ctx.Env.DesktopShortcut, target.FullPath)
            : !File.Exists(_ctx.Env.DesktopShortcut) || IsOurShortcut(_ctx.Env.DesktopShortcut, target.FullPath, registered);
        return new InstallPlan(target, manifest, kind, existing, RequiredBytes(manifest, package), desktop);
    }

    public InstallResult Install(SetupPackage package, InstallPlan plan, bool desktopShortcut, bool allowDowngrade,
        SetupProgress? progress = null, CancellationToken ct = default)
    {
        progress ??= new SetupProgress();
        var log = _ctx.Log;
        var undo = new List<(string What, Action Action)>();
        log.Info("Install " + plan.Version + " -> " + plan.TargetDir + " (" + plan.Kind + ", desktop shortcut: " + desktopShortcut + ")");
        try
        {
            // 1. Payload integrity before anything touches the disk.
            package.VerifyHash(ct);
            progress.Report(0.03);

            // 2. Re-validate the target (it may have changed since the confirm page).
            var target = TargetDirValidator.Validate(plan.TargetDir, _ctx.Env);
            string dir = target.FullPath;
            if (target.Existing != null && !allowDowngrade &&
                PayloadManifest.CompareVersions(plan.Version, target.Existing.Version) < 0)
                throw new SetupException(SetupExitCode.DowngradeRefused, StringId.ErrorDowngrade, [target.Existing.Version]);

            StaleCleanup.Run(dir, log, _ctx.IsElevated);
            target = TargetDirValidator.Validate(dir, _ctx.Env); // cleanup may have recovered a crashed install

            // 3. Free space (the old install stays in place until the swap).
            long need = RequiredBytes(plan.Manifest, package);
            long free = _ctx.DiskSpace.GetAvailableBytes(dir);
            if (free < need)
                throw new SetupException(SetupExitCode.NotEnoughSpace, StringId.ErrorNoSpace, [], sizes: [need, free],
                    detail: "need " + need.ToString(CultureInfo.InvariantCulture) + " bytes, free " + free.ToString(CultureInfo.InvariantCulture));

            // 4. Missing parent folders are created (and removed again on rollback).
            CreateParents(dir, undo);

            // 5. Staging.
            string staging = StaleCleanup.StagingName(dir);
            Directory.CreateDirectory(staging);
            undo.Add(("delete staging " + staging, () => FileOps.TryDeleteOwnedTree(staging, log)));
            File.WriteAllBytes(Path.Combine(staging, SetupConstants.StagingMarkerName), []);
            log.Info("Extracting " + plan.Manifest.FileCount.ToString(CultureInfo.InvariantCulture) + " files into " + staging);
            var manifest = package.Extract(staging,
                (done, total) => progress.Report(0.05, 0.85, total == 0 ? 1 : (double)done / total),
                _ctx.Hooks?.AfterFileExtracted, ct);

            using (var fs = new FileStream(Path.Combine(staging, SetupConstants.UninstallExeName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                package.CopyStubTo(fs);
            progress.Report(0.88);

            var owned = new Ownership(target.Existing);
            var carried = target.HasContent
                ? CarryOverUserFiles(dir, owned, staging, manifest)
                : new Dictionary<string, (long Length, DateTime WriteTime)>(StringComparer.OrdinalIgnoreCase);

            var files = manifest.ByPath.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
            files.Add(SetupConstants.UninstallExeName);
            new InstallManifest
            {
                Version = manifest.Version,
                InstalledAt = _ctx.Now().ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                DesktopShortcut = desktopShortcut,
                Files = files,
            }.Write(staging);
            File.Delete(Path.Combine(staging, SetupConstants.StagingMarkerName));
            progress.Report(0.9);

            // 6. Last chance to cancel; then nothing may run from the old install.
            ct.ThrowIfCancellationRequested();
            progress.CanCancel = false;
            var blocking = _ctx.FindBlockingProcesses(dir);
            if (blocking.Count > 0)
                throw new SetupException(SetupExitCode.AppRunning, StringId.ErrorRunning, [],
                    detail: string.Join(", ", blocking.Select(p => p.Name + "#" + p.Pid.ToString(CultureInfo.InvariantCulture))));
            _ctx.Hooks?.BeforeSwap?.Invoke();

            // 7. The target may have changed while extracting (a folder created or filled by another program): what was
            //    validated must still hold, or nothing is moved aside (and later deleted) without having been inspected.
            var current = TargetDirValidator.Validate(dir, _ctx.Env);
            bool unchanged = current.State == target.State ||
                             (target.State is TargetDirState.Missing or TargetDirState.Empty && current.State is TargetDirState.Missing or TargetDirState.Empty);
            if (!unchanged)
                throw SetupException.InvalidDir(dir, StringId.DirReasonChanged, "state " + target.State + " -> " + current.State);

            // 8. Swap.
            string? old = null;
            if (current.State == TargetDirState.Empty)
            {
                try { Directory.Delete(dir); } // never recursive: content that appeared since the check makes this fail
                catch (IOException ex) when (Directory.Exists(dir) && !FileOps.IsEmptyDirectory(dir))
                {
                    throw SetupException.InvalidDir(dir, StringId.DirReasonChanged, ex.Message);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw FolderInUse(dir, ex);
                }
                undo.Add(("recreate empty " + dir, () => Directory.CreateDirectory(dir)));
            }
            else if (current.HasContent)
            {
                old = StaleCleanup.BackupName(dir);
                // A process whose current directory is inside the folder (a console, a program started from DiskLens)
                // makes this rename fail; the running-app detection cannot see it, so it gets its own message.
                try { FileOps.MoveDirectory(dir, old); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw FolderInUse(dir, ex);
                }
                string oldCopy = old;
                undo.Add(("restore " + dir, () => FileOps.MoveDirectory(oldCopy, dir)));
            }
            FileOps.MoveDirectory(staging, dir);
            undo.Add(("move back to staging", () => FileOps.MoveDirectory(dir, staging)));
            log.Info("Swapped " + staging + " -> " + dir + (old != null ? " (previous install at " + old + ")" : ""));

            // 9. Registry.
            var reg = _ctx.Env.Registry;
            string? previousLocation = UninstallRegistration.RegisteredLocation(reg);
            var regSnapshot = reg.Snapshot(SetupConstants.UninstallKeyPath);
            undo.Add(("restore uninstall key", () => reg.Restore(SetupConstants.UninstallKeyPath, regSnapshot)));
            UninstallRegistration.Write(reg, dir, manifest.Version, manifest.TotalSize + package.StubLength, _ctx.Now());
            _ctx.Hooks?.AfterRegistry?.Invoke();
            progress.Report(0.94);

            // 10. Shortcuts.
            string exe = Path.Combine(dir, SetupConstants.AppExeName);
            CreateShortcut(_ctx.Env.StartMenuShortcut, exe, dir, previousLocation, undo);
            if (desktopShortcut) CreateShortcut(_ctx.Env.DesktopShortcut, exe, dir, previousLocation, undo);
            progress.Report(0.97);

            // 11. Commit: the old install is no longer needed once every user file in it is in the new folder.
            undo.Clear();
            bool leftBehind = false;
            if (old != null)
            {
                if (!CarryOverLateUserFiles(old, dir, owned, carried, manifest))
                {
                    leftBehind = true;
                    KeepAsUserFolder(old, owned);
                }
                else if (!FileOps.TryDeleteOwnedTree(old, log))
                {
                    leftBehind = true;
                    log.Warn("The previous install at " + old + " could not be removed completely; it is marked and removed by the next setup run.");
                }
            }
            progress.Report(1);
            log.Info("Install completed: " + dir + " v" + manifest.Version);
            return new InstallResult(dir, manifest.Version, target.Existing?.Version, leftBehind);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException) log.Warn("Install cancelled; rolling back.");
            else log.Error("Install failed; rolling back.", ex);
            Rollback(undo);
            if (ex is SetupException or OperationCanceledException) throw;
            throw new SetupException(SetupExitCode.Error, StringId.ErrorGeneric, [ex.Message], detail: ex.GetType().Name, inner: ex);
        }
    }

    /// <summary>True when the shortcut exists and targets <c>&lt;dir&gt;\DiskLens.exe</c>.</summary>
    public bool OwnsShortcut(string link, string dir) => IsOurShortcut(link, dir, null);

    /// <summary>
    /// True when <paramref name="link"/> targets DiskLens.exe in <paramref name="dir"/> or in the previously registered
    /// install folder <paramref name="previousDir"/> (an install that moved). Any other DiskLens.lnk is the user's own.
    /// </summary>
    private bool IsOurShortcut(string link, string dir, string? previousDir)
    {
        if (!File.Exists(link)) return false;
        string? target = _ctx.Shortcuts.TryGetTarget(link);
        if (target == null) return false;
        return UninstallRegistration.PathsEqual(target, Path.Combine(dir, SetupConstants.AppExeName)) ||
               (previousDir != null && Path.IsPathFullyQualified(previousDir) &&
                UninstallRegistration.PathsEqual(target, Path.Combine(previousDir, SetupConstants.AppExeName)));
    }

    private void CreateShortcut(string link, string exe, string dir, string? previousDir, List<(string, Action)> undo)
    {
        if (File.Exists(link) && !IsOurShortcut(link, dir, previousDir))
        {
            // The user's own DiskLens.lnk (a portable or dev copy): never overwritten (and so never removed by the uninstaller).
            _ctx.Log.Warn("Kept foreign shortcut " + link + " -> " + (_ctx.Shortcuts.TryGetTarget(link) ?? "?") + "; no shortcut created there.");
            return;
        }
        byte[]? previous = File.Exists(link) ? File.ReadAllBytes(link) : null;
        bool dirExisted = Directory.Exists(Path.GetDirectoryName(link));
        undo.Add(("restore shortcut " + link, () =>
        {
            if (previous != null) File.WriteAllBytes(link, previous);
            else
            {
                FileOps.TryDeleteFile(link, _ctx.Log);
                if (!dirExisted) FileOps.DeleteEmptyDirectories(Path.GetDirectoryName(link)!, includeSelf: true);
            }
        }));
        _ctx.Shortcuts.Create(link, exe, _ctx.Env.AppWorkingDir, exe, 0, "DiskLens");
        _ctx.Log.Info("Shortcut " + link);
    }

    /// <summary>What in an existing (or former) install folder belongs to the installer; everything else is the user's.</summary>
    private sealed class Ownership
    {
        public Ownership(InstallManifest? existing)
        {
            Files.Add(SetupConstants.InstallManifestName);
            Files.Add(SetupConstants.StagingMarkerName);
            Files.Add(SetupConstants.FormerInstallMarkerName);
            foreach (string f in existing?.Files ?? [])
            {
                if (!PathRules.TryNormalize(f, out string n, out _)) continue;
                Files.Add(n);
                for (string? d = Path.GetDirectoryName(n); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d)) Dirs.Add(d);
            }
        }

        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsReplacedByNewVersion(string rel, ValidatedManifest manifest) =>
        manifest.ByPath.ContainsKey(rel) || string.Equals(rel, SetupConstants.UninstallExeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Files in the old install that the old install manifest does not list belong to the user: they are copied into
    /// the staging folder (same relative path) so the swap does not lose them. A payload file wins a name clash.
    /// Returns the copied files with the length and time they had when they were copied.
    /// </summary>
    private Dictionary<string, (long Length, DateTime WriteTime)> CarryOverUserFiles(string dir, Ownership owned, string staging, ValidatedManifest manifest)
    {
        var carried = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rel, isReparse, isDir) in FileOps.Walk(dir))
        {
            if (isReparse)
                throw SetupException.InvalidDir(dir, StringId.DirReasonReparse, "link inside the install folder: " + rel);
            if (owned.Files.Contains(rel)) continue;
            string dest = Path.Combine(staging, rel);
            if (isDir)
            {
                // Our own folders are not carried over (they come back only if the new version or a user file needs them).
                if (!owned.Dirs.Contains(rel)) Directory.CreateDirectory(dest);
                continue;
            }
            if (IsReplacedByNewVersion(rel, manifest))
            {
                _ctx.Log.Warn("User file " + rel + " is replaced by a file of the new version.");
                continue;
            }
            var info = new FileInfo(Path.Combine(dir, rel));
            carried[rel] = (info.Length, info.LastWriteTimeUtc);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(info.FullName, dest, overwrite: false);
            _ctx.Log.Info("Kept user file " + rel);
        }
        return carried;
    }

    /// <summary>
    /// After the swap: user files that appeared (or changed) in the old folder after <see cref="CarryOverUserFiles"/>
    /// are copied into the new install, so deleting the old folder can never lose them. False when one could not be
    /// carried over (the old folder must then be kept).
    /// </summary>
    private bool CarryOverLateUserFiles(string old, string dir, Ownership owned, Dictionary<string, (long Length, DateTime WriteTime)> carried, ValidatedManifest manifest)
    {
        try
        {
            foreach (var (rel, isReparse, isDir) in FileOps.Walk(old))
            {
                if (owned.Files.Contains(rel) || (isDir && !isReparse && owned.Dirs.Contains(rel))) continue;
                if (isReparse)
                {
                    _ctx.Log.Warn("A link appeared in the previous install during setup: " + rel);
                    return false;
                }
                string dest = Path.Combine(dir, rel);
                if (isDir)
                {
                    Directory.CreateDirectory(dest);
                    continue;
                }
                if (IsReplacedByNewVersion(rel, manifest)) continue;
                var info = new FileInfo(Path.Combine(old, rel));
                bool known = carried.TryGetValue(rel, out var was);
                if (known && was.Length == info.Length && was.WriteTime == info.LastWriteTimeUtc) continue;
                if (!known && File.Exists(dest))
                {
                    _ctx.Log.Warn("User file " + rel + " appeared during setup and clashes with " + dest);
                    return false;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(info.FullName, dest, overwrite: known);
                _ctx.Log.Info("Kept user file " + rel + " (added or changed during setup)");
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ctx.Log.Error("Could not carry over the user files added during setup", ex);
            return false;
        }
    }

    /// <summary>
    /// The old folder holds user files that are not in the new install: our own files are removed from it (first the
    /// manifest, so no later run treats it as ours and deletes it) and the rest stays where it is.
    /// </summary>
    private void KeepAsUserFolder(string old, Ownership owned)
    {
        if (!FileOps.TryDeleteFile(InstallManifest.PathIn(old), _ctx.Log))
            _ctx.Log.Error("Could not remove the install manifest from " + old + "; the folder may be deleted by a later run.");
        foreach (string rel in owned.Files)
        {
            string full;
            try { full = PathRules.ResolveInside(old, rel); }
            catch (InvalidDataException) { continue; }
            if (!FileOps.HasReparseAncestor(old, full) && File.Exists(full)) FileOps.TryDeleteFile(full, _ctx.Log, attempts: 2);
        }
        FileOps.DeleteEmptyDirectories(old, includeSelf: true);
        _ctx.Log.Warn("The previous install folder was kept because it contains user files that could not be carried over: " + old);
    }

    private static SetupException FolderInUse(string dir, Exception ex) =>
        new(SetupExitCode.AppRunning, StringId.ErrorFolderInUse, [dir], detail: ex.GetType().Name + ": " + ex.Message, inner: ex);

    private static void CreateParents(string dir, List<(string, Action)> undo)
    {
        var missing = new List<string>();
        for (string? p = Path.GetDirectoryName(dir); p != null && !Directory.Exists(p); p = Path.GetDirectoryName(p)) missing.Add(p);
        if (missing.Count == 0) return;
        Directory.CreateDirectory(missing[0]);
        undo.Add(("remove created parents", () =>
        {
            foreach (string p in missing)
            {
                try { if (FileOps.IsEmptyDirectory(p)) Directory.Delete(p); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }));
    }

    private void Rollback(List<(string What, Action Action)> undo)
    {
        for (int i = undo.Count - 1; i >= 0; i--)
        {
            try
            {
                undo[i].Action();
                _ctx.Log.Info("Rollback: " + undo[i].What);
            }
            catch (Exception ex)
            {
                _ctx.Log.Error("Rollback step failed: " + undo[i].What, ex);
            }
        }
        undo.Clear();
    }
}
