using DiskLens.Setup.Core.Interop;

namespace DiskLens.Setup.Core.Text;

/// <summary>
/// UI language from <c>GetUserDefaultUILanguage</c> (the setup runs with InvariantGlobalization, so CultureInfo
/// cannot be used): Turkish when the primary language is LANG_TURKISH (0x1F), English otherwise.
/// </summary>
public static class LanguageDetector
{
    public const int LangTurkish = 0x1F;

    public static SetupLanguage FromLangId(ushort langId) => (langId & 0x3FF) == LangTurkish ? SetupLanguage.Turkish : SetupLanguage.English;

    public static SetupLanguage Detect() => FromLangId(Native.GetUserDefaultUILanguage());
}
