using DiskLens.Setup.Core.Text;

namespace DiskLens.Setup.Core;

/// <summary>Process exit codes of DiskLensSetup.exe / Uninstall.exe (documented in the usage text and README).</summary>
public enum SetupExitCode
{
    Ok = 0,
    Error = 1,
    Cancelled = 2,
    AppRunning = 3,
    CorruptPayload = 4,
    NotEnoughSpace = 5,
    InvalidTargetDir = 6,
    AnotherInstanceRunning = 7,
    DowngradeRefused = 8,
    InvalidArguments = 9,
    NotInstalled = 10,
}

/// <summary>An expected setup failure: carries the exit code and a localizable message.</summary>
public sealed class SetupException : Exception
{
    /// <param name="sizes">
    /// Byte counts appended to <paramref name="args"/> as placeholders; they are formatted per language when the
    /// message is shown (Turkish decimal comma), not when the exception is thrown.
    /// </param>
    public SetupException(SetupExitCode code, StringId messageId, string[] args, StringId? reasonId = null, string? detail = null, Exception? inner = null,
        long[]? sizes = null)
        : base(BuildMessage(messageId, args, sizes, reasonId, detail), inner)
    {
        Code = code;
        MessageId = messageId;
        Args = args;
        Sizes = sizes ?? [];
        ReasonId = reasonId;
        Detail = detail;
    }

    public SetupException() : this(SetupExitCode.Error, StringId.ErrorGeneric, [""]) { }

    public SetupException(string message) : this(SetupExitCode.Error, StringId.ErrorGeneric, [message]) { }

    public SetupException(string message, Exception innerException)
        : this(SetupExitCode.Error, StringId.ErrorGeneric, [message], inner: innerException) { }

    public SetupExitCode Code { get; }
    public StringId MessageId { get; }
    public IReadOnlyList<string> Args { get; }
    public IReadOnlyList<long> Sizes { get; }
    public StringId? ReasonId { get; }

    /// <summary>Technical detail for the log (never shown as the main message).</summary>
    public string? Detail { get; }

    public static SetupException Corrupt(string detail, Exception? inner = null) =>
        new(SetupExitCode.CorruptPayload, StringId.ErrorCorrupt, [], detail: detail, inner: inner);

    public static SetupException InvalidDir(string path, StringId reason, string? detail = null) =>
        new(SetupExitCode.InvalidTargetDir, StringId.ErrorInvalidDir, [path], reason, detail);

    /// <summary>The user-facing message in <paramref name="lang"/>.</summary>
    public string Describe(SetupLanguage lang) => Compose(lang, MessageId, Args, Sizes, ReasonId);

    private static string Compose(SetupLanguage lang, StringId id, IReadOnlyList<string> args, IReadOnlyList<long>? sizes, StringId? reason)
    {
        var all = new List<string>(args);
        if (sizes != null) foreach (long s in sizes) all.Add(SizeFormat.Format(s, lang));
        if (reason is StringId r) all.Add(Strings.Get(lang, r));
        return Strings.Format(lang, id, [.. all]);
    }

    private static string BuildMessage(StringId id, string[] args, long[]? sizes, StringId? reason, string? detail)
    {
        string text = Compose(SetupLanguage.English, id, args, sizes, reason);
        return detail == null ? text : text + " [" + detail + "]";
    }
}
