using DiskLens.App.Localization;
using DiskLens.Live;

namespace DiskLens.App.Services;

/// <summary>
/// Localized texts for <see cref="LiveFallbackReason"/> (status bar tooltip, live info notice). Live's
/// <see cref="LiveUpdateService.Notice"/> is English diagnostic text and is only appended to them.
/// </summary>
internal static class LiveNotices
{
    /// <summary>
    /// The string of <paramref name="reason"/>; null for <see cref="LiveFallbackReason.None"/>. A value this build does not
    /// know yet gets the generic <see cref="S.LiveFallbackOther"/>, so the UI never shows a raw enum name (a test requires
    /// every known value to have its own text).
    /// </summary>
    public static S? KeyOf(LiveFallbackReason reason) => reason switch
    {
        LiveFallbackReason.None => null,
        LiveFallbackReason.JournalUnavailable => S.LiveFallbackJournal,
        LiveFallbackReason.NoFrnMap => S.LiveFallbackNoFrn,
        LiveFallbackReason.AttachFailed => S.LiveFallbackAttach,
        _ => S.LiveFallbackOther,
    };

    /// <summary>The localized text for <paramref name="reason"/> (null for none), with Live's <paramref name="notice"/>.</summary>
    public static string? Text(LiveFallbackReason reason, string? notice) => KeyOf(reason) switch
    {
        null => null,
        S.LiveFallbackJournal => Loc.T(S.LiveFallbackJournal) + (string.IsNullOrEmpty(notice) ? "" : " (" + notice + ")"),
        S.LiveFallbackAttach => Loc.F(S.LiveFallbackAttach, notice ?? ""),
        S.LiveFallbackOther => Loc.F(S.LiveFallbackOther, string.IsNullOrEmpty(notice) ? reason.ToString() : notice),
        S key => Loc.T(key),
    };
}
