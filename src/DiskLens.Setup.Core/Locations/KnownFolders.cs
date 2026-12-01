using System.Runtime.InteropServices;
using DiskLens.Setup.Core.Interop;

namespace DiskLens.Setup.Core.Locations;

/// <summary>
/// <c>SHGetKnownFolderPath</c> wrappers. Known folders follow redirection (OneDrive Known Folder Move, Group Policy),
/// unlike hard-coded %USERPROFILE% paths. KF_FLAG_DONT_VERIFY: the path is returned even when the folder does not
/// exist yet (UserProgramFiles is created on first install).
/// </summary>
public static class KnownFolders
{
    public static readonly Guid UserProgramFiles = new("5CD7AEE2-2219-4A67-B85D-6C9CE15660CB");
    public static readonly Guid Programs = new("A77F5D77-2E2B-44C3-A6A2-ABA601054A51");
    public static readonly Guid Desktop = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    public static readonly Guid RoamingAppData = new("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D");
    public static readonly Guid LocalAppData = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
    public static readonly Guid Profile = new("5E6C858F-0E22-4760-9AFE-EA3317B67173");
    public static readonly Guid Documents = new("FDD39AD0-238F-46AF-ADB4-6C85480369C7");
    public static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B");
    public static readonly Guid Windows = new("F38BF404-1D43-42F2-9305-67DE0B28FC23");
    public static readonly Guid ProgramFiles = new("905E63B6-C1BF-494E-B29C-65B732D3D21A");
    public static readonly Guid ProgramFilesX86 = new("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E");
    public static readonly Guid ProgramData = new("62AB5D82-FDC1-4DC3-A9DD-070D1D495D97");
    public static readonly Guid Public = new("DFDF76A2-C82A-4D63-906A-5644AC457385");

    public static string? TryGet(Guid id)
    {
        int hr = Native.SHGetKnownFolderPath(in id, Native.KF_FLAG_DONT_VERIFY, 0, out nint p);
        try
        {
            if (hr < 0 || p == 0) return null;
            string? s = Marshal.PtrToStringUni(p);
            return string.IsNullOrEmpty(s) ? null : s;
        }
        finally
        {
            if (p != 0) Native.CoTaskMemFree(p);
        }
    }

    public static string Get(Guid id, Func<string> fallback) => TryGet(id) ?? fallback();
}
