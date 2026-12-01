using System.Runtime.InteropServices;
using DiskLens.Core.Interop;

namespace DiskLens.Core.Scanning;

/// <summary>Process elevation and token privileges.</summary>
public static unsafe class Privileges
{
    public const string Backup = "SeBackupPrivilege";
    public const string Restore = "SeRestorePrivilege";
    public const string ManageVolume = "SeManageVolumePrivilege";

    /// <summary>True when running elevated (administrator token).</summary>
    public static bool IsElevated => Environment.IsPrivilegedProcess;

    /// <summary>Enables a privilege in the process token. Returns false if not held or on failure.</summary>
    public static bool TryEnable(string privilege)
    {
        if (AdvApi32.OpenProcessToken(Kernel32.GetCurrentProcess(), AdvApi32.TokenAdjustPrivileges | AdvApi32.TokenQuery, out nint token) == 0)
            return false;
        try
        {
            if (AdvApi32.LookupPrivilegeValue(null, privilege, out LUID luid) == 0) return false;
            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privilege0 = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = AdvApi32.SePrivilegeEnabled },
            };
            if (AdvApi32.AdjustTokenPrivileges(token, 0, &tp, (uint)sizeof(TOKEN_PRIVILEGES), 0, 0) == 0) return false;
            return Marshal.GetLastPInvokeError() == 0; // ERROR_NOT_ALL_ASSIGNED (1300) => not held
        }
        finally
        {
            Kernel32.CloseHandle(token);
        }
    }
}
