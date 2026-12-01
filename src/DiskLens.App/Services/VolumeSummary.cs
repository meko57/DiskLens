using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Services;

/// <summary>The volume summary of plan §7 / design §9.</summary>
internal static class VolumeSummary
{
    /// <summary>
    /// "Hesaplanmayan" (unaccounted) = Used − root Allocated, where Used = Total − Free: what the scan could not attribute
    /// to any file (NTFS metadata the scan does not show, inaccessible folders, VSS shadow storage, reserved storage).
    /// Only meaningful for a complete scan whose shown root is the volume root; null otherwise (a folder scan, a stopped
    /// or failed scan, a store from an earlier session). Never negative (ReFS block cloning can over-count Allocated).
    /// </summary>
    /// <param name="freeBytes">The volume's current free bytes (re-queried while live updates run).</param>
    public static long? Unaccounted(NodeStore? store, ScanSession? session, VolumeInfo? volume, long freeBytes)
    {
        if (store == null || session == null || volume == null || store.IsDisposed) return null;
        if (session.Phase != ScanPhase.Complete || !ReferenceEquals(session.Store, store)) return null;
        if (store.ScanRoot != NodeStore.RootNode || !IsVolumeRoot(store.RootPath, volume) || volume.TotalBytes <= 0) return null;
        long used = volume.TotalBytes - Math.Max(0, freeBytes);
        return Math.Max(0, used - store.GetTotalAlloc(NodeStore.RootNode));
    }

    private static bool IsVolumeRoot(string path, VolumeInfo volume) =>
        string.Equals(path.TrimEnd('\\'), volume.RootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
