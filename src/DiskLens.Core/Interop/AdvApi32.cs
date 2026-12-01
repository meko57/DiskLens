using System.Runtime.InteropServices;

namespace DiskLens.Core.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct LUID
{
    public uint LowPart;
    public int HighPart;
}

[StructLayout(LayoutKind.Sequential)]
public struct LUID_AND_ATTRIBUTES
{
    public LUID Luid;
    public uint Attributes;
}

[StructLayout(LayoutKind.Sequential)]
public struct TOKEN_PRIVILEGES
{
    public uint PrivilegeCount;
    public LUID_AND_ATTRIBUTES Privilege0;
}

public static unsafe partial class AdvApi32
{
    private const string Lib = "advapi32.dll";

    public const uint TokenAdjustPrivileges = 0x20;
    public const uint TokenQuery = 0x8;
    public const uint SePrivilegeEnabled = 0x2;

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport(Lib, EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int LookupPrivilegeValue(string? systemName, string name, out LUID luid);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int AdjustTokenPrivileges(
        nint tokenHandle, int disableAllPrivileges, TOKEN_PRIVILEGES* newState,
        uint bufferLength, nint previousState, nint returnLength);
}
