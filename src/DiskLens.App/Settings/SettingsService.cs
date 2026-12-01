using System.Text.Json;

namespace DiskLens.App.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/>. Saves are atomic (temp file + <see cref="File.Move(string, string, bool)"/>);
/// a corrupt file is preserved as <c>settings.bad.json</c> and defaults are used.
/// </summary>
internal sealed class SettingsService
{
    public const string FileName = "settings.json";
    public const string BadFileName = "settings.bad.json";

    /// <summary>Environment override for the data folder (tests, benchmarks, smoke runs).</summary>
    public const string DataDirVariable = "DISKLENS_DATA_DIR";

    public SettingsService(string directory) => Directory = directory;

    public string Directory { get; }
    public string FilePath => Path.Combine(Directory, FileName);

    /// <summary>When false, <see cref="Save"/> is a no-op (benchmark runs must not mutate user state).</summary>
    public bool ReadOnly { get; set; }

    /// <summary>The last load found a corrupt file (it was renamed to settings.bad.json).</summary>
    public bool RecoveredFromCorruptFile { get; private set; }

    /// <summary>%APPDATA%\DiskLens, or %DISKLENS_DATA_DIR% when set.</summary>
    public static string DefaultDirectory
    {
        get
        {
            string? overrideDir = Environment.GetEnvironmentVariable(DataDirVariable);
            if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DiskLens");
        }
    }

    public AppSettings Load()
    {
        RecoveredFromCorruptFile = false;
        string path = FilePath;
        AppSettings? s = null;
        try
        {
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                s = JsonSerializer.Deserialize(stream, SettingsJsonContext.Default.AppSettings);
                if (s == null) throw new JsonException("Empty settings document.");
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            QuarantineCorrupt(path);
            s = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s = null; // unreadable: use defaults, leave the file alone
        }
        s ??= new AppSettings();
        s.Sanitize();
        return s;
    }

    public bool Save(AppSettings settings)
    {
        if (ReadOnly) return false;
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            string path = FilePath;
            string temp = path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings, SettingsJsonContext.Default.AppSettings);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void QuarantineCorrupt(string path)
    {
        RecoveredFromCorruptFile = true;
        try { File.Move(path, Path.Combine(Directory, BadFileName), overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
