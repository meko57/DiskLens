using DiskLens.Core.Interop;

namespace DiskLens.Core.Scanning;

/// <summary>Path normalization helpers (DOS ↔ extended-length forms).</summary>
public static unsafe class PathNormalizer
{
    /// <summary>
    /// Normalizes a user/command-line path to a full DOS path: trims quotes and whitespace, repairs the
    /// <c>C:"</c> artifact produced by <c>"%V"</c> for drive roots, removes <c>\\?\</c>, keeps a trailing
    /// backslash only for roots (<c>C:\</c>, <c>\\server\share\</c>).
    /// </summary>
    public static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string p = path.Trim().Trim('"').Trim();
        if (p.Length == 2 && p[1] == ':') p += "\\";
        p = StripExtendedPrefix(p);
        if (p.Length == 0) throw new ArgumentException("Empty path.", nameof(path));
        p = Path.GetFullPath(p);
        string? root = Path.GetPathRoot(p);
        if (root != null && string.Equals(p.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return root.EndsWith('\\') ? root : root + "\\";
        return p.TrimEnd('\\');
    }

    /// <summary>Removes a <c>\\?\</c> or <c>\\?\UNC\</c> prefix (for shell APIs and display).</summary>
    public static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            return path[4..];
        return path;
    }

    /// <summary>Converts a DOS path to the extended-length form accepted by CreateFile for any length.</summary>
    public static string ToExtended(string dosPath)
    {
        if (dosPath.StartsWith(@"\\?\", StringComparison.Ordinal)) return dosPath;
        if (dosPath.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + dosPath[2..];
        return @"\\?\" + dosPath;
    }

    /// <summary>Resolves SUBST drives, junctions and mounted folders to the final DOS path (or returns the input).</summary>
    public static string ResolveFinalPath(string dosPath)
    {
        using var h = Kernel32.CreateFile(ToExtended(dosPath), NtAccess.ReadAttributes, NtAccess.ShareAll, 0,
            NtAccess.OpenExisting, NtAccess.FlagBackupSemantics, 0);
        if (h.IsInvalid) return dosPath;
        char* buf = stackalloc char[32768];
        uint n = Kernel32.GetFinalPathNameByHandle(h, buf, 32768, Kernel32.FileNameNormalized | Kernel32.VolumeNameDos);
        if (n == 0 || n >= 32768) return dosPath;
        string final = StripExtendedPrefix(new string(buf, 0, (int)n));
        return Normalize(final);
    }

    /// <summary>True if the path is longer than MAX_PATH-safe shell APIs accept.</summary>
    public static bool IsTooLongForShell(string path) => path.Length >= 260;
}
