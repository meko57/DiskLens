using System.Globalization;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Engines.Mft;
using DiskLens.Treemap;

namespace DiskLens.Bench;

/// <summary>Engine names accepted by <c>--engine</c> / <c>--engines</c>.</summary>
internal enum EngineChoice
{
    Dir,
    Reference,
    Mft,
    /// <summary>MFT when elevated on local NTFS (Dir as fallback), else Dir.</summary>
    Auto,
}

/// <summary>Weight of the treemap tiles.</summary>
internal enum WeightMode
{
    Size,
    Alloc,
    Count,
}

/// <summary>Live-check watcher selection.</summary>
internal enum WatcherChoice
{
    Auto,
    Dir,
    Usn,
}

/// <summary>Command-line options of every Bench command (each command reads the ones it needs).</summary>
internal sealed class BenchOptions
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public EngineChoice Engine = EngineChoice.Dir;
    public EngineChoice[]? Engines;
    public int Threads;
    public int Repeat = 1;
    public bool NoDedup;
    public bool ShowMeta;
    /// <summary><c>scan --memory</c>: print the per-structure memory breakdown after each run.</summary>
    public bool Memory;
    /// <summary><c>scan --alloc</c>: sample managed allocations by type during the scan (slows the scan; implies --memory).</summary>
    public bool Alloc;
    /// <summary><c>--no-release</c>: skip the runner's post-scan memory release (<see cref="ScanOptions.ReleaseMemoryAfterScan"/>).</summary>
    public bool NoRelease;
    public int Limit = 20;
    public DirEngineSettings DirSettings = new();

    // treemap
    public int Width = 3840;
    public int Height = 2160;
    public WeightMode Weight = WeightMode.Size;
    public TreemapShading Shading = TreemapShading.Cushion;
    public TreemapLayoutMode Layout = TreemapLayoutMode.Nested;
    public TreemapTheme Theme = TreemapTheme.Light;
    public string? PngPath;

    // live-check (null = the command's default: 10000 / 1024, elevated-check 2000 / 128)
    public int? Files;
    public int? BigMb;
    public WatcherChoice Watcher = WatcherChoice.Auto;
    public int TimeoutSec = 120;
    public bool Keep;

    /// <summary>Parses the options after the command (and path). <c>--mode</c> means the treemap weight for
    /// <c>treemap</c> and the directory-engine enumeration mode everywhere else (alias <c>--dir-mode</c>).</summary>
    public static BenchOptions? Parse(string command, ReadOnlySpan<string> args, out string? error)
    {
        var o = new BenchOptions();
        error = null;
        bool treemap = string.Equals(command, "treemap", StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? next = i + 1 < args.Length ? args[i + 1] : null;
            bool takes = true;
            switch (a.ToLowerInvariant())
            {
                case "--engine":
                    if (!TryEngine(next, out o.Engine)) return Fail(out error, "--engine dir|reference|mft|auto");
                    break;
                case "--engines":
                    {
                        var parts = (next ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (parts.Length != 2 || !TryEngine(parts[0], out var e1) || !TryEngine(parts[1], out var e2) ||
                            e1 == EngineChoice.Auto || e2 == EngineChoice.Auto || e1 == e2)
                            return Fail(out error, "--engines mft,dir | dir,reference | mft,reference");
                        o.Engines = [e1, e2];
                        break;
                    }
                case "--threads":
                    if (!TryInt(next, 0, out o.Threads)) return Fail(out error, "--threads N");
                    break;
                case "--repeat":
                    if (!TryInt(next, 1, out o.Repeat)) return Fail(out error, "--repeat K (K >= 1)");
                    break;
                case "--limit":
                    if (!TryInt(next, 0, out o.Limit)) return Fail(out error, "--limit N");
                    break;
                case "--width":
                    if (!TryInt(next, 1, out o.Width) || o.Width > 16384) return Fail(out error, "--width 1..16384");
                    break;
                case "--height":
                    if (!TryInt(next, 1, out o.Height) || o.Height > 16384) return Fail(out error, "--height 1..16384");
                    break;
                case "--files":
                    {
                        if (!TryInt(next, 0, out int files)) return Fail(out error, "--files N");
                        o.Files = files;
                        break;
                    }
                case "--big-mb":
                    {
                        if (!TryInt(next, 0, out int mb)) return Fail(out error, "--big-mb N");
                        o.BigMb = mb;
                        break;
                    }
                case "--timeout":
                    if (!TryInt(next, 1, out o.TimeoutSec)) return Fail(out error, "--timeout seconds");
                    break;
                case "--png":
                    if (string.IsNullOrWhiteSpace(next)) return Fail(out error, "--png out.png");
                    o.PngPath = Path.GetFullPath(next);
                    break;
                case "--shading":
                    switch ((next ?? "").ToLowerInvariant())
                    {
                        case "cushion": o.Shading = TreemapShading.Cushion; break;
                        case "flat": o.Shading = TreemapShading.Flat; break;
                        default: return Fail(out error, "--shading cushion|flat");
                    }
                    break;
                case "--layout":
                    switch ((next ?? "").ToLowerInvariant())
                    {
                        case "nested": o.Layout = TreemapLayoutMode.Nested; break;
                        case "leaves": o.Layout = TreemapLayoutMode.LeavesOnly; break;
                        default: return Fail(out error, "--layout nested|leaves");
                    }
                    break;
                case "--theme":
                    switch ((next ?? "").ToLowerInvariant())
                    {
                        case "light": o.Theme = TreemapTheme.Light; break;
                        case "dark": o.Theme = TreemapTheme.Dark; break;
                        default: return Fail(out error, "--theme light|dark");
                    }
                    break;
                case "--watcher":
                    switch ((next ?? "").ToLowerInvariant())
                    {
                        case "auto": o.Watcher = WatcherChoice.Auto; break;
                        case "dir": o.Watcher = WatcherChoice.Dir; break;
                        case "usn": o.Watcher = WatcherChoice.Usn; break;
                        default: return Fail(out error, "--watcher auto|dir|usn");
                    }
                    break;
                case "--mode" when treemap:
                    switch ((next ?? "").ToLowerInvariant())
                    {
                        case "size": o.Weight = WeightMode.Size; break;
                        case "alloc": o.Weight = WeightMode.Alloc; break;
                        case "count": o.Weight = WeightMode.Count; break;
                        default: return Fail(out error, "--mode size|alloc|count");
                    }
                    break;
                case "--mode":
                case "--dir-mode":
                    {
                        DirEnumMode? m = (next ?? "").ToLowerInvariant() switch
                        {
                            "extd" => DirEnumMode.IdExtd,
                            "both" => DirEnumMode.IdBoth,
                            "full" => DirEnumMode.Full,
                            "find" => DirEnumMode.FindFirst,
                            _ => null,
                        };
                        if (m == null) return Fail(out error, "--dir-mode extd|both|full|find");
                        o.DirSettings = o.DirSettings with { StartMode = m };
                        break;
                    }
                case "--compressed":
                    {
                        CompressedSizeQuery? q = (next ?? "").ToLowerInvariant() switch
                        {
                            "auto" => CompressedSizeQuery.Auto,
                            "gated" => CompressedSizeQuery.Gated,
                            "wof" => CompressedSizeQuery.WofOnly,
                            "never" => CompressedSizeQuery.Never,
                            _ => null,
                        };
                        if (q == null) return Fail(out error, "--compressed auto|gated|wof|never");
                        o.DirSettings = o.DirSettings with { CompressedSize = q.Value };
                        break;
                    }
                case "--no-dedup":
                case "--every-link":
                    o.NoDedup = true;
                    takes = false;
                    break;
                case "--show-meta":
                    o.ShowMeta = true;
                    takes = false;
                    break;
                case "--memory":
                    o.Memory = true;
                    takes = false;
                    break;
                case "--alloc":
                    o.Memory = true;
                    o.Alloc = true;
                    takes = false;
                    break;
                case "--keep":
                    o.Keep = true;
                    takes = false;
                    break;
                case "--no-release":
                    o.NoRelease = true;
                    takes = false;
                    break;
                default:
                    return Fail(out error, "unknown option " + a);
            }
            if (takes) i++;
        }
        return o;
    }

    private static BenchOptions? Fail(out string error, string message)
    {
        error = message;
        return null;
    }

    private static bool TryInt(string? s, int min, out int value) =>
        int.TryParse(s, NumberStyles.Integer, Inv, out value) && value >= min;

    private static bool TryEngine(string? s, out EngineChoice e)
    {
        switch ((s ?? "").ToLowerInvariant())
        {
            case "dir": e = EngineChoice.Dir; return true;
            case "reference": case "ref": e = EngineChoice.Reference; return true;
            case "mft": e = EngineChoice.Mft; return true;
            case "auto": e = EngineChoice.Auto; return true;
            default: e = EngineChoice.Dir; return false;
        }
    }

    /// <summary>A shallow copy (elevated-check derives per-step options from the command line).</summary>
    public BenchOptions Clone() => (BenchOptions)MemberwiseClone();

    /// <summary>Scan options shared by every command.</summary>
    public ScanOptions ScanOptions(bool countLinksOnce) => new()
    {
        ThreadCount = Threads,
        CountHardLinksOnce = countLinksOnce,
        ShowNtfsMetadata = ShowMeta,
        ReleaseMemoryAfterScan = !NoRelease,
    };
}

/// <summary>Builds engine lists for <see cref="ScanRunner"/>.</summary>
internal static class EngineFactory
{
    public static string Name(EngineChoice c) => c switch
    {
        EngineChoice.Dir => "dir",
        EngineChoice.Reference => "reference",
        EngineChoice.Mft => "mft",
        _ => "auto",
    };

    /// <summary>True when the MFT engine can run here (elevated, local NTFS).</summary>
    public static bool MftUsable(VolumeInfo volume) =>
        Privileges.IsElevated && volume.IsNtfs && volume.IsLocal && volume.DevicePath != null;

    /// <summary>
    /// Engine list for <paramref name="choice"/>. <c>mft</c> has no fallback (a failure must be visible);
    /// <c>auto</c> is MFT with a Dir fallback when <see cref="MftUsable"/>, else Dir.
    /// </summary>
    public static IReadOnlyList<IScanEngine> Create(EngineChoice choice, VolumeInfo volume, DirEngineSettings dirSettings) => choice switch
    {
        EngineChoice.Reference => [new ReferenceWalker()],
        EngineChoice.Mft => [new MftScanEngine()],
        EngineChoice.Auto when MftUsable(volume) => [new MftScanEngine(), new DirScanEngine(dirSettings)],
        _ => [new DirScanEngine(dirSettings)],
    };

    public static ScanEngineKind Kind(EngineChoice c) => c switch
    {
        EngineChoice.Dir => ScanEngineKind.Dir,
        EngineChoice.Reference => ScanEngineKind.Reference,
        EngineChoice.Mft => ScanEngineKind.Mft,
        _ => ScanEngineKind.Auto,
    };
}
