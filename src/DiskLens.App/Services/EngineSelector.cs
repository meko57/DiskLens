using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Mft;

namespace DiskLens.App.Services;

/// <summary>Result of <see cref="EngineSelector.Choose"/>: the engine order (primary first, then fallbacks).</summary>
/// <param name="Engines">Engine kinds in fallback order.</param>
/// <param name="MftRequestedButUnavailable">The MFT engine was forced (<c>--engine mft</c> / setting) but cannot run.</param>
/// <param name="MftReason">Why MFT cannot run (a <see cref="MftScanEngine.Reasons"/> key), or null when it can.</param>
internal sealed record EngineChoice(IReadOnlyList<ScanEngineKind> Engines, bool MftRequestedButUnavailable, string? MftReason)
{
    public ScanEngineKind Primary => Engines[0];
}

/// <summary>
/// Pure engine-selection rules (plan §2c, design §3c). No I/O: every fact comes in as an argument, so the decisions
/// are unit-testable. <see cref="EngineCatalog"/> turns the choice into engine instances.
/// </summary>
internal static class EngineSelector
{
    /// <summary>
    /// <list type="bullet">
    /// <item>Forced MFT: MFT first (then Dir, Reference) when possible; otherwise Dir with
    /// <see cref="EngineChoice.MftRequestedButUnavailable"/> so the UI can offer the elevated restart.</item>
    /// <item>Forced Dir: Dir, then Reference. Forced Reference: Reference only.</item>
    /// <item>Auto: MFT when elevated, local NTFS and the target is the volume root or one level below it
    /// (<c>C:\</c>, <c>C:\Users</c>, <c>D:\Projects</c>); otherwise Dir. Reference is always the last resort.</item>
    /// </list>
    /// </summary>
    public static EngineChoice Choose(ScanEngineKind requested, bool elevated, VolumeInfo volume, string targetPath)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(targetPath);
        string? mftReason = MftUnavailableReason(elevated, volume);
        switch (requested)
        {
            case ScanEngineKind.Mft:
                return mftReason == null
                    ? new EngineChoice([ScanEngineKind.Mft, ScanEngineKind.Dir, ScanEngineKind.Reference], false, null)
                    : new EngineChoice([ScanEngineKind.Dir, ScanEngineKind.Reference], true, mftReason);
            case ScanEngineKind.Dir:
                return new EngineChoice([ScanEngineKind.Dir, ScanEngineKind.Reference], false, mftReason);
            case ScanEngineKind.Reference:
                return new EngineChoice([ScanEngineKind.Reference], false, mftReason);
            default:
                if (mftReason == null && IsRootOrDepthOne(targetPath, volume))
                    return new EngineChoice([ScanEngineKind.Mft, ScanEngineKind.Dir, ScanEngineKind.Reference], false, null);
                return new EngineChoice([ScanEngineKind.Dir, ScanEngineKind.Reference], false, mftReason);
        }
    }

    /// <summary>The same rule (and order) as <see cref="MftScanEngine.CanScan"/>; null when the MFT engine can run.</summary>
    public static string? MftUnavailableReason(bool elevated, VolumeInfo volume)
    {
        if (!elevated) return MftScanEngine.Reasons.NotElevated;
        if (!volume.IsNtfs) return MftScanEngine.Reasons.NotNtfs;
        if (!volume.IsLocal) return MftScanEngine.Reasons.NotLocal;
        if (volume.DevicePath == null) return MftScanEngine.Reasons.NoDevicePath;
        return null;
    }

    /// <summary>True for the volume root itself or a folder directly below it.</summary>
    public static bool IsRootOrDepthOne(string path, VolumeInfo volume)
    {
        string root = volume.RootPath.TrimEnd('\\');
        string p = path.TrimEnd('\\');
        if (string.Equals(p, root, StringComparison.OrdinalIgnoreCase)) return true;
        if (!p.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        return !p.AsSpan(root.Length + 1).Contains('\\');
    }

    // ---- re-root -----------------------------------------------------------------------------

    /// <summary>
    /// True when <paramref name="store"/> can answer a scan request without scanning: a complete whole-volume MFT store
    /// (finished scan, not stale) that is not being written, for an Auto/MFT request.
    /// </summary>
    public static bool IsReRootCandidate(NodeStore? store, bool scanning, ScanEngineKind requested) =>
        store != null && !scanning && !store.IsDisposed &&
        requested is ScanEngineKind.Auto or ScanEngineKind.Mft &&
        string.Equals(store.EngineName, "MFT", StringComparison.Ordinal) &&
        store.Phase == StorePhase.Complete && store.Volume != null;

    /// <summary>
    /// A re-root answers a request only from a store built with the same size semantics: hard links counted once, NTFS
    /// metadata shown and directory index space counted must match, and the UI language too (the synthetic
    /// "[Orphan files]" / "[NTFS metadata]" nodes are named in the language of the scan). Unknown build facts never match.
    /// </summary>
    public static bool SameBuild(ScanOptions? built, string? builtLanguage, ScanOptions requested, string language)
    {
        ArgumentNullException.ThrowIfNull(requested);
        return built != null &&
               built.CountHardLinksOnce == requested.CountHardLinksOnce &&
               built.ShowNtfsMetadata == requested.ShowNtfsMetadata &&
               built.IncludeDirIndexAllocation == requested.IncludeDirIndexAllocation &&
               string.Equals(builtLanguage, language, StringComparison.Ordinal);
    }

    /// <summary>Same volume: matching <c>\\?\Volume{GUID}\</c> paths, or (without GUIDs) the same serial number and root.</summary>
    public static bool SameVolume(VolumeInfo a, VolumeInfo b)
    {
        if (a.VolumeGuidPath != null && b.VolumeGuidPath != null)
            return string.Equals(a.VolumeGuidPath.TrimEnd('\\'), b.VolumeGuidPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        return a.SerialNumber != 0 && a.SerialNumber == b.SerialNumber &&
               string.Equals(a.RootPath.TrimEnd('\\'), b.RootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Re-root decision (plan §2a.6): the request for <paramref name="target"/> (on <paramref name="targetVolume"/>) is
    /// answered from <paramref name="store"/> when it is a re-root candidate on the same volume and the target resolves to
    /// a real directory in it — directly, or after resolving junctions/SUBST with <paramref name="resolveFinalPath"/>
    /// (a junction or mount point node itself is empty in the MFT). Caller holds the store's read lock.
    /// </summary>
    public static bool TryResolveReRoot(NodeStore? store, bool scanning, ScanEngineKind requested, string target,
        VolumeInfo? targetVolume, Func<string, string> resolveFinalPath, out uint node)
    {
        ArgumentNullException.ThrowIfNull(resolveFinalPath);
        node = NodeStore.None;
        if (!IsReRootCandidate(store, scanning, requested) || targetVolume == null || string.IsNullOrEmpty(target)) return false;
        if (!SameVolume(store!.Volume!, targetVolume)) return false;
        var resolver = new PathResolver(store);
        uint n = resolver.Resolve(target);
        if (IsUsableRoot(store, n)) { node = n; return true; }
        string final;
        try { final = resolveFinalPath(target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        if (string.Equals(final, target, StringComparison.OrdinalIgnoreCase)) return false;
        n = resolver.Resolve(final);
        if (!IsUsableRoot(store, n)) return false;
        node = n;
        return true;
    }

    /// <summary>A live directory that is neither a junction/symlink (name surrogate) nor a volume mount point.</summary>
    public static bool IsUsableRoot(NodeStore store, uint node)
    {
        if (node == NodeStore.None || node >= store.ReadableNodeCount || !store.IsLive(node) || !store.IsDir(node)) return false;
        var f = store.GetFlags(node);
        if (f.Has(NodeFlags.MountPoint)) return false;
        if (f.Has(NodeFlags.Reparse) && store.ReparseTags.TryGetValue(node, out uint tag) && ReparseTag.IsNameSurrogate(tag)) return false;
        return true;
    }
}
