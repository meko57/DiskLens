using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiskLens.App.Localization;

[JsonSourceGenerationOptions(ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class LocJsonContext : JsonSerializerContext;

/// <summary>
/// Lightweight string table: <c>enum S</c> keys, embedded <c>en.json</c> / <c>tr.json</c>, English fallback,
/// runtime language switch via <see cref="Changed"/>. Not thread-safe for writes (UI thread only);
/// <see cref="T"/> may be called from any thread.
/// </summary>
internal static class Loc
{
    public const string Turkish = "tr";
    public const string English = "en";

    /// <summary>One selectable UI language: its table name, its own name in its own script, and its number/date culture.</summary>
    public readonly record struct LanguageInfo(string Code, string NativeName, string CultureName);

    /// <summary>
    /// Every UI language, in menu order. Each needs an embedded <c>{Code}.json</c> table; a missing key falls back to
    /// English. Left-to-right languages only (right-to-left layout is not implemented).
    /// </summary>
    public static readonly IReadOnlyList<LanguageInfo> Languages =
    [
        new(Turkish, "Türkçe", "tr-TR"),
        new(English, "English", "en-US"),
        new("es", "Español", "es-ES"),
        new("fr", "Français", "fr-FR"),
        new("zh", "简体中文", "zh-CN"),
        new("hi", "हिन्दी", "hi-IN"),
        new("pt", "Português (Brasil)", "pt-BR"),
    ];

    private static readonly int KeyCount = Enum.GetValues<S>().Length;
    private static string[] _english = [];
    private static string[] _current = [];
    private static bool _loaded;

    /// <summary>Current language code (one of <see cref="Languages"/>, e.g. "tr", "en", "es").</summary>
    public static string Language { get; private set; } = Turkish;

    /// <summary>Culture used for number and date formatting (tr-TR, en-US, es-ES, ...).</summary>
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Raised on the UI thread after <see cref="SetLanguage"/> changed the language.</summary>
    public static event Action? Changed;

    /// <summary>
    /// Picks the startup language: an explicit command-line or saved value wins; otherwise the Windows display
    /// language decides (a language this app has a table for, English for every other language).
    /// </summary>
    /// <param name="systemLanguage">System UI language name such as "es" or "zh-CN"; <see langword="null"/> reads the current UI culture.</param>
    public static string ResolveLanguage(string? commandLine, string? saved, string? systemLanguage = null)
    {
        string? pick = Normalize(commandLine) ?? Normalize(saved);
        if (pick != null) return pick;
        systemLanguage ??= CultureInfo.CurrentUICulture.Name;
        return Normalize(systemLanguage) ?? English;
    }

    /// <summary>
    /// Maps a language tag ("es", "es-MX", "zh_CN", "tr-TR") to the code of a supported language, or
    /// <see langword="null"/>. Traditional Chinese is not supported (the table is Simplified), so it is not matched.
    /// </summary>
    public static string? Normalize(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return null;
        lang = lang.Trim();
        int cut = lang.IndexOfAny(['-', '_']);
        string primary = cut < 0 ? lang : lang[..cut];
        foreach (var l in Languages)
        {
            if (!string.Equals(primary, l.Code, StringComparison.OrdinalIgnoreCase)) continue;
            if (l.Code == "zh" && IsTraditionalChinese(lang)) return null;
            return l.Code;
        }
        return null;
    }

    private static bool IsTraditionalChinese(string tag) =>
        tag.Contains("Hant", StringComparison.OrdinalIgnoreCase)
        || tag.EndsWith("-TW", StringComparison.OrdinalIgnoreCase)
        || tag.EndsWith("-HK", StringComparison.OrdinalIgnoreCase)
        || tag.EndsWith("-MO", StringComparison.OrdinalIgnoreCase);

    private static LanguageInfo Info(string code)
    {
        foreach (var l in Languages) if (l.Code == code) return l;
        return Languages[0];
    }

    public static void Initialize(string language)
    {
        EnsureLoaded();
        Apply(language);
    }

    public static void SetLanguage(string language)
    {
        string lang = Normalize(language) ?? Turkish;
        if (_loaded && string.Equals(lang, Language, StringComparison.Ordinal)) return;
        EnsureLoaded();
        Apply(lang);
        Changed?.Invoke();
    }

    public static string T(S key)
    {
        if (!_loaded) EnsureLoaded();
        int i = (int)key;
        string[] cur = _current;
        if ((uint)i < (uint)cur.Length && cur[i] != null) return cur[i];
        string[] en = _english;
        if ((uint)i < (uint)en.Length && en[i] != null) return en[i];
        return key.ToString();
    }

    /// <summary>Formats <paramref name="key"/> with the current culture.</summary>
    public static string F(S key, params object?[] args) => string.Format(Culture, T(key), args);

    /// <summary>
    /// Count-dependent text: <paramref name="one"/> when <paramref name="count"/> is 1 (English "1 error"), otherwise
    /// <paramref name="many"/> ("2 errors"). Turkish uses the same text for both.
    /// </summary>
    public static string Plural(long count, S many, S one, params object?[] args) => F(count == 1 ? one : many, args);

    /// <summary>Loads one embedded table (for tests): key name → text.</summary>
    public static Dictionary<string, string> LoadRaw(string language)
    {
        var asm = typeof(Loc).Assembly;
        string resource = "DiskLens.Localization." + language + ".json";
        using Stream? s = asm.GetManifestResourceStream(resource);
        if (s == null) return new Dictionary<string, string>(StringComparer.Ordinal);
        var map = JsonSerializer.Deserialize(s, LocJsonContext.Default.DictionaryStringString);
        return map ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _english = ToTable(LoadRaw(English));
        _current = _english;
        _loaded = true;
    }

    private static void Apply(string language)
    {
        string lang = Normalize(language) ?? Turkish;
        Language = lang;
        Culture = CultureInfo.GetCultureInfo(Info(lang).CultureName);
        _current = lang == English ? _english : ToTable(LoadRaw(lang));
    }

    private static string[] ToTable(Dictionary<string, string> map)
    {
        var table = new string[KeyCount];
        foreach (var kv in map)
        {
            if (Enum.TryParse(kv.Key, ignoreCase: false, out S key) && (int)key < KeyCount)
                table[(int)key] = kv.Value;
        }
        return table;
    }

    /// <summary>Assembly version string for About/crash reports.</summary>
    public static string AppVersion =>
        typeof(Loc).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Loc).Assembly.GetName().Version?.ToString() ?? "0.0";
}
