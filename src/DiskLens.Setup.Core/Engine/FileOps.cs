using System.Security.Cryptography;
using DiskLens.Setup.Core.Logging;

namespace DiskLens.Setup.Core.Engine;

/// <summary>File system helpers: retries for transient locks (antivirus, indexer), reparse-point-safe walks.</summary>
public static class FileOps
{
    public const int DefaultAttempts = 5;
    public const int RetryDelayMs = 200;

    public static string RandomToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

    /// <summary>Runs <paramref name="action"/>, retrying IO/permission errors; rethrows the last one.</summary>
    public static void Retry(Action action, int attempts = DefaultAttempts)
    {
        for (int i = 1; ; i++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < attempts)
            {
                Thread.Sleep(RetryDelayMs * i);
            }
        }
    }

    public static void MoveDirectory(string from, string to) => Retry(() => Directory.Move(from, to));

    /// <summary>Deletes a file (clearing read-only); false when it still exists afterwards.</summary>
    public static bool TryDeleteFile(string path, SetupLog? log, int attempts = DefaultAttempts)
    {
        try
        {
            Retry(() =>
            {
                var info = new FileInfo(path);
                if (!info.Exists && (info.Attributes == (FileAttributes)(-1))) return;
                if ((info.Attributes & FileAttributes.ReadOnly) != 0) info.Attributes &= ~FileAttributes.ReadOnly;
                info.Delete();
            }, attempts);
            return !File.Exists(path) && !IsLinkPresent(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn("Could not delete " + path + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>Recursively deletes a directory we own (reparse points inside are unlinked, never followed).</summary>
    public static bool TryDeleteTree(string dir, SetupLog? log, int attempts = DefaultAttempts)
    {
        if (!Directory.Exists(dir)) return true;
        try
        {
            Retry(() =>
            {
                ClearReadOnly(dir);
                Directory.Delete(dir, recursive: true);
            }, attempts);
            return !Directory.Exists(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn("Could not delete folder " + dir + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Deletes a folder that is ours (an old install, a staging folder) so that it stays recognizable until the very
    /// end: the <see cref="SetupConstants.StagingMarkerName"/> marker is written first and deleted last. A plain
    /// recursive delete keeps going after a locked file and may remove the identifying install-manifest.json, which
    /// left an unrecognizable half-deleted folder behind forever; with the marker the next run removes the rest.
    /// Reparse points inside are unlinked, never followed. False when anything is left.
    /// </summary>
    public static bool TryDeleteOwnedTree(string dir, SetupLog? log, int attempts = DefaultAttempts)
    {
        if (!Directory.Exists(dir)) return true;
        try
        {
            if (IsReparse(dir))
            {
                Directory.Delete(dir);
                return true;
            }
            string marker = Path.Combine(dir, SetupConstants.StagingMarkerName);
            if (!File.Exists(marker)) File.WriteAllBytes(marker, []);
            Retry(() =>
            {
                ClearReadOnly(dir);
                Exception? first = null;
                foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (string.Equals(e.Name, SetupConstants.StagingMarkerName, StringComparison.OrdinalIgnoreCase)) continue;
                    bool reparse = (e.Attributes & FileAttributes.ReparsePoint) != 0;
                    try
                    {
                        if (e is DirectoryInfo d) d.Delete(recursive: !reparse);
                        else e.Delete();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        first ??= ex; // keep going: delete everything that can be deleted
                    }
                }
                if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
                // Only the marker is left.
                File.Delete(marker);
                Directory.Delete(dir, recursive: false);
            }, attempts);
            return !Directory.Exists(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn("Could not delete folder " + dir + " (it keeps its marker and is removed by the next setup run): " + ex.Message);
            return false;
        }
    }

    /// <summary>Deletes empty directories below and including <paramref name="dir"/> (bottom-up); non-empty ones stay.</summary>
    public static void DeleteEmptyDirectories(string dir, bool includeSelf)
    {
        if (!Directory.Exists(dir) || IsReparse(dir)) return;
        foreach (string sub in Directory.EnumerateDirectories(dir))
            if (!IsReparse(sub)) DeleteEmptyDirectories(sub, includeSelf: true);
        if (includeSelf && !Directory.EnumerateFileSystemEntries(dir).Any())
        {
            try { Retry(() => Directory.Delete(dir, recursive: false), 3); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Every file below <paramref name="root"/> as a relative path; reparse points are reported, never entered.</summary>
    public static List<(string Relative, bool IsReparse, bool IsDirectory)> Walk(string root)
    {
        var result = new List<(string, bool, bool)>();
        WalkInto(root, root, result);
        return result;
    }

    private static void WalkInto(string root, string dir, List<(string, bool, bool)> result)
    {
        foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            string rel = Path.GetRelativePath(root, e.FullName);
            bool reparse = (e.Attributes & FileAttributes.ReparsePoint) != 0;
            bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
            result.Add((rel, reparse, isDir));
            if (isDir && !reparse) WalkInto(root, e.FullName, result);
        }
    }

    /// <summary>True when any directory between <paramref name="root"/> (exclusive) and <paramref name="full"/> (exclusive) is a reparse point.</summary>
    public static bool HasReparseAncestor(string root, string full)
    {
        string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string? p = Path.GetDirectoryName(full);
        while (p != null && p.Length > r.Length)
        {
            if (Directory.Exists(p) && IsReparse(p)) return true;
            p = Path.GetDirectoryName(p);
        }
        return false;
    }

    public static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static bool IsEmptyDirectory(string dir) => Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any();

    private static bool IsLinkPresent(string path)
    {
        try { return new FileInfo(path).LinkTarget != null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void ClearReadOnly(string dir)
    {
        foreach (var e in Walk(dir))
        {
            if (e.IsDirectory) continue;
            string full = Path.Combine(dir, e.Relative);
            try
            {
                var a = File.GetAttributes(full);
                if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(full, a & ~FileAttributes.ReadOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// Removes <c>&lt;dir&gt;.new-xxxxxxxx</c> / <c>&lt;dir&gt;.old-xxxxxxxx</c> siblings left by a crashed or partly failed
/// run. Only folders that are recognizably ours are touched (staging marker, install manifest, or empty). When the
/// install directory itself is missing but an <c>.old-</c> copy holds a complete install (manifest and no staging
/// marker), that copy is moved back instead of deleted.
/// </summary>
public static class StaleCleanup
{
    /// <param name="elevated">
    /// The setup runs elevated: these siblings live in a folder the (non-elevated) user can write, so their names and
    /// contents could have been planted to turn an elevated recursive delete into an arbitrary-delete primitive.
    /// Nothing is touched then; the next normal run cleans up.
    /// </param>
    public static void Run(string installDir, SetupLog log, bool elevated = false)
    {
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        string? parent = Path.GetDirectoryName(dir);
        string leaf = Path.GetFileName(dir);
        if (parent == null || !Directory.Exists(parent)) return;
        if (elevated)
        {
            log.Warn("Setup runs elevated: stale .new-/.old- folders next to " + dir + " are left for the next normal run.");
            return;
        }

        var candidates = new List<(string Path, bool IsOld)>();
        foreach (string d in Directory.EnumerateDirectories(parent))
        {
            if (TryParseSibling(leaf, Path.GetFileName(d), out bool isOld)) candidates.Add((d, isOld));
        }
        foreach (var (path, isOld) in candidates.OrderByDescending(c => Directory.GetLastWriteTimeUtc(c.Path)))
        {
            if (FileOps.IsReparse(path)) continue;
            bool hasManifest = InstallManifest.TryRead(path) != null;
            bool hasMarker = File.Exists(Path.Combine(path, SetupConstants.StagingMarkerName));
            bool ours = hasManifest || hasMarker || FileOps.IsEmptyDirectory(path);
            if (!ours)
            {
                log.Warn("Leaving unrecognized folder " + path);
                continue;
            }
            // A marker means "being deleted" (or never finished staging): never recover such a folder as the install.
            if (isOld && hasManifest && !hasMarker && !Directory.Exists(dir))
            {
                try
                {
                    FileOps.MoveDirectory(path, dir);
                    log.Warn("Recovered the previous install from " + path);
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.Error("Could not recover " + path, ex);
                    continue;
                }
            }
            if (FileOps.TryDeleteOwnedTree(path, log, attempts: 2)) log.Info("Removed stale " + path);
        }
    }

    /// <summary>"&lt;leaf&gt;.new-" or "&lt;leaf&gt;.old-" followed by exactly 8 lowercase hex digits.</summary>
    public static bool TryParseSibling(string leaf, string name, out bool isOld)
    {
        isOld = false;
        if (name.Length != leaf.Length + 13 || !name.StartsWith(leaf, StringComparison.OrdinalIgnoreCase)) return false;
        string tail = name[leaf.Length..];
        if (tail.StartsWith(".old-", StringComparison.Ordinal)) isOld = true;
        else if (!tail.StartsWith(".new-", StringComparison.Ordinal)) return false;
        foreach (char c in tail.AsSpan(5)) if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    public static string StagingName(string dir) => dir + ".new-" + FileOps.RandomToken();

    public static string BackupName(string dir) => dir + ".old-" + FileOps.RandomToken();
}
