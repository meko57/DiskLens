using Microsoft.Win32;

namespace DiskLens.Setup.Core.Registry;

/// <summary>A registry value (String, ExpandString, DWord, QWord, MultiString or Binary).</summary>
public sealed record RegValue(string Name, RegistryValueKind Kind, object Data)
{
    public static RegValue String(string name, string value) => new(name, RegistryValueKind.String, value);

    public static RegValue DWord(string name, int value) => new(name, RegistryValueKind.DWord, value);

    public string? AsString => Data as string;

    public bool Equals(RegValue? other)
    {
        if (other is null || !string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase) || Kind != other.Kind) return false;
        return (Data, other.Data) switch
        {
            (string a, string b) => string.Equals(a, b, StringComparison.Ordinal),
            (int a, int b) => a == b,
            (long a, long b) => a == b,
            (string[] a, string[] b) => a.SequenceEqual(b, StringComparer.Ordinal),
            (byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b),
            _ => false,
        };
    }

    public override int GetHashCode() => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Name), Kind);
}

/// <summary>
/// HKEY_CURRENT_USER, addressed by key paths relative to HKCU (for example <c>Software\Classes\Drive\shell\DiskLens</c>).
/// The real implementation is <see cref="WindowsRegistry"/>; tests and <c>--test-root</c> use <see cref="FileRegistry"/>.
/// </summary>
public interface IRegistry
{
    bool KeyExists(string key);

    /// <summary>All values of <paramref name="key"/>, or null when the key does not exist.</summary>
    IReadOnlyList<RegValue>? GetValues(string key);

    RegValue? GetValue(string key, string name);

    /// <summary>Creates the key (and its parents) when needed.</summary>
    void SetValue(string key, RegValue value);

    /// <summary>Creates an (empty) key when it does not exist.</summary>
    void CreateKey(string key);

    /// <summary>Deletes the key and all its subkeys; no-op when missing.</summary>
    void DeleteTree(string key);

    IReadOnlyList<string> GetSubKeyNames(string key);
}

public static class RegistryExtensions
{
    public static string? GetString(this IRegistry registry, string key, string name) => registry.GetValue(key, name)?.Data as string;

    /// <summary>Snapshot of a key and its whole subtree (relative subkey path → values); null when the key is missing.</summary>
    public static Dictionary<string, IReadOnlyList<RegValue>>? Snapshot(this IRegistry registry, string key)
    {
        var values = registry.GetValues(key);
        if (values == null) return null;
        var result = new Dictionary<string, IReadOnlyList<RegValue>>(StringComparer.OrdinalIgnoreCase) { [""] = values };
        foreach (string sub in registry.GetSubKeyNames(key))
        {
            var child = registry.Snapshot(key + "\\" + sub);
            if (child == null) continue;
            foreach (var kv in child) result[kv.Key.Length == 0 ? sub : sub + "\\" + kv.Key] = kv.Value;
        }
        return result;
    }

    /// <summary>Restores a <see cref="Snapshot"/> exactly (null snapshot = the key did not exist).</summary>
    public static void Restore(this IRegistry registry, string key, Dictionary<string, IReadOnlyList<RegValue>>? snapshot)
    {
        registry.DeleteTree(key);
        if (snapshot == null) return;
        foreach (var kv in snapshot)
        {
            string path = kv.Key.Length == 0 ? key : key + "\\" + kv.Key;
            if (kv.Value.Count == 0) registry.CreateKey(path);
            foreach (var v in kv.Value) registry.SetValue(path, v);
        }
    }
}
