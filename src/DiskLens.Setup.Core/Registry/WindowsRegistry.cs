using Microsoft.Win32;

namespace DiskLens.Setup.Core.Registry;

/// <summary>The real HKEY_CURRENT_USER (64-bit view; the setup is x64).</summary>
public sealed class WindowsRegistry : IRegistry
{
    public bool KeyExists(string key)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
        return k != null;
    }

    public IReadOnlyList<RegValue>? GetValues(string key)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
        if (k == null) return null;
        var list = new List<RegValue>();
        foreach (string name in k.GetValueNames())
        {
            var v = Read(k, name);
            if (v != null) list.Add(v);
        }
        return list;
    }

    public RegValue? GetValue(string key, string name)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
        return k == null ? null : Read(k, name);
    }

    public void SetValue(string key, RegValue value)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key, writable: true);
        k.SetValue(value.Name, value.Data, value.Kind);
    }

    public void CreateKey(string key)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key, writable: true);
    }

    public void DeleteTree(string key) => Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);

    public IReadOnlyList<string> GetSubKeyNames(string key)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
        return k?.GetSubKeyNames() ?? [];
    }

    private static RegValue? Read(RegistryKey k, string name)
    {
        object? data = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (data == null) return null;
        var kind = k.GetValueKind(name);
        return kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString or RegistryValueKind.DWord or RegistryValueKind.QWord
                or RegistryValueKind.MultiString or RegistryValueKind.Binary => new RegValue(name, kind, data),
            _ => null,
        };
    }
}
