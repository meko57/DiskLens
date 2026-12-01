using DiskLens.Setup.Core.Locations;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Text;

namespace DiskLens.Setup.Core.Engine;

public enum TargetDirState
{
    /// <summary>The directory does not exist yet.</summary>
    Missing,
    /// <summary>Exists and is empty.</summary>
    Empty,
    /// <summary>Contains a DiskLens install (install-manifest.json).</summary>
    ExistingInstall,
    /// <summary>
    /// A former install folder the uninstaller kept because of user files (<see cref="SetupConstants.FormerInstallMarkerName"/>):
    /// installed into like an upgrade, every file in it is kept as a user file.
    /// </summary>
    FormerInstall,
}

public sealed record TargetDirInfo(string FullPath, TargetDirState State, InstallManifest? Existing)
{
    /// <summary>The folder exists and has content that the swap moves aside (existing or former install).</summary>
    public bool HasContent => State is TargetDirState.ExistingInstall or TargetDirState.FormerInstall;
}

/// <summary>
/// Rules for the install directory (also for <c>--dir</c>): a fully qualified local drive path, not a drive root, not a
/// system or known user folder, not DiskLens's settings folders, no invalid names; it must be missing, empty, an
/// existing DiskLens install or a former one. A non-empty foreign folder is refused (user files are never clobbered).
/// </summary>
public static class TargetDirValidator
{
    public static TargetDirInfo Validate(string? path, SetupEnvironment env)
    {
        string raw = path?.Trim() ?? "";
        if (raw.Length == 0) throw SetupException.InvalidDir(raw, StringId.DirReasonNotAbsolute);
        if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
            throw SetupException.InvalidDir(raw, StringId.DirReasonNetwork);
        if (raw.Length < 3 || !char.IsAsciiLetter(raw[0]) || raw[1] != ':' || raw[2] is not ('\\' or '/') || !Path.IsPathFullyQualified(raw))
            throw SetupException.InvalidDir(raw, StringId.DirReasonNotAbsolute);

        // Every segment after the drive must be a valid file name (Windows would silently strip a trailing dot/space).
        string rest = raw[3..].TrimEnd('\\', '/');
        if (rest.Length == 0) throw SetupException.InvalidDir(raw, StringId.DirReasonDriveRoot);
        foreach (string seg in rest.Split('\\', '/'))
        {
            if (seg is "." or "..") continue; // normalized by GetFullPath below
            if (seg.Length == 0 || seg[^1] is '.' or ' ' || PathRules.IsDeviceName(seg) ||
                seg.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw SetupException.InvalidDir(raw, StringId.DirReasonInvalidName);
        }

        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw SetupException.InvalidDir(raw, StringId.DirReasonInvalidName, ex.Message);
        }
        if (string.Equals(Path.GetPathRoot(full), full + "\\", StringComparison.OrdinalIgnoreCase) || full.Length <= 3)
            throw SetupException.InvalidDir(full, StringId.DirReasonDriveRoot);

        if (env.TestRoot != null && !SetupEnvironment.IsSameOrUnder(full, env.TestRoot))
            throw SetupException.InvalidDir(full, StringId.DirReasonOutsideTestRoot);
        foreach (string p in env.ProtectedTrees)
            if (SetupEnvironment.IsSameOrUnder(full, p)) throw SetupException.InvalidDir(full, StringId.DirReasonSystemFolder);
        foreach (string p in env.ProtectedExact)
            if (string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)), StringComparison.OrdinalIgnoreCase))
                throw SetupException.InvalidDir(full, StringId.DirReasonSystemFolder);
        // The settings folders are deleted recursively by "Ayarlarımı da sil": the install may not overlap them.
        foreach (string s in new[] { env.RoamingSettingsDir, env.LocalSettingsDir })
            if (SetupEnvironment.IsSameOrUnder(full, s) || SetupEnvironment.IsSameOrUnder(s, full))
                throw SetupException.InvalidDir(full, StringId.DirReasonSettingsFolder);

        if (File.Exists(full)) throw SetupException.InvalidDir(full, StringId.DirReasonIsFile);
        if (!Directory.Exists(full)) return new TargetDirInfo(full, TargetDirState.Missing, null);
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw SetupException.InvalidDir(full, StringId.DirReasonReparse);
        var existing = InstallManifest.TryRead(full);
        if (existing != null) return new TargetDirInfo(full, TargetDirState.ExistingInstall, existing);
        if (!Directory.EnumerateFileSystemEntries(full).Any()) return new TargetDirInfo(full, TargetDirState.Empty, null);
        if (File.Exists(Path.Combine(full, SetupConstants.FormerInstallMarkerName))) return new TargetDirInfo(full, TargetDirState.FormerInstall, null);
        throw SetupException.InvalidDir(full, StringId.DirReasonForeign);
    }
}
