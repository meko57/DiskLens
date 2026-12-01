using System.Runtime.InteropServices;

namespace DiskLens.App.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct SCROLLINFO
{
    public uint cbSize;
    public uint fMask;
    public int nMin;
    public int nMax;
    public uint nPage;
    public int nPos;
    public int nTrackPos;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SHFILEINFOW
{
    public nint hIcon;
    public int iIcon;
    public uint dwAttributes;
    public fixed char szDisplayName[260];
    public fixed char szTypeName[80];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SHSTOCKICONINFO
{
    public uint cbSize;
    public nint hIcon;
    public int iSysImageIndex;
    public int iIcon;
    public fixed char szPath[260];
}

/// <summary>x64 layout of SHFILEOPSTRUCTW (natural alignment; pshpack1 applies to 32-bit only).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SHFILEOPSTRUCTW
{
    public nint hwnd;
    public uint wFunc;
    public char* pFrom;
    public char* pTo;
    public ushort fFlags;
    public int fAnyOperationsAborted;
    public nint hNameMappings;
    public char* lpszProgressTitle;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SECURITY_ATTRIBUTES
{
    public uint nLength;
    public void* lpSecurityDescriptor;
    public int bInheritHandle;
}

internal static unsafe partial class User32
{
    private const string Lib = "user32.dll";

    public const int WM_HSCROLL = 0x0114;
    public const int WM_VSCROLL = 0x0115;
    public const int WM_MOUSEHWHEEL = 0x020E;
    public const int WM_XBUTTONUP = 0x020C;
    public const int WM_SETTINGCHANGE = 0x001A;

    public const int WS_VSCROLL = 0x00200000;
    public const int WS_HSCROLL = 0x00100000;

    public const int SB_HORZ = 0;
    public const int SB_VERT = 1;

    public const int SB_LINEUP = 0;
    public const int SB_LINEDOWN = 1;
    public const int SB_PAGEUP = 2;
    public const int SB_PAGEDOWN = 3;
    public const int SB_THUMBPOSITION = 4;
    public const int SB_THUMBTRACK = 5;
    public const int SB_TOP = 6;
    public const int SB_BOTTOM = 7;

    public const uint SIF_RANGE = 0x1;
    public const uint SIF_PAGE = 0x2;
    public const uint SIF_POS = 0x4;
    public const uint SIF_DISABLENOSCROLL = 0x8;
    public const uint SIF_TRACKPOS = 0x10;
    public const uint SIF_ALL = 0x17;

    public const int SW_SHOWNORMAL = 1;
    public const int SW_RESTORE = 9;

    [LibraryImport(Lib)]
    public static partial int SetScrollInfo(nint hwnd, int nBar, SCROLLINFO* lpsi, int redraw);

    [LibraryImport(Lib)]
    public static partial int GetScrollInfo(nint hwnd, int nBar, SCROLLINFO* lpsi);

    [LibraryImport(Lib)]
    public static partial int SetForegroundWindow(nint hwnd);

    [LibraryImport(Lib)]
    public static partial int AllowSetForegroundWindow(uint processId);

    [LibraryImport(Lib)]
    public static partial int ShowWindow(nint hwnd, int cmdShow);

    [LibraryImport(Lib)]
    public static partial int IsIconic(nint hwnd);

    [LibraryImport(Lib)]
    public static partial int DestroyIcon(nint hIcon);
}

internal static unsafe partial class Shell32
{
    private const string Lib = "shell32.dll";

    public const uint SHGFI_SMALLICON = 0x1;
    public const uint SHGFI_USEFILEATTRIBUTES = 0x10;
    public const uint SHGFI_ICON = 0x100;
    public const uint SHGFI_TYPENAME = 0x400;
    public const uint SHGFI_SYSICONINDEX = 0x4000;

    public const uint SIID_SHIELD = 77;
    public const uint SHGSI_ICON = 0x100;
    public const uint SHGSI_SMALLICON = 0x1;

    public const uint FO_DELETE = 3;
    public const ushort FOF_NOCONFIRMATION = 0x10;
    public const ushort FOF_ALLOWUNDO = 0x40;
    public const ushort FOF_WANTNUKEWARNING = 0x4000;

    public const uint SHOP_FILEPATH = 0x2;

    [LibraryImport(Lib, EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint SHGetFileInfo(string path, uint fileAttributes, SHFILEINFOW* psfi, uint cbFileInfo, uint flags);

    [LibraryImport(Lib)]
    public static partial int SHGetStockIconInfo(uint siid, uint flags, SHSTOCKICONINFO* psii);

    [LibraryImport(Lib, EntryPoint = "ShellExecuteW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint ShellExecute(nint hwnd, string? operation, string file, string? parameters, string? directory, int showCmd);

    [LibraryImport(Lib, EntryPoint = "ILCreateFromPathW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint ILCreateFromPath(string path);

    [LibraryImport(Lib)]
    public static partial void ILFree(nint pidl);

    [LibraryImport(Lib)]
    public static partial int SHOpenFolderAndSelectItems(nint pidlFolder, uint cidl, nint* apidl, uint flags);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHObjectProperties(nint hwnd, uint shopObjectType, string objectName, string? propertyPage);

    [LibraryImport(Lib, EntryPoint = "SHFileOperationW")]
    public static partial int SHFileOperation(SHFILEOPSTRUCTW* fileOp);
}

internal static partial class ComCtl32
{
    private const string Lib = "comctl32.dll";
    public const uint ILD_TRANSPARENT = 0x1;

    [LibraryImport(Lib)]
    public static partial int ImageList_Draw(nint himl, int i, nint hdcDst, int x, int y, uint style);

    [LibraryImport(Lib)]
    public static partial int ImageList_GetIconSize(nint himl, out int cx, out int cy);

    /// <summary>A new HICON (caller destroys it) copied out of the image list.</summary>
    [LibraryImport(Lib)]
    public static partial nint ImageList_GetIcon(nint himl, int i, uint flags);

    public const uint ILC_MASK = 0x1;
    public const uint ILC_COLOR32 = 0x20;

    [LibraryImport(Lib)]
    public static partial nint ImageList_Create(int cx, int cy, uint flags, int initial, int grow);

    /// <summary>Copies the icon into the list (<paramref name="i"/> = -1 appends); returns its index or -1.</summary>
    [LibraryImport(Lib)]
    public static partial int ImageList_ReplaceIcon(nint himl, int i, nint hicon);

    [LibraryImport(Lib)]
    public static partial int ImageList_Destroy(nint himl);
}

internal static unsafe partial class DwmApi
{
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [LibraryImport("dwmapi.dll")]
    public static partial int DwmSetWindowAttribute(nint hwnd, int attribute, void* value, int size);
}

internal static partial class UxTheme
{
    [LibraryImport("uxtheme.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SetWindowTheme(nint hwnd, string? subAppName, string? subIdList);
}

internal static unsafe partial class Kernel32Ex
{
    private const string Lib = "kernel32.dll";

    [LibraryImport(Lib)]
    public static partial nint GetCurrentThread();

    /// <summary>CPU cycles the thread has used, kernel and user (diagnostics; GetThreadTimes only has 15.6 ms resolution).</summary>
    [LibraryImport(Lib)]
    public static partial int QueryThreadCycleTime(nint thread, out ulong cycles);

    public static long CurrentThreadCycles() => QueryThreadCycleTime(GetCurrentThread(), out ulong c) != 0 ? (long)c : 0;

    /// <summary>Hard + soft page faults of the process so far (diagnostics).</summary>
    public static uint ProcessPageFaults()
    {
        var c = new PROCESS_MEMORY_COUNTERS_EX { cb = (uint)sizeof(PROCESS_MEMORY_COUNTERS_EX) };
        return K32GetProcessMemoryInfo(-1, &c, c.cb) != 0 ? c.PageFaultCount : 0;
    }

    [LibraryImport(Lib)]
    private static partial int K32GetProcessMemoryInfo(nint process, PROCESS_MEMORY_COUNTERS_EX* counters, uint cb);

    public const uint PIPE_ACCESS_INBOUND = 0x1;
    public const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    public const uint PIPE_TYPE_BYTE = 0x0;
    public const uint PIPE_READMODE_BYTE = 0x0;
    public const uint PIPE_WAIT = 0x0;
    public const uint PIPE_REJECT_REMOTE_CLIENTS = 0x8;
    public const uint PIPE_UNLIMITED_INSTANCES = 255;

    [LibraryImport(Lib, EntryPoint = "CreateNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBufferSize, uint inBufferSize, uint defaultTimeout, SECURITY_ATTRIBUTES* securityAttributes);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int GetNamedPipeServerProcessId(nint pipe, out uint serverProcessId);

    [LibraryImport(Lib)]
    public static partial nint LocalFree(nint mem);

    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [LibraryImport(Lib, SetLastError = true)]
    public static partial nint OpenProcess(uint desiredAccess, int inheritHandle, uint processId);

    [LibraryImport(Lib)]
    public static partial int CloseHandle(nint handle);

    [LibraryImport(Lib, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    public static partial int QueryFullProcessImageName(nint process, uint flags, char* exeName, ref uint size);
}

internal static unsafe partial class AdvApi32Ex
{
    public const uint TOKEN_QUERY = 0x0008;

    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out nint securityDescriptor, nint securityDescriptorSize);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    public static partial int OpenProcessToken(nint process, uint desiredAccess, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    public static partial int GetTokenInformation(nint token, int tokenInformationClass, void* information, uint length, out uint returnLength);
}
