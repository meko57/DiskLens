
using System.Text.Json;
using Microsoft.Win32;

namespace DiskLens.Setup.Core.Registry;

/// <summary>
/// In-memory fake of HKCU, optionally persisted to a JSON file (<c>--test-root</c> uses <c>&lt;root&gt;\registry.json</c>).
/// Key paths and value names are case-insensitive, like the real registry. Every mutation rewrites the file.
/// </summary>
public sealed class FileRegistry : IRegistry
{
    private readonly object _gate = new();
    private readonly string? _file;
    private readonly Dictionary<string, Dictionary<string, RegValue>> _keys = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="file">Backing JSON file (loaded when it exists), or null for a purely in-memory registry.</param>
    public FileRegistry(string? file = null)
    {
        _file = file;
        if (file != null && File.Exists(file)) Load(file);
    }

    public string? FilePath => _file;

    /// <summary>All key paths (for test assertions).</summary>
    public IReadOnlyList<string> AllKeys
    {
        get { lock (_gate) return [.. _keys.Keys.Order(StringComparer.OrdinalIgnoreCase)]; }
    }

    public bool KeyExists(string key)
    {
        key = Norm(key);
        lock (_gate) return _keys.ContainsKey(key) || _keys.Keys.Any(k => IsChild(k, key));
    }

    public IReadOnlyList<RegValue>? GetValues(string key)
    {
        key = Norm(key);
        lock (_gate)
        {
            if (_keys.TryGetValue(key, out var values)) return [.. values.Values];
            return _keys.Keys.Any(k => IsChild(k, key)) ? [] : null;
        }
    }

    public RegValue? GetValue(string key, string name)
    {
        key = Norm(key);
        lock (_gate) return _keys.TryGetValue(key, out var values) && values.TryGetValue(name, out var v) ? v : null;
    }

    public void SetValue(string key, RegValue value)
    {
        Validate(value);
        key = Norm(key);
        lock (_gate)
        {
            GetOrCreate(key)[value.Name] = value;
            Save();
        }
    }

    public void CreateKey(string key)
    {
        key = Norm(key);
        lock (_gate)
        {
            GetOrCreate(key);
            Save();
        }
    }

    public void DeleteTree(string key)
    {
        key = Norm(key);
        lock (_gate)
        {
            var doomed = _keys.Keys.Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase) || IsChild(k, key)).ToList();
            if (doomed.Count == 0) return;
            foreach (string k in doomed) _keys.Remove(k);
            Save();
        }
    }

    public IReadOnlyList<string> GetSubKeyNames(string key)
    {
        key = Norm(key);
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (string k in _keys.Keys)
            {
                if (!IsChild(k, key)) continue;
                string rest = k[(key.Length + 1)..];
                int slash = rest.IndexOf('\\', StringComparison.Ordinal);
                names.Add(slash < 0 ? rest : rest[..slash]);
            }
        }
        return [.. names];
    }

    private Dictionary<string, RegValue> GetOrCreate(string key)
    {
        if (!_keys.TryGetValue(key, out var values))
        {
            values = new Dictionary<string, RegValue>(StringComparer.OrdinalIgnoreCase);
            _keys[key] = values;
        }
        return values;
    }

    private static bool IsChild(string candidate, string parent) =>
        candidate.Length > parent.Length + 1 && candidate[parent.Length] == '\\' &&
        candidate.StartsWith(parent, StringComparison.OrdinalIgnoreCase);

    private static string Norm(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return key.Trim('\\');
    }

    private static void Validate(RegValue v)
    {
        bool ok = v.Kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => v.Data is string,
            RegistryValueKind.DWord => v.Data is int,
            RegistryValueKind.QWord => v.Data is long,
            RegistryValueKind.MultiString => v.Data is string[],
            RegistryValueKind.Binary => v.Data is byte[],
            _ => false,
        };
        if (!ok) throw new ArgumentException("Unsupported registry value " + v.Name + " (" + v.Kind + ").", nameof(v));
    }

    private void Save()
    {
        if (_file == null) return;
        var doc = new FileRegistryDocument();
        foreach (var kv in _keys.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var values = new SortedDictionary<string, FileRegistryValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in kv.Value.Values) values[v.Name] = ToDto(v);
            doc.Keys[kv.Key] = values;
        }
        string? dir = Path.GetDirectoryName(_file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = _file + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(doc, SetupJsonContext.Default.FileRegistryDocument));
        File.Move(tmp, _file, overwrite: true);
    }

    private void Load(string file)
    {
        var doc = JsonSerializer.Deserialize(JsonInput.SkipBom(File.ReadAllBytes(file)), SetupJsonContext.Default.FileRegistryDocument)
                  ?? throw new InvalidDataException("Empty fake registry file.");
        foreach (var kv in doc.Keys)
        {
            var values = GetOrCreate(Norm(kv.Key));
            foreach (var v in kv.Value) values[v.Key] = FromDto(v.Key, v.Value);
        }
    }

    private static FileRegistryValue ToDto(RegValue v) => v.Kind switch
    {
        RegistryValueKind.String => new FileRegistryValue { Kind = "String", String = (string)v.Data },
        RegistryValueKind.ExpandString => new FileRegistryValue { Kind = "ExpandString", String = (string)v.Data },
        RegistryValueKind.DWord => new FileRegistryValue { Kind = "DWord", Number = (int)v.Data },
        RegistryValueKind.QWord => new FileRegistryValue { Kind = "QWord", Number = (long)v.Data },
        RegistryValueKind.MultiString => new FileRegistryValue { Kind = "MultiString", Strings = (string[])v.Data },
        _ => new FileRegistryValue { Kind = "Binary", String = Convert.ToBase64String((byte[])v.Data) },
    };

    private static RegValue FromDto(string name, FileRegistryValue d) => d.Kind switch
    {
        "String" => new RegValue(name, RegistryValueKind.String, d.String ?? ""),
        "ExpandString" => new RegValue(name, RegistryValueKind.ExpandString, d.String ?? ""),
        "DWord" => new RegValue(name, RegistryValueKind.DWord, checked((int)(d.Number ?? 0))),
        "QWord" => new RegValue(name, RegistryValueKind.QWord, d.Number ?? 0),
        "MultiString" => new RegValue(name, RegistryValueKind.MultiString, d.Strings ?? []),
        "Binary" => new RegValue(name, RegistryValueKind.Binary, Convert.FromBase64String(d.String ?? "")),
        _ => throw new InvalidDataException("Unknown value kind '" + d.Kind + "' in " + name),
    };
}

/// <summary>JSON shape of <see cref="FileRegistry"/>: key path → value name → value.</summary>
public sealed class FileRegistryDocument
{
    public SortedDictionary<string, SortedDictionary<string, FileRegistryValue>> Keys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class FileRegistryValue
{
    public string Kind { get; set; } = "String";
    public string? String { get; set; }
    public long? Number { get; set; }
    public string[]? Strings { get; set; }
}
