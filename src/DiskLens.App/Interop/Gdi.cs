using System.Runtime.InteropServices;

namespace DiskLens.App.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct BITMAPINFOHEADER
{
    public uint biSize;
    public int biWidth;
    public int biHeight;
    public ushort biPlanes;
    public ushort biBitCount;
    public uint biCompression;
    public uint biSizeImage;
    public int biXPelsPerMeter;
    public int biYPelsPerMeter;
    public uint biClrUsed;
    public uint biClrImportant;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RECT
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

/// <summary>DEV_BROADCAST_HANDLE (x64: 56 bytes; the name data is not used).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DEV_BROADCAST_HANDLE
{
    public uint dbch_size;
    public uint dbch_devicetype;
    public uint dbch_reserved;
    public nint dbch_handle;
    public nint dbch_hdevnotify;
    public Guid dbch_eventguid;
    public int dbch_nameoffset;
    public byte dbch_data0;
    public byte dbch_pad1;
    public byte dbch_pad2;
    public byte dbch_pad3;
}

/// <summary>DEV_BROADCAST_HDR (the common header of every WM_DEVICECHANGE payload).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DEV_BROADCAST_HDR
{
    public uint dbch_size;
    public uint dbch_devicetype;
    public uint dbch_reserved;
}

internal static unsafe partial class Gdi32
{
    private const string Lib = "gdi32.dll";

    public const uint DIB_RGB_COLORS = 0;
    public const uint BI_RGB = 0;
    public const uint SRCCOPY = 0x00CC0020;
    public const int COLORONCOLOR = 3;
    public const int HALFTONE = 4;
    public const int TRANSPARENT = 1;
    public const uint ETO_CLIPPED = 0x4;

    [LibraryImport(Lib)]
    public static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport(Lib)]
    public static partial int DeleteDC(nint hdc);

    [LibraryImport(Lib)]
    public static partial nint CreateDIBSection(nint hdc, BITMAPINFOHEADER* bmi, uint usage, void** bits, nint section, uint offset);

    [LibraryImport(Lib)]
    public static partial nint SelectObject(nint hdc, nint obj);

    [LibraryImport(Lib)]
    public static partial int DeleteObject(nint obj);

    [LibraryImport(Lib)]
    public static partial int StretchBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    [LibraryImport(Lib)]
    public static partial int SetStretchBltMode(nint hdc, int mode);

    [LibraryImport(Lib)]
    public static partial int SetDIBitsToDevice(nint hdc, int xDest, int yDest, uint w, uint h, int xSrc, int ySrc,
        uint startScan, uint lines, void* bits, BITMAPINFOHEADER* bmi, uint colorUse);

    [LibraryImport(Lib, EntryPoint = "ExtTextOutW")]
    public static partial int ExtTextOut(nint hdc, int x, int y, uint options, RECT* rect, char* text, uint count, int* dx);

    [LibraryImport(Lib)]
    public static partial uint SetTextColor(nint hdc, uint color);

    [LibraryImport(Lib)]
    public static partial int SetBkMode(nint hdc, int mode);

    [LibraryImport(Lib, EntryPoint = "GetCharWidth32W")]
    public static partial int GetCharWidth32(nint hdc, uint first, uint last, int* buffer);

    [LibraryImport(Lib)]
    public static partial int GdiFlush();

    /// <summary>0x00BBGGRR from a 0xAARRGGBB pixel value.</summary>
    public static uint ToColorRef(uint argb) => ((argb & 0xFF) << 16) | (argb & 0xFF00) | ((argb >> 16) & 0xFF);
}

/// <summary>PROCESS_MEMORY_COUNTERS_EX (x64: 80 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PROCESS_MEMORY_COUNTERS_EX
{
    public uint cb;
    public uint PageFaultCount;
    public nuint PeakWorkingSetSize;
    public nuint WorkingSetSize;
    public nuint QuotaPeakPagedPoolUsage;
    public nuint QuotaPagedPoolUsage;
    public nuint QuotaPeakNonPagedPoolUsage;
    public nuint QuotaNonPagedPoolUsage;
    public nuint PagefileUsage;
    public nuint PeakPagefileUsage;
    public nuint PrivateUsage;
}

internal static unsafe partial class ProcessMemory
{
    [LibraryImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    private static partial int GetProcessMemoryInfo(nint process, PROCESS_MEMORY_COUNTERS_EX* counters, uint cb);

    /// <summary>
    /// Working set, peak working set and private bytes of this process. Cheap, unlike <c>Process.PeakWorkingSet64</c>,
    /// which snapshots every process on the machine (a 40–50 ms UI stall when the trace was written).
    /// </summary>
    public static (long WorkingSet, long PeakWorkingSet, long Private) Query()
    {
        var c = new PROCESS_MEMORY_COUNTERS_EX { cb = (uint)sizeof(PROCESS_MEMORY_COUNTERS_EX) };
        if (GetProcessMemoryInfo(-1, &c, c.cb) == 0) return (Environment.WorkingSet, 0, 0);
        return ((long)c.WorkingSetSize, (long)c.PeakWorkingSetSize, (long)c.PrivateUsage);
    }

    public const uint MEM_COMMIT = 0x1000;
    public const uint MEM_IMAGE = 0x1000000;
    public const uint MEM_MAPPED = 0x40000;

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORY_BASIC_INFORMATION
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [LibraryImport("kernel32.dll")]
    public static partial nuint VirtualQuery(void* address, MEMORY_BASIC_INFORMATION* buffer, nuint length);

    /// <summary>On pages that are not locked this only removes them from the working set (and returns 0).</summary>
    [LibraryImport("kernel32.dll")]
    public static partial int VirtualUnlock(void* address, nuint size);
}

internal static unsafe partial class User32Ex
{
    private const string Lib = "user32.dll";

    public const int WM_DEVICECHANGE = 0x0219;
    public const int DBT_DEVICEQUERYREMOVE = 0x8001;
    public const int DBT_DEVICEQUERYREMOVEFAILED = 0x8002;
    public const int DBT_DEVICEREMOVEPENDING = 0x8003;
    public const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    public const uint DBT_DEVTYP_HANDLE = 6;
    public const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0;
    public const uint PW_RENDERFULLCONTENT = 0x2;

    [LibraryImport(Lib, EntryPoint = "RegisterDeviceNotificationW", SetLastError = true)]
    public static partial nint RegisterDeviceNotification(nint recipient, void* notificationFilter, uint flags);

    [LibraryImport(Lib)]
    public static partial int UnregisterDeviceNotification(nint handle);

    [LibraryImport(Lib)]
    public static partial int PrintWindow(nint hwnd, nint hdc, uint flags);
}
