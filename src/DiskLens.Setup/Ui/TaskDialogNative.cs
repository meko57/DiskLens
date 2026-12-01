using System.Runtime.InteropServices;

namespace DiskLens.Setup.Ui;

/// <summary>
/// TASKDIALOGCONFIG. commctrl.h declares it between <c>#include &lt;pshpack1.h&gt;</c> and <c>poppack.h</c>, so it is
/// BYTE-PACKED even on x64: 160 bytes on x64 (a test checks the size and key offsets).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct TASKDIALOGCONFIG
{
    public uint cbSize;
    public nint hwndParent;
    public nint hInstance;
    public uint dwFlags;
    public uint dwCommonButtons;
    public char* pszWindowTitle;
    /// <summary>Union hMainIcon / pszMainIcon (a MAKEINTRESOURCE id such as TD_WARNING_ICON without TDF_USE_HICON_MAIN).</summary>
    public nint hMainIcon;
    public char* pszMainInstruction;
    public char* pszContent;
    public uint cButtons;
    public TASKDIALOG_BUTTON* pButtons;
    public int nDefaultButton;
    public uint cRadioButtons;
    public TASKDIALOG_BUTTON* pRadioButtons;
    public int nDefaultRadioButton;
    public char* pszVerificationText;
    public char* pszExpandedInformation;
    public char* pszExpandedControlText;
    public char* pszCollapsedControlText;
    public nint hFooterIcon;
    public char* pszFooter;
    public delegate* unmanaged<nint, uint, nuint, nint, nint, int> pfCallback;
    public nint lpCallbackData;
    public uint cxWidth;
}

/// <summary>TASKDIALOG_BUTTON, also byte-packed: 12 bytes on x64.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct TASKDIALOG_BUTTON
{
    public int nButtonID;
    public char* pszButtonText;
}

internal static unsafe partial class TaskDialogNative
{
    public const int ExpectedConfigSizeX64 = 160;
    public const int ExpectedButtonSizeX64 = 12;

    // Flags
    public const uint TDF_ALLOW_DIALOG_CANCELLATION = 0x0008;
    public const uint TDF_VERIFICATION_FLAG_CHECKED = 0x0100;
    public const uint TDF_SHOW_PROGRESS_BAR = 0x0200;
    public const uint TDF_CALLBACK_TIMER = 0x0800;
    public const uint TDF_CAN_BE_MINIMIZED = 0x8000;

    // Icons (MAKEINTRESOURCEW(-1..-4))
    public const nint TD_WARNING_ICON = 0xFFFF;
    public const nint TD_ERROR_ICON = 0xFFFE;
    public const nint TD_INFORMATION_ICON = 0xFFFD;

    // Notifications
    public const uint TDN_CREATED = 0;
    public const uint TDN_NAVIGATED = 1;
    public const uint TDN_BUTTON_CLICKED = 2;
    public const uint TDN_TIMER = 4;
    public const uint TDN_DESTROYED = 5;
    public const uint TDN_VERIFICATION_CLICKED = 8;

    // Messages
    private const uint WM_USER = 0x0400;
    public const uint TDM_NAVIGATE_PAGE = WM_USER + 101;
    public const uint TDM_CLICK_BUTTON = WM_USER + 102;
    public const uint TDM_SET_PROGRESS_BAR_STATE = WM_USER + 104;
    public const uint TDM_SET_PROGRESS_BAR_RANGE = WM_USER + 105;
    public const uint TDM_SET_PROGRESS_BAR_POS = WM_USER + 106;
    public const uint TDM_SET_ELEMENT_TEXT = WM_USER + 108;
    public const uint TDM_ENABLE_BUTTON = WM_USER + 111;

    public const nuint TDE_CONTENT = 0;
    public const nuint TDE_MAIN_INSTRUCTION = 3;

    public const int IDCANCEL = 2;
    public const int IDRETRY = 4;

    public const int S_OK = 0;
    public const int S_FALSE = 1;

    public const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;

    [LibraryImport("comctl32.dll")]
    public static partial int TaskDialogIndirect(TASKDIALOGCONFIG* config, int* button, int* radioButton, int* verificationChecked);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial nint SendMessage(nint hwnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    public static partial int PostMessage(nint hwnd, uint msg, nuint wParam, nint lParam);

    public const uint WM_SETICON = 0x0080;
    public const nuint ICON_SMALL = 0, ICON_BIG = 1;

    /// <summary>Extracts the exe's first icon group at the system large and small sizes (null-terminated UTF-16 path).</summary>
    [LibraryImport("shell32.dll", EntryPoint = "ExtractIconExW")]
    public static partial uint ExtractIconEx(char* file, int index, nint* large, nint* small, uint icons);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetDefaultDllDirectories(uint directoryFlags);
}
