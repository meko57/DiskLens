using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using DiskLens.Setup.Core;
using DiskLens.Setup.Core.Payload;

namespace DiskLens.Pack;

/// <summary>
/// <c>DiskLens.Pack --app &lt;self-contained app folder&gt; --setup &lt;published DiskLensSetup.exe&gt; --out &lt;file&gt;
/// [--version x.y.z] [--quality 0-11] [--window 10-24]</c>
/// Builds the payload (Brotli-compressed tar, manifest first), appends it plus the trailer to the setup exe, verifies
/// the result (trailer, SHA-256, full decompression with per-file hashes, embedded manifest) and writes &lt;out&gt;.sha256.
/// </summary>
internal static class Program
{
    // Measured on the 111 MB app: q11/w24 = 34.5 MB in ~300 s, q10/w24 = 35.8 MB in ~170 s, q9/w24 = 38.4 MB in 35 s,
    // q7/w24 = 39.0 MB in 8 s. q10/w24 is the smallest payload that packs in under ~3 minutes.
    public const int DefaultQuality = 10;
    public const int DefaultWindow = 24;

    private static int Main(string[] args)
    {
        try
        {
            var o = PackOptions.Parse(args);
            Run(o, Console.Out);
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or SetupException or FormatException or OverflowException)
        {
            Console.Error.WriteLine("DiskLens.Pack: " + ex.Message);
            return 1;
        }
    }

    internal static PackResult Run(PackOptions o, TextWriter output)
    {
        string appExe = Path.Combine(o.AppDir, SetupConstants.AppExeName);
        if (!File.Exists(appExe)) throw new ArgumentException("Not a DiskLens app folder (no " + SetupConstants.AppExeName + "): " + o.AppDir);
        if (!File.Exists(o.SetupExe)) throw new ArgumentException("Setup exe not found: " + o.SetupExe);
        if (SetupPackage.HasOverlay(o.SetupExe)) throw new InvalidDataException("The setup exe already carries a payload: " + o.SetupExe);
        // Authenticode must cover the payload: sign the final installer after packing (the setup accepts that), never the stub.
        if (SetupPackage.HasSignature(o.SetupExe))
            throw new InvalidDataException("The setup exe is code-signed; pack the unsigned stub and sign the final installer instead: " + o.SetupExe);

        var missing = PeManifest.CheckSetupManifest(PeManifest.TryRead(o.SetupExe));
        if (missing.Count > 0) throw new InvalidDataException("The setup exe manifest lacks: " + string.Join(", ", missing));
        output.WriteLine("Setup manifest OK (asInvoker, PerMonitorV2, longPathAware, Win10/11, Common-Controls 6.0)");

        string version = o.Version ?? ReadVersion(appExe);
        string? outDir = Path.GetDirectoryName(Path.GetFullPath(o.OutFile));
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        var sw = Stopwatch.StartNew();
        var (manifest, info) = PackageBuilder.Build(o.SetupExe, o.AppDir, o.OutFile, version, o.Quality, o.Window);
        double packSeconds = sw.Elapsed.TotalSeconds;

        // Self-check: exactly what the installer will do before extracting, plus a full decompression pass.
        sw.Restart();
        using (var pkg = SetupPackage.TryOpen(o.OutFile, out string? corrupt) ?? throw new InvalidDataException("Output has no valid trailer: " + corrupt))
        {
            var checkedManifest = pkg.Extract(stagingDir: null);
            if (checkedManifest.FileCount != manifest.Files.Count) throw new InvalidDataException("Self-check file count mismatch.");
        }
        double verifySeconds = sw.Elapsed.TotalSeconds;

        byte[] fileHash;
        using (var fs = File.OpenRead(o.OutFile)) fileHash = SHA256.HashData(fs);
        string hex = Convert.ToHexStringLower(fileHash);
        File.WriteAllText(o.OutFile + ".sha256", hex + "  " + Path.GetFileName(o.OutFile) + "\n");

        var inv = CultureInfo.InvariantCulture;
        output.WriteLine(string.Create(inv, $"Version          {version}"));
        output.WriteLine(string.Create(inv, $"Files            {manifest.Files.Count}"));
        output.WriteLine(string.Create(inv, $"App (unpacked)   {manifest.TotalSize:N0} bytes ({manifest.TotalSize / 1048576.0:F1} MB)"));
        output.WriteLine(string.Create(inv, $"Setup stub       {info.StubLength:N0} bytes ({info.StubLength / 1048576.0:F1} MB)"));
        output.WriteLine(string.Create(inv, $"Payload          {info.PayloadLength:N0} bytes ({info.PayloadLength / 1048576.0:F1} MB, Brotli q{o.Quality} w{o.Window}, {100.0 * info.PayloadLength / manifest.TotalSize:F1}% of unpacked)"));
        output.WriteLine(string.Create(inv, $"Installer        {info.FileLength:N0} bytes ({info.FileLength / 1048576.0:F1} MB) {o.OutFile}"));
        output.WriteLine(string.Create(inv, $"Pack time        {packSeconds:F1} s, verify {verifySeconds:F1} s"));
        output.WriteLine("SHA-256          " + hex);
        return new PackResult(version, manifest.Files.Count, manifest.TotalSize, info.StubLength, info.PayloadLength, info.FileLength, hex, packSeconds);
    }

    /// <summary>ProductVersion of DiskLens.exe without the "+commit" suffix (falls back to FileVersion).</summary>
    internal static string ReadVersion(string exe)
    {
        var vi = FileVersionInfo.GetVersionInfo(exe);
        string? v = vi.ProductVersion;
        if (v != null)
        {
            int plus = v.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0) v = v[..plus];
        }
        if (!PayloadManifest.TryParseVersion(v, out _)) v = vi.FileVersion;
        if (!PayloadManifest.TryParseVersion(v, out _)) throw new InvalidDataException("Cannot read the version of " + exe);
        return v!;
    }
}

internal sealed record PackResult(string Version, int Files, long AppBytes, long StubBytes, long PayloadBytes, long InstallerBytes, string Sha256, double PackSeconds);

internal sealed record PackOptions(string AppDir, string SetupExe, string OutFile, string? Version, int Quality, int Window)
{
    public static PackOptions Parse(IReadOnlyList<string> args)
    {
        string? app = null, setup = null, output = null, version = null;
        int quality = Program.DefaultQuality, window = Program.DefaultWindow;
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i].ToLowerInvariant();
            string Next() => i + 1 < args.Count ? args[++i] : throw new ArgumentException(a + ": missing value");
            switch (a)
            {
                case "--app": app = Path.GetFullPath(Next()); break;
                case "--setup": setup = Path.GetFullPath(Next()); break;
                case "--out": output = Path.GetFullPath(Next()); break;
                case "--version": version = Next(); break;
                case "--quality": quality = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture); break;
                case "--window": window = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException("Unknown argument " + args[i] + ". Usage: DiskLens.Pack --app <dir> --setup <exe> --out <file> [--version v] [--quality 0-11] [--window 10-24]");
            }
        }
        if (app == null || setup == null || output == null) throw new ArgumentException("--app, --setup and --out are required.");
        if (quality is < 0 or > 11) throw new ArgumentException("--quality must be 0-11.");
        if (window is < 10 or > 24) throw new ArgumentException("--window must be 10-24.");
        if (version != null && !PayloadManifest.TryParseVersion(version, out _)) throw new ArgumentException("Invalid --version " + version);
        return new PackOptions(app, setup, output, version, quality, window);
    }
}
