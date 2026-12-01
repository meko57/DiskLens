using DiskLens.App.Localization;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Engines.Mft;

namespace DiskLens.App.Services;

/// <summary>
/// The ONLY place where scan engine instances are created. The order comes from <see cref="EngineSelector.Choose"/>:
/// <c>[MftScanEngine, DirScanEngine, ReferenceWalker]</c> (elevated, local NTFS, root or depth-1 target, or a forced
/// MFT request that can run) or <c>[DirScanEngine, ReferenceWalker]</c>. <see cref="ScanRunner"/> moves to the next
/// engine when one throws before publishing a store. Re-rooting a complete MFT store (no scan at all) is decided before
/// a scan is started, by the main window through <see cref="EngineSelector.TryResolveReRoot"/>.
/// </summary>
internal static class EngineCatalog
{
    /// <summary>Set from <c>--inject-fault scan</c>: a failing engine is put first to exercise the fallback path.</summary>
    public static bool InjectScanFault { get; set; }

    /// <summary>Test seam for the elevation fact (null = <see cref="Privileges.IsElevated"/>).</summary>
    internal static bool? ElevatedOverride { get; set; }

    public static bool IsElevated => ElevatedOverride ?? Privileges.IsElevated;

    public static EngineChoice Choose(ScanRequest request, VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(volume);
        return EngineSelector.Choose(request.Engine, IsElevated, volume, request.RootPath);
    }

    public static IReadOnlyList<IScanEngine> CreateEngines(ScanRequest request, VolumeInfo volume) =>
        CreateEngines(Choose(request, volume));

    /// <summary>Test seam: replaces the engines of every scan (null = the engines of the choice).</summary>
    internal static Func<EngineChoice, IReadOnlyList<IScanEngine>>? EnginesOverride { get; set; }

    public static IReadOnlyList<IScanEngine> CreateEngines(EngineChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        if (EnginesOverride is { } custom) return custom(choice);
        var list = new List<IScanEngine>(4);
        if (InjectScanFault) list.Add(new FaultInjectingEngine());
        foreach (var kind in choice.Engines)
        {
            list.Add(kind switch
            {
                ScanEngineKind.Mft => new MftScanEngine(),
                ScanEngineKind.Dir => new DirScanEngine(),
                _ => new ReferenceWalker(),
            });
        }
        return list;
    }

    /// <summary>Throws before publishing a store so <see cref="ScanRunner"/> falls back to the next engine.</summary>
    private sealed class FaultInjectingEngine : IScanEngine
    {
        public string Name => "InjectedFault";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public Task RunAsync(ScanSession session, CancellationToken ct) =>
            throw new InvalidOperationException("Injected scan fault (--inject-fault scan).");
    }
}

/// <summary>
/// Localizes engine names, <see cref="MftScanEngine.Reasons"/> keys and the engines' English notices. The runner's
/// <see cref="ScanSession.Notice"/> is <c>"Engine: text | Engine: text"</c> (one part per engine that could not scan).
/// </summary>
internal static class EngineNotices
{
    public static string EngineDisplayName(string? engine) => engine switch
    {
        "MFT" => Loc.T(S.EngineMft),
        "Dir" => Loc.T(S.EngineDir),
        "Reference" => Loc.T(S.EngineReference),
        null or "" => "—",
        _ => engine,
    };

    /// <summary>Localized text for a reason key or a known engine message; unknown texts are returned unchanged.</summary>
    public static string Reason(string? text) => text switch
    {
        MftScanEngine.Reasons.NotElevated => Loc.T(S.ReasonMftNotElevated),
        MftScanEngine.Reasons.NotNtfs => Loc.T(S.ReasonMftNotNtfs),
        MftScanEngine.Reasons.NotLocal => Loc.T(S.ReasonMftNotLocal),
        MftScanEngine.Reasons.NoDevicePath => Loc.T(S.ReasonMftNoDevicePath),
        "Directory not found." => Loc.T(S.NoticeDirNotFound),
        "Out of memory: the scan stopped early (partial results)." => Loc.T(S.NoticeOutOfMemory),
        null => "",
        // The directory engine's DirectoryNotFoundException ("Directory not found: <path>") when it falls back.
        _ when text.StartsWith(DirNotFoundPrefix, StringComparison.Ordinal) => Loc.T(S.NoticeDirNotFound) + " (" + text[DirNotFoundPrefix.Length..] + ")",
        _ => text,
    };

    private const string DirNotFoundPrefix = "Directory not found: ";

    /// <summary>Localizes a whole <see cref="ScanSession.Notice"/>.</summary>
    public static string Localize(string? notice)
    {
        if (string.IsNullOrEmpty(notice)) return "";
        var parts = notice.Split(" | ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var outParts = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            int colon = part.IndexOf(": ", StringComparison.Ordinal);
            string engine = colon > 0 ? part[..colon] : "";
            if (colon > 0 && engine is "MFT" or "Dir" or "Reference" or "InjectedFault")
                outParts.Add(Loc.F(S.NoticeEngineFailed, EngineDisplayName(engine), Reason(part[(colon + 2)..])));
            else
                outParts.Add(Reason(part));
        }
        return string.Join(" · ", outParts);
    }
}
