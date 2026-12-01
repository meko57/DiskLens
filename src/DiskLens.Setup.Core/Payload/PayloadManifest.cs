using System.Text.Json;

namespace DiskLens.Setup.Core.Payload;

/// <summary><c>manifest.json</c>, the first entry of the payload tar.</summary>
public sealed class PayloadManifest
{
    public const int CurrentFormat = 1;
    public const int MaxFiles = 20_000;
    public const long MaxTotalSize = 16L * 1024 * 1024 * 1024;
    public const int MaxManifestBytes = 8 * 1024 * 1024;

    public int FormatVersion { get; set; } = CurrentFormat;
    public string Product { get; set; } = "";
    public string Version { get; set; } = "";
    public long TotalSize { get; set; }
    public List<PayloadFile> Files { get; set; } = [];

    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(this, SetupJsonContext.Default.PayloadManifest);

    /// <summary>Parses and validates an untrusted manifest. Throws <see cref="InvalidDataException"/> on any problem.</summary>
    public static ValidatedManifest Parse(ReadOnlySpan<byte> json)
    {
        if (json.Length > MaxManifestBytes) throw new InvalidDataException("manifest too large");
        PayloadManifest? m;
        try { m = JsonSerializer.Deserialize(JsonInput.SkipBom(json), SetupJsonContext.Default.PayloadManifest); }
        catch (JsonException ex) { throw new InvalidDataException("manifest is not valid JSON: " + ex.Message, ex); }
        if (m == null) throw new InvalidDataException("manifest is empty");
        return m.Validate();
    }

    /// <summary>Checks every rule the installer relies on and returns the normalized view.</summary>
    public ValidatedManifest Validate()
    {
        if (FormatVersion != CurrentFormat) throw new InvalidDataException("unsupported manifest format");
        if (!string.Equals(Product, SetupConstants.ProductName, StringComparison.Ordinal)) throw new InvalidDataException("wrong product '" + Product + "'");
        if (!TryParseVersion(Version, out _)) throw new InvalidDataException("invalid version '" + Version + "'");
        if (Files is not { Count: > 0 }) throw new InvalidDataException("manifest lists no files");
        if (Files.Count > MaxFiles) throw new InvalidDataException("too many files");
        if (TotalSize < 0 || TotalSize > MaxTotalSize) throw new InvalidDataException("invalid total size");

        var byPath = new Dictionary<string, PayloadFile>(StringComparer.OrdinalIgnoreCase);
        long sum = 0;
        foreach (var f in Files)
        {
            if (f == null) throw new InvalidDataException("null file entry");
            if (!PathRules.TryNormalize(f.Path, out string rel, out string? err)) throw new InvalidDataException("bad path '" + f.Path + "': " + err);
            if (IsReserved(rel)) throw new InvalidDataException("reserved name '" + rel + "'");
            if (f.Size < 0) throw new InvalidDataException("negative size for '" + rel + "'");
            if (!IsSha256Hex(f.Sha256)) throw new InvalidDataException("bad SHA-256 for '" + rel + "'");
            if (!byPath.TryAdd(rel, f)) throw new InvalidDataException("duplicate path '" + rel + "'");
            sum = checked(sum + f.Size);
        }
        if (sum != TotalSize) throw new InvalidDataException("total size does not match the file sizes");
        // A path may not be both a file and a directory ("a" and "a\b").
        foreach (string rel in byPath.Keys)
        {
            for (int i = rel.IndexOf('\\', StringComparison.Ordinal); i > 0; i = rel.IndexOf('\\', i + 1))
                if (byPath.ContainsKey(rel[..i])) throw new InvalidDataException("'" + rel[..i] + "' is both a file and a directory");
        }
        if (!byPath.ContainsKey(SetupConstants.AppExeName)) throw new InvalidDataException("manifest does not contain " + SetupConstants.AppExeName);
        return new ValidatedManifest(this, byPath);
    }

    /// <summary>Names the installer writes itself; the payload may not contain them.</summary>
    public static bool IsReserved(string normalizedRelative) =>
        string.Equals(normalizedRelative, SetupConstants.InstallManifestName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(normalizedRelative, SetupConstants.UninstallExeName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(normalizedRelative, SetupConstants.PayloadManifestName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(normalizedRelative, SetupConstants.StagingMarkerName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(normalizedRelative, SetupConstants.FormerInstallMarkerName, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32) return false;
        foreach (char c in text) if (c is not ((>= '0' and <= '9') or '.')) return false;
        if (!System.Version.TryParse(text, out Version? v) || v == null) return false;
        version = v;
        return true;
    }

    public static int CompareVersions(string a, string b)
    {
        TryParseVersion(a, out Version va);
        TryParseVersion(b, out Version vb);
        return Normalize(va).CompareTo(Normalize(vb));
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    private static bool IsSha256Hex(string? s)
    {
        if (s is not { Length: 64 }) return false;
        foreach (char c in s) if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }
}

public sealed class PayloadFile
{
    /// <summary>Relative path ('/' separators in the payload).</summary>
    public string Path { get; set; } = "";
    public long Size { get; set; }
    /// <summary>Lowercase hex SHA-256.</summary>
    public string Sha256 { get; set; } = "";
}

/// <summary>A manifest that passed <see cref="PayloadManifest.Validate"/>; paths are normalized ('\').</summary>
public sealed class ValidatedManifest
{
    internal ValidatedManifest(PayloadManifest manifest, Dictionary<string, PayloadFile> byPath)
    {
        Manifest = manifest;
        ByPath = byPath;
    }

    public PayloadManifest Manifest { get; }
    public IReadOnlyDictionary<string, PayloadFile> ByPath { get; }
    public string Version => Manifest.Version;
    public long TotalSize => Manifest.TotalSize;
    public int FileCount => ByPath.Count;
}
