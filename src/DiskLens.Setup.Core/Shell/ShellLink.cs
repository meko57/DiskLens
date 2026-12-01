using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using DiskLens.Setup.Core.Interop;

namespace DiskLens.Setup.Core.Shell;

/// <summary>Creates and reads .lnk shortcuts.</summary>
public interface IShortcutService
{
    void Create(string linkPath, string targetPath, string workingDirectory, string iconPath, int iconIndex, string description);

    /// <summary>The target path stored in the shortcut, or null when it cannot be read.</summary>
    string? TryGetTarget(string linkPath);
}

/// <summary>
/// Shell link via <c>IShellLinkW</c> + <c>IPersistFile</c> using source-generated COM (<see cref="GeneratedComInterfaceAttribute"/>
/// and <see cref="StrategyBasedComWrappers"/>): works in the trimmed setup where built-in COM interop is disabled.
/// </summary>
public sealed unsafe class ShellLinkShortcutService : IShortcutService
{
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly StrategyBasedComWrappers Wrappers = new();
    private const uint STGM_READ = 0;
    private const uint SLGP_RAWPATH = 0x4;

    public void Create(string linkPath, string targetPath, string workingDirectory, string iconPath, int iconIndex, string description)
    {
        using var com = new ComScope();
        WithLink(obj =>
        {
            var link = (IShellLinkW)obj;
            Check(link.SetPath(targetPath), "SetPath");
            Check(link.SetWorkingDirectory(workingDirectory), "SetWorkingDirectory");
            Check(link.SetIconLocation(iconPath, iconIndex), "SetIconLocation");
            Check(link.SetDescription(description), "SetDescription");
            string? dir = Path.GetDirectoryName(linkPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Check(((IPersistFile)obj).Save(linkPath, 1), "IPersistFile.Save");
        });
    }

    public string? TryGetTarget(string linkPath)
    {
        if (!File.Exists(linkPath)) return null;
        using var com = new ComScope();
        string? result = null;
        try
        {
            WithLink(obj =>
            {
                if (((IPersistFile)obj).Load(linkPath, STGM_READ) < 0) return;
                var link = (IShellLinkW)obj;
                char[] buffer = new char[32768];
                fixed (char* p = buffer)
                {
                    if (link.GetPath(p, buffer.Length, 0, SLGP_RAWPATH) != 0) return;
                    string raw = new(p);
                    result = raw.Length == 0 ? null : Environment.ExpandEnvironmentVariables(raw);
                }
            });
        }
        catch (COMException)
        {
            return null;
        }
        return result;
    }

    private static void WithLink(Action<object> action)
    {
        Guid clsid = ClsidShellLink;
        Guid iid = IidShellLinkW;
        int hr = Native.CoCreateInstance(in clsid, 0, Native.CLSCTX_INPROC_SERVER, in iid, out nint ppv);
        Check(hr, "CoCreateInstance(ShellLink)");
        object obj;
        try { obj = Wrappers.GetOrCreateObjectForComInstance(ppv, CreateObjectFlags.UniqueInstance); }
        finally { Marshal.Release(ppv); }
        try { action(obj); }
        finally { ((ComObject)obj).FinalRelease(); }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException(what + " failed", hr);
    }

    /// <summary>Initializes COM (MTA) on the calling thread when it is not yet initialized; balanced on dispose.</summary>
    private readonly ref struct ComScope
    {
        private readonly bool _uninit;

        public ComScope()
        {
            int hr = Native.CoInitializeEx(0, Native.COINIT_MULTITHREADED);
            _uninit = hr >= 0; // S_OK or S_FALSE must be balanced; RPC_E_CHANGED_MODE (already STA) must not
        }

        public void Dispose()
        {
            if (_uninit) Native.CoUninitialize();
        }
    }
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("000214F9-0000-0000-C000-000000000046")]
internal unsafe partial interface IShellLinkW
{
    [PreserveSig] int GetPath(char* pszFile, int cch, nint pfd, uint fFlags);
    [PreserveSig] int GetIDList(out nint ppidl);
    [PreserveSig] int SetIDList(nint pidl);
    [PreserveSig] int GetDescription(char* pszName, int cch);
    [PreserveSig] int SetDescription(string pszName);
    [PreserveSig] int GetWorkingDirectory(char* pszDir, int cch);
    [PreserveSig] int SetWorkingDirectory(string pszDir);
    [PreserveSig] int GetArguments(char* pszArgs, int cch);
    [PreserveSig] int SetArguments(string pszArgs);
    [PreserveSig] int GetHotkey(out ushort pwHotkey);
    [PreserveSig] int SetHotkey(ushort wHotkey);
    [PreserveSig] int GetShowCmd(out int piShowCmd);
    [PreserveSig] int SetShowCmd(int iShowCmd);
    [PreserveSig] int GetIconLocation(char* pszIconPath, int cch, out int piIcon);
    [PreserveSig] int SetIconLocation(string pszIconPath, int iIcon);
    [PreserveSig] int SetRelativePath(string pszPathRel, uint dwReserved);
    [PreserveSig] int Resolve(nint hwnd, uint fFlags);
    [PreserveSig] int SetPath(string pszFile);
}

[GeneratedComInterface]
[Guid("0000010C-0000-0000-C000-000000000046")]
internal partial interface IPersist
{
    [PreserveSig] int GetClassID(out Guid pClassID);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("0000010B-0000-0000-C000-000000000046")]
internal partial interface IPersistFile : IPersist
{
    [PreserveSig] int IsDirty();
    [PreserveSig] int Load(string pszFileName, uint dwMode);
    [PreserveSig] int Save(string pszFileName, int fRemember);
    [PreserveSig] int SaveCompleted(string pszFileName);
    [PreserveSig] int GetCurFile(out nint ppszFileName);
}
