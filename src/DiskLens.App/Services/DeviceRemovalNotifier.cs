using DiskLens.App.Interop;
using DiskLens.Core.Interop;
using DiskLens.Core.Scanning;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.App.Services;

/// <summary>
/// Device-removal support (plan §3 "Cihaz çıkarma"): one <c>RegisterDeviceNotification(DBT_DEVTYP_HANDLE)</c> per
/// watched volume, on a handle to the volume's root directory owned by the main window. On
/// <c>DBT_DEVICEQUERYREMOVE</c> our own handle is closed and <see cref="QueryRemove"/> lets the owner stop scans and
/// close the live watcher's handles, so the eject can proceed; <c>DBT_DEVICEQUERYREMOVEFAILED</c> reopens and
/// re-registers (the old notification handle belongs to the closed file handle) and raises
/// <see cref="QueryRemoveFailed"/>; <c>DBT_DEVICEREMOVECOMPLETE</c> forgets the volume.
/// </summary>
internal sealed unsafe class DeviceRemovalNotifier : IDisposable
{
    private sealed class Registration(VolumeInfo volume)
    {
        public VolumeInfo Volume { get; } = volume;
        public SafeFileHandle? Handle;
        public nint Notify;
    }

    private readonly Func<nint> _window;
    private readonly List<Registration> _registrations = [];
    private bool _disposed;

    /// <param name="window">Handle of the window that receives WM_DEVICECHANGE.</param>
    public DeviceRemovalNotifier(Func<nint> window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _window = window;
    }

    /// <summary>The device is about to be removed: release every handle on it now (UI thread).</summary>
    public event Action<VolumeInfo>? QueryRemove;

    /// <summary>The removal was vetoed: the device stays (UI thread).</summary>
    public event Action<VolumeInfo>? QueryRemoveFailed;

    /// <summary>The device is gone (UI thread).</summary>
    public event Action<VolumeInfo>? RemoveComplete;

    public IReadOnlyList<VolumeInfo> Volumes => _registrations.Select(r => r.Volume).ToList();

    /// <summary>Notification handle of registration <paramref name="index"/> (tests build WM_DEVICECHANGE payloads with it).</summary>
    internal nint NotifyHandleOf(int index) => _registrations[index].Notify;

    /// <summary>Whether registration <paramref name="index"/> currently holds its volume handle (tests).</summary>
    internal bool HoldsHandle(int index) => _registrations[index].Handle is { IsInvalid: false, IsClosed: false };

    /// <summary>Watches exactly <paramref name="volumes"/> (local ones; duplicates by volume identity are merged).</summary>
    public void Track(IEnumerable<VolumeInfo?> volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        if (_disposed) return;
        var wanted = new List<VolumeInfo>();
        foreach (var v in volumes)
        {
            if (v == null || !v.IsLocal || string.IsNullOrEmpty(v.RootPath)) continue;
            if (!wanted.Exists(w => EngineSelector.SameVolume(w, v))) wanted.Add(v);
        }
        for (int i = _registrations.Count - 1; i >= 0; i--)
        {
            if (wanted.Exists(w => EngineSelector.SameVolume(w, _registrations[i].Volume))) continue;
            Close(_registrations[i], unregister: true);
            _registrations.RemoveAt(i);
        }
        foreach (var v in wanted)
        {
            if (_registrations.Exists(r => EngineSelector.SameVolume(r.Volume, v))) continue;
            var reg = new Registration(v);
            if (Open(reg)) _registrations.Add(reg);
        }
    }

    /// <summary>Handles WM_DEVICECHANGE; returns true when the message was for one of our registrations.</summary>
    public bool HandleMessage(ref Message m)
    {
        if (m.Msg != User32Ex.WM_DEVICECHANGE || m.LParam == 0) return false;
        int evt = (int)(long)m.WParam;
        if (evt is not (User32Ex.DBT_DEVICEQUERYREMOVE or User32Ex.DBT_DEVICEQUERYREMOVEFAILED or User32Ex.DBT_DEVICEREMOVEPENDING or User32Ex.DBT_DEVICEREMOVECOMPLETE))
            return false;
        var hdr = (DEV_BROADCAST_HDR*)m.LParam;
        if (hdr->dbch_devicetype != User32Ex.DBT_DEVTYP_HANDLE) return false;
        var h = (DEV_BROADCAST_HANDLE*)m.LParam;
        var reg = _registrations.Find(r => r.Notify != 0 && r.Notify == h->dbch_hdevnotify);
        if (reg == null) return false;
        switch (evt)
        {
            case User32Ex.DBT_DEVICEQUERYREMOVE:
                // Our handle would veto the removal: close it, but keep the notification to hear the outcome.
                CloseHandle(reg);
                QueryRemove?.Invoke(reg.Volume);
                m.Result = 1; // TRUE: grant the request
                return true;
            case User32Ex.DBT_DEVICEQUERYREMOVEFAILED:
                Close(reg, unregister: true);
                if (!Open(reg)) _registrations.Remove(reg);
                QueryRemoveFailed?.Invoke(reg.Volume);
                return true;
            default:
                Close(reg, unregister: true);
                _registrations.Remove(reg);
                if (evt == User32Ex.DBT_DEVICEREMOVECOMPLETE) RemoveComplete?.Invoke(reg.Volume);
                else QueryRemove?.Invoke(reg.Volume); // REMOVEPENDING without a query (surprise removal)
                return true;
        }
    }

    private bool Open(Registration reg)
    {
        nint hwnd = _window();
        if (hwnd == 0) return false;
        string root = reg.Volume.RootPath.EndsWith('\\') ? reg.Volume.RootPath : reg.Volume.RootPath + "\\";
        var handle = Kernel32.CreateFile(PathNormalizer.ToExtended(root), NtAccess.ReadAttributes, NtAccess.ShareAll, 0,
            NtAccess.OpenExisting, NtAccess.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return false;
        }
        var filter = new DEV_BROADCAST_HANDLE
        {
            dbch_size = (uint)sizeof(DEV_BROADCAST_HANDLE),
            dbch_devicetype = User32Ex.DBT_DEVTYP_HANDLE,
            dbch_handle = handle.DangerousGetHandle(),
        };
        nint notify = User32Ex.RegisterDeviceNotification(hwnd, &filter, User32Ex.DEVICE_NOTIFY_WINDOW_HANDLE);
        if (notify == 0)
        {
            handle.Dispose();
            return false;
        }
        reg.Handle = handle;
        reg.Notify = notify;
        return true;
    }

    private static void CloseHandle(Registration reg)
    {
        reg.Handle?.Dispose();
        reg.Handle = null;
    }

    private static void Close(Registration reg, bool unregister)
    {
        CloseHandle(reg);
        if (unregister && reg.Notify != 0)
        {
            User32Ex.UnregisterDeviceNotification(reg.Notify);
            reg.Notify = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var r in _registrations) Close(r, unregister: true);
        _registrations.Clear();
    }
}
