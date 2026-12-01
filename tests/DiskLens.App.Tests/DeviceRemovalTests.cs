using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DiskLens.App.Interop;
using DiskLens.App.Services;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Tests;

/// <summary>
/// Device-removal plumbing with a real RegisterDeviceNotification(DBT_DEVTYP_HANDLE) on the temp folder's volume and
/// synthetic WM_DEVICECHANGE payloads (no device is ejected).
/// </summary>
public class DeviceRemovalTests
{
    private static unsafe Message DeviceChange(nint hwnd, int evt, nint notify, out nint payload)
    {
        payload = Marshal.AllocHGlobal(sizeof(DEV_BROADCAST_HANDLE));
        var h = (DEV_BROADCAST_HANDLE*)payload;
        *h = new DEV_BROADCAST_HANDLE
        {
            dbch_size = (uint)sizeof(DEV_BROADCAST_HANDLE),
            dbch_devicetype = User32Ex.DBT_DEVTYP_HANDLE,
            dbch_hdevnotify = notify,
        };
        return Message.Create(hwnd, User32Ex.WM_DEVICECHANGE, evt, payload);
    }

    [Fact]
    public void Query_remove_releases_and_query_remove_failed_reregisters()
    {
        TreemapControlTests.RunSta(() =>
        {
            Assert.Equal(56, Marshal.SizeOf<DEV_BROADCAST_HANDLE>()); // x64 layout
            using var form = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000), ShowInTaskbar = false };
            form.Show();
            using var notifier = new DeviceRemovalNotifier(() => form.Handle);
            var volume = VolumeInspector.Inspect(Path.GetTempPath());
            Assert.True(volume.IsLocal);
            notifier.Track([volume, volume, null]);
            Assert.Single(notifier.Volumes);
            Assert.True(notifier.HoldsHandle(0));

            VolumeInfo? removing = null, kept = null, gone = null;
            notifier.QueryRemove += v => removing = v;
            notifier.QueryRemoveFailed += v => kept = v;
            notifier.RemoveComplete += v => gone = v;

            var m = DeviceChange(form.Handle, User32Ex.DBT_DEVICEQUERYREMOVE, notifier.NotifyHandleOf(0), out nint p1);
            try
            {
                Assert.True(notifier.HandleMessage(ref m));
                Assert.Equal(1, (int)m.Result); // the removal is granted
            }
            finally { Marshal.FreeHGlobal(p1); }
            Assert.Same(volume, removing);
            Assert.False(notifier.HoldsHandle(0)); // our handle no longer vetoes the eject

            m = DeviceChange(form.Handle, User32Ex.DBT_DEVICEQUERYREMOVEFAILED, notifier.NotifyHandleOf(0), out nint p2);
            try { Assert.True(notifier.HandleMessage(ref m)); }
            finally { Marshal.FreeHGlobal(p2); }
            Assert.Same(volume, kept);
            Assert.Single(notifier.Volumes);
            Assert.True(notifier.HoldsHandle(0)); // reopened and registered again

            // Messages for other registrations or other device types are not ours.
            m = DeviceChange(form.Handle, User32Ex.DBT_DEVICEQUERYREMOVE, 12345, out nint p3);
            try { Assert.False(notifier.HandleMessage(ref m)); }
            finally { Marshal.FreeHGlobal(p3); }

            m = DeviceChange(form.Handle, User32Ex.DBT_DEVICEREMOVECOMPLETE, notifier.NotifyHandleOf(0), out nint p4);
            try { Assert.True(notifier.HandleMessage(ref m)); }
            finally { Marshal.FreeHGlobal(p4); }
            Assert.Same(volume, gone);
            Assert.Empty(notifier.Volumes);

            notifier.Track([volume]);
            Assert.Single(notifier.Volumes);
            notifier.Track([]);
            Assert.Empty(notifier.Volumes);
            form.Close();
        });
    }

    [Fact]
    public void Device_events_close_and_reopen_the_live_watcher_handles()
    {
        TreemapControlTests.RunSta(() =>
        {
            using var dir = new TempDir();
            File.WriteAllBytes(Path.Combine(dir.Path, "a.bin"), new byte[4096]);
            using var form = new Form { ShowInTaskbar = false };
            form.CreateControl();
            _ = form.Handle;
            var ui = SynchronizationContext.Current!;
            using var scan = new ScanController(ui);
            scan.Start(new ScanRequest { RootPath = dir.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.True(TreemapControlTests.PumpUntil(() => scan.Session?.Phase == ScanPhase.Complete && scan.Live == LiveMode.Watcher, 20_000),
                "live: " + scan.Live);
            var volume = scan.Session!.Volume;
            scan.OnDeviceQueryRemove(volume);
            Assert.True(TreemapControlTests.PumpUntil(() => scan.Live == LiveMode.Off, 5000), "handles closed → Off");
            scan.OnDeviceQueryRemoveFailed(volume);
            Assert.True(TreemapControlTests.PumpUntil(() => scan.Live == LiveMode.Watcher, 5000), "reopened → Watcher");
            // A different volume is not touched.
            scan.OnDeviceQueryRemove(volume with { VolumeGuidPath = @"\\?\Volume{00000000-0000-0000-0000-000000000001}\", RootPath = @"Q:\" });
            Application.DoEvents();
            Assert.Equal(LiveMode.Watcher, scan.Live);
        });
    }
}
