using System.Text.Json;

namespace DiskLens.Setup.Core.Engine;

/// <summary>
/// <c>install-manifest.json</c> in the install directory: identifies a directory as a DiskLens install and lists the
/// files the installer owns (the uninstaller removes exactly these, plus this file).
/// </summary>
public sealed class InstallManifest
{
    public string Product { get; set; } = SetupConstants.ProductName;
    public string Version { get; set; } = "";
    public string InstalledAt { get; set; } = "";
    public bool DesktopShortcut { get; set; }
    /// <summary>Relative paths ('\' separators), payload files plus Uninstall.exe.</summary>
    public List<string> Files { get; set; } = [];

    public static string PathIn(string dir) => Path.Combine(dir, SetupConstants.InstallManifestName);

    /// <summary>Reads <c>&lt;dir&gt;\install-manifest.json</c>; null when it is missing, unreadable or not ours.</summary>
    public static InstallManifest? TryRead(string dir)
    {
        string file = PathIn(dir);
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > 8 * 1024 * 1024) return null;
            var m = JsonSerializer.Deserialize(JsonInput.SkipBom(File.ReadAllBytes(file)), SetupJsonContext.Default.InstallManifest);
            if (m == null || !string.Equals(m.Product, SetupConstants.ProductName, StringComparison.Ordinal)) return null;
            m.Files ??= [];
            return m;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public void Write(string dir)
    {
        string file = PathIn(dir);
        string tmp = file + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, SetupJsonContext.Default.InstallManifest));
        File.Move(tmp, file, overwrite: true);
    }
}
