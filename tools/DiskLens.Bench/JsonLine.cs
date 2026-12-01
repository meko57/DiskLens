using System.Globalization;
using System.Text;

namespace DiskLens.Bench;

/// <summary>
/// One JSON object written as a single line (invariant culture, no reflection). Values are kept as raw JSON text so a
/// caller (elevated-check) can read a field back with <see cref="TryGet"/>.
/// </summary>
internal sealed class JsonLine
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly List<KeyValuePair<string, string>> _fields = new(24);

    public JsonLine Num(string key, long value) => Raw(key, value.ToString(Inv));

    public JsonLine Num(string key, ulong value) => Raw(key, value.ToString(Inv));

    /// <summary>A floating-point value (rounded by <paramref name="format"/>); NaN/infinity become null.</summary>
    public JsonLine Dbl(string key, double value, string format = "0.###") =>
        Raw(key, double.IsFinite(value) ? value.ToString(format, Inv) : "null");

    public JsonLine Bool(string key, bool value) => Raw(key, value ? "true" : "false");

    public JsonLine Str(string key, string? value) => Raw(key, value == null ? "null" : Quote(value));

    public JsonLine Obj(string key, JsonLine value) => Raw(key, value.ToString());

    public JsonLine Raw(string key, string json)
    {
        _fields.Add(new(key, json));
        return this;
    }

    /// <summary>Raw JSON text of <paramref name="key"/> (strings keep their quotes).</summary>
    public bool TryGet(string key, out string json)
    {
        foreach (var kv in _fields)
        {
            if (string.Equals(kv.Key, key, StringComparison.Ordinal))
            {
                json = kv.Value;
                return true;
            }
        }
        json = "";
        return false;
    }

    public long GetLong(string key, long fallback = 0) =>
        TryGet(key, out string s) && long.TryParse(s, NumberStyles.Integer, Inv, out long v) ? v : fallback;

    public double GetDouble(string key, double fallback = double.NaN) =>
        TryGet(key, out string s) && double.TryParse(s, NumberStyles.Float, Inv, out double v) ? v : fallback;

    public bool GetBool(string key) => TryGet(key, out string s) && string.Equals(s, "true", StringComparison.Ordinal);

    public override string ToString()
    {
        var sb = new StringBuilder(256);
        sb.Append('{');
        for (int i = 0; i < _fields.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(Quote(_fields[i].Key)).Append(':').Append(_fields[i].Value);
        }
        return sb.Append('}').ToString();
    }

    public void Print() => Console.WriteLine(ToString());

    public static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                // Control characters, and everything outside ASCII: the line must survive any console code page
                // (Turkish consoles default to OEM 857) and unpaired surrogates in NTFS names stay representable.
                case < ' ' or > '~': sb.Append("\\u").Append(((int)c).ToString("x4", Inv)); break;
                default: sb.Append(c); break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>Prints <c>{"error":...}</c> (plus an optional hint) and returns <paramref name="exitCode"/>.</summary>
    public static int Error(string error, int exitCode, string? hint = null)
    {
        var j = new JsonLine().Str("error", error);
        if (hint != null) j.Str("hint", hint);
        j.Print();
        return exitCode;
    }
}

/// <summary>Small statistics helpers for repeated measurements.</summary>
internal static class Stats
{
    public static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return double.NaN;
        var a = values.ToArray();
        Array.Sort(a);
        int m = a.Length / 2;
        return a.Length % 2 == 1 ? a[m] : (a[m - 1] + a[m]) / 2;
    }

    public static double Min(IReadOnlyList<double> values) => values.Count == 0 ? double.NaN : values.Min();

    public static double Max(IReadOnlyList<double> values) => values.Count == 0 ? double.NaN : values.Max();
}
