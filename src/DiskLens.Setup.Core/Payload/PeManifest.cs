using System.Text;
using DiskLens.Setup.Core.Interop;

namespace DiskLens.Setup.Core.Payload;

/// <summary>Reads the embedded application manifest (RT_MANIFEST, id 1) of an executable without running it.</summary>
public static unsafe class PeManifest
{
    private const int RT_MANIFEST = 24;
    private const int CREATEPROCESS_MANIFEST_RESOURCE_ID = 1;

    public static string? TryRead(string exePath)
    {
        nint module = Native.LoadLibraryEx(Path.GetFullPath(exePath), 0, Native.LOAD_LIBRARY_AS_DATAFILE | Native.LOAD_LIBRARY_AS_IMAGE_RESOURCE);
        if (module == 0) return null;
        try
        {
            nint res = Native.FindResource(module, CREATEPROCESS_MANIFEST_RESOURCE_ID, RT_MANIFEST);
            if (res == 0) return null;
            uint size = Native.SizeofResource(module, res);
            nint data = Native.LoadResource(module, res);
            if (size == 0 || data == 0) return null;
            byte* p = (byte*)Native.LockResource(data);
            if (p == null) return null;
            var span = new ReadOnlySpan<byte>(p, (int)size);
            if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) span = span[3..];
            return Encoding.UTF8.GetString(span);
        }
        finally
        {
            Native.FreeLibrary(module);
        }
    }

    /// <summary>The manifest facts the setup relies on; returns the missing ones (empty = all present).</summary>
    public static List<string> CheckSetupManifest(string? xml)
    {
        var missing = new List<string>();
        if (xml == null) { missing.Add("RT_MANIFEST resource"); return missing; }
        void Need(string text, string what)
        {
            if (!xml.Contains(text, StringComparison.OrdinalIgnoreCase)) missing.Add(what);
        }
        Need("level=\"asInvoker\"", "requestedExecutionLevel asInvoker");
        Need("PerMonitorV2", "dpiAwareness PerMonitorV2");
        Need("<longPathAware", "longPathAware");
        Need("{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}", "supportedOS Windows 10/11");
        Need("Microsoft.Windows.Common-Controls", "Common-Controls 6.0 dependency");
        return missing;
    }
}
