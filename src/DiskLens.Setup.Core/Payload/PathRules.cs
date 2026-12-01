namespace DiskLens.Setup.Core.Payload;

/// <summary>
/// Validation of relative paths coming from the payload (tar entry names, manifest entries, install-manifest entries).
/// Accepts only plain relative paths with '/' or '\' separators: no rooted/drive/UNC/device forms, no '..', no ':'
/// (drives and alternate data streams), no reserved device names, no trailing dot or space, no control or wildcard
/// characters. The normalized form uses '\'.
/// </summary>
public static class PathRules
{
    public const int MaxLength = 512;

    private static readonly string[] DeviceNames =
    [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    ];

    public static bool TryNormalize(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        error = Check(raw);
        if (error != null) return false;
        normalized = string.Join('\\', raw!.Split('/', '\\'));
        return true;
    }

    public static string Normalize(string raw) =>
        TryNormalize(raw, out string n, out string? e) ? n : throw new ArgumentException("Invalid relative path '" + raw + "': " + e, nameof(raw));

    /// <summary>True when <paramref name="name"/> (one path segment) is a reserved DOS device name, with or without extension.</summary>
    public static bool IsDeviceName(string name)
    {
        int dot = name.IndexOf('.', StringComparison.Ordinal);
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        foreach (string d in DeviceNames)
            if (string.Equals(stem, d, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string? Check(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "empty path";
        if (raw.Length > MaxLength) return "path too long";
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F) return "control character";
            switch (c)
            {
                case ':': return "':' (drive or alternate data stream)";
                case '<' or '>' or '"' or '|' or '?' or '*': return "invalid character '" + c + "'";
            }
        }
        if (raw[0] is '/' or '\\') return "rooted path";
        foreach (string seg in raw.Split('/', '\\'))
        {
            if (seg.Length == 0) return "empty path segment";
            if (seg is "." or "..") return "relative segment '" + seg + "'";
            if (seg[^1] is '.' or ' ') return "trailing dot or space in '" + seg + "'";
            if (IsDeviceName(seg)) return "reserved device name '" + seg + "'";
        }
        return null;
    }

    /// <summary>
    /// Combines <paramref name="root"/> and a validated relative path and asserts (after <see cref="Path.GetFullPath(string)"/>)
    /// that the result stays strictly inside <paramref name="root"/>.
    /// </summary>
    public static string ResolveInside(string root, string relative)
    {
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string full = Path.GetFullPath(Path.Combine(rootFull, relative));
        if (!full.StartsWith(rootFull + "\\", StringComparison.OrdinalIgnoreCase) || full.Length <= rootFull.Length + 1)
            throw new InvalidDataException("Path escapes its root: " + relative);
        return full;
    }
}
