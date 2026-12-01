using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using DiskLens.Setup.Core;
using DiskLens.Setup.Core.Engine;
using DiskLens.Setup.Core.Locations;
using DiskLens.Setup.Core.Logging;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Processes;
using DiskLens.Setup.Core.Registry;

namespace DiskLens.Setup.Tests;

/// <summary>A unique folder under %TEMP%\DiskLensSetupTests, deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DiskLensSetupTests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Sub(string name)
    {
        string p = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(p);
        return p;
    }

    public void Dispose()
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }
}

internal sealed class FakeProcesses : IProcessSource
{
    public List<ProcessEntry> List { get; } = [];
    public IReadOnlyList<ProcessEntry> Snapshot() => [.. List];
}

internal sealed class FakeDisk(long available) : IDiskSpace
{
    public long Available { get; set; } = available;
    public long GetAvailableBytes(string path) => Available;
}

/// <summary>A test-root environment plus fakes; every location is inside <see cref="Root"/>.</summary>
internal sealed class TestBed : IDisposable
{
    public TestBed(SetupHooks? hooks = null, long freeBytes = long.MaxValue)
    {
        Temp = new TempDir();
        Root = Temp.Sub("root");
        Env = SetupEnvironment.CreateForTestRoot(Root);
        Log = new SetupLog(null);
        Processes = new FakeProcesses();
        Disk = new FakeDisk(freeBytes);
        Hooks = hooks;
        Ctx = NewContext(hooks);
    }

    public TempDir Temp { get; }
    public string Root { get; }
    public SetupEnvironment Env { get; }
    public SetupLog Log { get; }
    public FakeProcesses Processes { get; }
    public FakeDisk Disk { get; }
    public SetupHooks? Hooks { get; }
    public SetupContext Ctx { get; private set; }
    public string InstallDir => Env.DefaultInstallDir;
    public FileRegistry Registry => (FileRegistry)Env.Registry;

    public SetupContext NewContext(SetupHooks? hooks) =>
        Ctx = new SetupContext(Env, Log) { Processes = Processes, DiskSpace = Disk, Hooks = hooks, Now = () => new DateTime(2026, 11, 19, 12, 0, 0) };

    /// <summary>Builds a package with the given files (DiskLens.exe is always added) and returns its path.</summary>
    public string Package(string version, params (string Path, string Content)[] files)
    {
        string app = Temp.Sub("app-" + version + "-" + Guid.NewGuid().ToString("N")[..6]);
        if (!files.Any(f => string.Equals(f.Path, SetupConstants.AppExeName, StringComparison.OrdinalIgnoreCase)))
            files = [(SetupConstants.AppExeName, "exe " + version), .. files];
        foreach (var (rel, content) in files)
        {
            string full = System.IO.Path.Combine(app, rel);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        string pkg = System.IO.Path.Combine(Temp.Path, "setup-" + version + "-" + Guid.NewGuid().ToString("N")[..6] + ".exe");
        var manifest = PayloadWriter.CreateManifest(app, version);
        using var stub = new MemoryStream(Packages.Stub);
        PackageBuilder.Assemble(pkg, stub, s => PayloadWriter.Write(s, manifest, app, 5, 20));
        return pkg;
    }

    public InstallResult Install(string packagePath, bool desktop = true, string? dir = null, CancellationToken ct = default, bool allowDowngrade = false)
    {
        using var pkg = SetupPackage.TryOpen(packagePath, out _)!;
        var engine = new InstallEngine(Ctx);
        var plan = engine.Plan(pkg, pkg.ReadManifest(), dir);
        return engine.Install(pkg, plan, desktop, allowDowngrade, null, ct);
    }

    public InstallPlan Plan(string packagePath, string? dir = null)
    {
        using var pkg = SetupPackage.TryOpen(packagePath, out _)!;
        return new InstallEngine(Ctx).Plan(pkg, pkg.ReadManifest(), dir);
    }

    /// <summary>Canonical dump of everything below the test root (files with hashes, folders, registry content).</summary>
    public string Snapshot() => Snapshots.Of(Root);

    public void Dispose() => Temp.Dispose();
}

internal static class Snapshots
{
    public static string Of(string root)
    {
        if (!Directory.Exists(root)) return "<missing>";
        var sb = new StringBuilder();
        foreach (string e in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            string rel = Path.GetRelativePath(root, e);
            if (Directory.Exists(e)) { sb.Append("D ").Append(rel).Append('\n'); continue; }
            if (string.Equals(rel, "registry.json", StringComparison.OrdinalIgnoreCase)) continue; // dumped canonically below
            using var fs = File.OpenRead(e);
            sb.Append("F ").Append(rel).Append(' ').Append(fs.Length).Append(' ').Append(Convert.ToHexStringLower(SHA256.HashData(fs))).Append('\n');
        }
        sb.Append(Registry(Path.Combine(root, "registry.json")));
        return sb.ToString();
    }

    public static string Registry(string file)
    {
        if (!File.Exists(file)) return "";
        var reg = new FileRegistry(file);
        var sb = new StringBuilder();
        foreach (string key in reg.AllKeys)
        {
            sb.Append("K ").Append(key).Append('\n');
            foreach (var v in (reg.GetValues(key) ?? []).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
                sb.Append("  ").Append(v.Name).Append('=').Append(v.Kind).Append(':').Append(Format(v.Data)).Append('\n');
        }
        return sb.ToString();
    }

    private static string Format(object o) => o switch
    {
        string s => s,
        int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        string[] a => string.Join('|', a),
        byte[] b => Convert.ToHexString(b),
        _ => o.ToString() ?? "",
    };
}

/// <summary>Raw package construction for the malicious-payload tests.</summary>
internal static class Packages
{
    /// <summary>Fake "uninstaller" bytes in front of the payload.</summary>
    public static readonly byte[] Stub = MakeStub();

    private static byte[] MakeStub()
    {
        var b = new byte[4096];
        new Random(42).NextBytes(b);
        b[0] = (byte)'M';
        b[1] = (byte)'Z';
        return b;
    }

    public static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public static PayloadFile Entry(string path, byte[] data) => new() { Path = path, Size = data.Length, Sha256 = Sha(data) };

    public static PayloadManifest Manifest(params PayloadFile[] files) => new()
    {
        Product = SetupConstants.ProductName,
        Version = "1.0.0",
        Files = [.. files],
        TotalSize = files.Sum(f => f.Size),
    };

    /// <summary>Writes stub + Brotli(tar(entries)) + trailer, bypassing every writer-side check.</summary>
    public static string Raw(string outFile, Action<TarWriter> entries)
    {
        using var stub = new MemoryStream(Stub);
        PackageBuilder.Assemble(outFile, stub, s =>
        {
            using var brotli = new System.IO.Compression.BrotliStream(s, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true);
            using var tar = new TarWriter(brotli, TarEntryFormat.Pax, leaveOpen: true);
            entries(tar);
        });
        return outFile;
    }

    public static void Add(TarWriter tar, string name, byte[] data)
    {
        using var ms = new MemoryStream(data);
        tar.WriteEntry(PayloadWriter.NewEntry(name, ms));
    }

    public static void AddManifest(TarWriter tar, PayloadManifest manifest) => Add(tar, SetupConstants.PayloadManifestName, manifest.ToJsonBytes());
}
