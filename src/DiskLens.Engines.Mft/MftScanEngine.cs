using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.Engines.Mft;

/// <summary>
/// NTFS MFT engine (plan §2a): elevated + local NTFS only. Captures the USN position, reads the whole MFT with
/// overlapped unbuffered I/O, parses it in parallel and builds the full volume tree; <see cref="NodeStore.ScanRoot"/>
/// points at the requested folder. Any validation failure throws before the store is published, so
/// <see cref="ScanRunner"/> falls back to the next engine.
/// </summary>
public sealed class MftScanEngine : IScanEngine
{
    /// <summary>Reason keys returned by <see cref="CanScan"/> (localized by the App).</summary>
    public static class Reasons
    {
        public const string NotElevated = "Mft.NotElevated";
        public const string NotNtfs = "Mft.NotNtfs";
        public const string NotLocal = "Mft.NotLocal";
        public const string NoDevicePath = "Mft.NoDevicePath";
    }

    /// <summary>Distance (bytes of USN) the live replay starts before NextUsn, to repair cache-vs-disk staleness.</summary>
    public const long UsnReplayMargin = 8L * 1024 * 1024;

    public string Name => "MFT";

    public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(volume);
        reason = null;
        if (!Privileges.IsElevated) reason = Reasons.NotElevated;
        else if (!volume.IsNtfs) reason = Reasons.NotNtfs;
        else if (!volume.IsLocal) reason = Reasons.NotLocal;
        else if (volume.DevicePath == null) reason = Reasons.NoDevicePath;
        return reason == null;
    }

    public async Task RunAsync(ScanSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        var request = session.Request;
        var volume = session.Volume;
        var settings = MftScanSettings.From(request.Options);
        Privileges.TryEnable(Privileges.Backup);

        using var reader = MftVolumeReader.Open(volume);

        // Journal position first: everything after it is replayed by the live watcher.
        if (MftVolumeReader.TryQueryUsnJournal(reader.ControlHandle, out var usn, out _))
        {
            session.UsnJournalId = usn.JournalId;
            session.StartUsn = Math.Max(usn.FirstUsn, usn.NextUsn - UsnReplayMargin);
        }

        var vd = reader.VolumeData;
        var extents = reader.ResolveMftExtents(out _);
        var layout = MftLayout.Create(vd.BytesPerFileRecordSegment, vd.BytesPerCluster, vd.BytesPerSector, vd.MftValidDataLength, extents);
        session.TotalHint = layout.RecordCount;
        session.SetPhase(ScanPhase.ReadingMft);

        using var fetcher = new MftFileRecordReader(reader.ControlHandle, vd.BytesPerFileRecordSegment);
        var source = new HandleByteSource(reader.DataHandle);
        var (store, _) = await MftScanCore.ScanAsync(source, layout, volume.RootPath, settings, fetcher, session, ct).ConfigureAwait(false);
        try
        {
            store.Volume = volume;
            store.EngineName = Name;
            store.CountHardLinksOnce = settings.CountHardLinksOnce;
            store.ScanRoot = ResolveScanRoot(store, request.RootPath);
        }
        catch
        {
            store.Dispose();
            throw;
        }
        session.PublishStore(store);
    }

    /// <summary>Node of <paramref name="rootPath"/> in a whole-volume store (junction/SUBST targets are resolved once).</summary>
    internal static uint ResolveScanRoot(NodeStore store, string rootPath)
    {
        var resolver = new PathResolver(store);
        uint node = resolver.Resolve(rootPath);
        // A junction / directory symlink is an empty directory in the MFT: its content lives at the target.
        if (IsUsableRoot(store, node)) return node;
        string final = PathNormalizer.ResolveFinalPath(rootPath);
        if (!string.Equals(final, rootPath, StringComparison.OrdinalIgnoreCase))
        {
            node = resolver.Resolve(final);
            if (IsUsableRoot(store, node)) return node;
        }
        throw new MftValidationException("The scan target was not found in the MFT: " + rootPath);
    }

    private static bool IsUsableRoot(NodeStore store, uint node) =>
        node != NodeStore.None && store.IsDir(node) &&
        !(store.GetFlags(node).Has(NodeFlags.Reparse) && store.ReparseTags.TryGetValue(node, out uint tag) && ReparseTag.IsNameSurrogate(tag));
}
