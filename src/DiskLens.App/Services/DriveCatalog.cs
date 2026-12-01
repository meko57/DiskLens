using DiskLens.Core.Scanning;

namespace DiskLens.App.Services;

/// <summary>One drive as shown on the start screen and in the drive dropdown.</summary>
internal sealed record DriveEntry
{
    public required string Root { get; init; }
    public string Label { get; init; } = "";
    public string FileSystem { get; init; } = "";
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public bool IsReady { get; init; }
    public DriveType Type { get; init; }
    public bool IsNtfs => string.Equals(FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);
    public bool IsLocalNtfs => IsNtfs && Type is DriveType.Fixed or DriveType.Removable;
    public double UsedFraction => TotalBytes > 0 ? Math.Clamp((TotalBytes - FreeBytes) / (double)TotalBytes, 0, 1) : 0;
}

/// <summary>
/// Reads <see cref="DriveInfo"/> off the UI thread (IsReady can block for seconds on optical/network drives); every
/// drive is queried in parallel and results are posted to the UI as they arrive.
/// </summary>
internal sealed class DriveCatalog
{
    private readonly SynchronizationContext _ui;
    private readonly Dictionary<string, DriveEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private int _refreshing;

    public DriveCatalog(SynchronizationContext ui) => _ui = ui;

    /// <summary>Current entries in drive-letter order (UI thread).</summary>
    public IReadOnlyList<DriveEntry> Entries => _entries.Values.OrderBy(e => e.Root, StringComparer.OrdinalIgnoreCase).ToList();

    public bool HasData { get; private set; }

    /// <summary>Raised on the UI thread whenever an entry was added or updated.</summary>
    public event Action? Updated;

    public void Refresh()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        Task.Run(() =>
        {
            string[] roots;
            try { roots = Environment.GetLogicalDrives(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { roots = []; }
            _ui.Post(_ =>
            {
                foreach (string r in roots)
                    if (!_entries.ContainsKey(r)) _entries[r] = new DriveEntry { Root = r };
                foreach (string stale in _entries.Keys.Except(roots, StringComparer.OrdinalIgnoreCase).ToList()) _entries.Remove(stale);
                HasData = true;
                Updated?.Invoke();
            }, null);
            int remaining = roots.Length;
            if (remaining == 0) Volatile.Write(ref _refreshing, 0);
            foreach (string root in roots)
            {
                Task.Run(() =>
                {
                    var entry = Query(root);
                    _ui.Post(_ => { _entries[root] = entry; Updated?.Invoke(); }, null);
                    if (Interlocked.Decrement(ref remaining) == 0) Volatile.Write(ref _refreshing, 0);
                });
            }
        });
    }

    private static DriveEntry Query(string root)
    {
        try
        {
            var di = new DriveInfo(root);
            var type = di.DriveType;
            if (!di.IsReady) return new DriveEntry { Root = root, Type = type };
            return new DriveEntry
            {
                Root = root,
                Type = type,
                IsReady = true,
                Label = di.VolumeLabel,
                FileSystem = di.DriveFormat,
                TotalBytes = di.TotalSize,
                FreeBytes = di.TotalFreeSpace,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new DriveEntry { Root = root };
        }
    }

    /// <summary>True when an elevated restart would let the MFT engine scan this target (local NTFS, root or depth 1).</summary>
    public static bool BenefitsFromElevation(string path, VolumeInfo? volume)
    {
        if (Privileges.IsElevated || volume == null || !volume.IsNtfs || !volume.IsLocal) return false;
        string root = volume.RootPath.TrimEnd('\\');
        string p = path.TrimEnd('\\');
        if (string.Equals(p, root, StringComparison.OrdinalIgnoreCase)) return true;
        if (!p.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        return !p.AsSpan(root.Length + 1).Contains('\\'); // depth 1
    }
}
