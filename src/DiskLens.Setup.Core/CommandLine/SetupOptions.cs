using System.Globalization;
using DiskLens.Setup.Core.Text;

namespace DiskLens.Setup.Core.CommandLine;

/// <summary>One command-line problem, localizable (<see cref="SetupOptions.DescribeErrors"/>).</summary>
public sealed record OptionError(StringId Id, params string[] Args)
{
    public string Describe(SetupLanguage lang) => Strings.Format(lang, Id, Args);
}

/// <summary>
/// <code>
/// DiskLensSetup.exe [--silent|/S] [--dir &lt;path&gt;] [--desktop-shortcut|--no-desktop-shortcut] [--launch]
///                   [--allow-downgrade] [--lang tr|en] [--log &lt;file&gt;] [--test-root &lt;dir&gt;]
/// Uninstall.exe     [--silent|/S] [--remove-settings|--keep-settings] [--lang tr|en] [--log &lt;file&gt;] [--test-root &lt;dir&gt;]
/// internal:         --uninstall [--target &lt;dir&gt;] [--parent-pid &lt;pid&gt;]
/// </code>
/// </summary>
public sealed record SetupOptions
{
    public bool Silent { get; init; }
    public string? Dir { get; init; }
    public bool? DesktopShortcut { get; init; }
    public bool Launch { get; init; }
    public bool AllowDowngrade { get; init; }
    public SetupLanguage? Language { get; init; }
    public string? LogFile { get; init; }
    public string? TestRoot { get; init; }
    public bool? RemoveSettings { get; init; }
    public bool Uninstall { get; init; }
    public string? Target { get; init; }

    /// <summary>
    /// Internal: the Uninstall.exe in the install folder that started this relocated copy. It waits for our exit code,
    /// so it is not a blocking process, and its (running) image is moved out of the install folder at the end.
    /// </summary>
    public int? ParentPid { get; init; }

    public bool Help { get; init; }
    public IReadOnlyList<OptionError> Problems { get; init; } = [];

    /// <summary>The problems in English (for the log).</summary>
    public IReadOnlyList<string> Errors => [.. Problems.Select(p => p.Describe(SetupLanguage.English))];

    public string DescribeErrors(SetupLanguage lang) => string.Join("; ", Problems.Select(p => p.Describe(lang)));

    public static SetupOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var errors = new List<OptionError>();
        var o = new SetupOptions();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (a.Length == 0) continue;
            if (!(a.StartsWith("--", StringComparison.Ordinal) || a[0] is '/' or '-'))
            {
                errors.Add(new OptionError(StringId.ArgUnexpected, a));
                continue;
            }
            string name = a.TrimStart('-', '/').ToLowerInvariant();
            switch (name)
            {
                case "s" or "silent" or "quiet": o = o with { Silent = true }; break;
                case "dir": o = o with { Dir = Value(args, ref i, a, errors) }; break;
                case "desktop-shortcut": o = o with { DesktopShortcut = true }; break;
                case "no-desktop-shortcut": o = o with { DesktopShortcut = false }; break;
                case "launch": o = o with { Launch = true }; break;
                case "allow-downgrade": o = o with { AllowDowngrade = true }; break;
                case "lang":
                    string? lv = Value(args, ref i, a, errors);
                    if (lv != null)
                    {
                        var lang = Strings.ParseLanguage(lv);
                        if (lang == null) errors.Add(new OptionError(StringId.ArgBadLanguage, lv));
                        else o = o with { Language = lang };
                    }
                    break;
                case "log": o = o with { LogFile = FullPath(Value(args, ref i, a, errors), a, errors) }; break;
                case "test-root": o = o with { TestRoot = FullPath(Value(args, ref i, a, errors), a, errors) }; break;
                case "remove-settings": o = o with { RemoveSettings = true }; break;
                case "keep-settings": o = o with { RemoveSettings = false }; break;
                case "uninstall": o = o with { Uninstall = true }; break;
                case "target": o = o with { Target = FullPath(Value(args, ref i, a, errors), a, errors) }; break;
                case "parent-pid":
                    string? pv = Value(args, ref i, a, errors);
                    if (pv != null)
                    {
                        if (int.TryParse(pv, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) && pid > 0) o = o with { ParentPid = pid };
                        else errors.Add(new OptionError(StringId.ArgBadPid, a, pv));
                    }
                    break;
                case "?" or "h" or "help": o = o with { Help = true }; break;
                default: errors.Add(new OptionError(StringId.ArgUnknownSwitch, a)); break;
            }
        }
        if (o.DesktopShortcut != null && o.Uninstall) errors.Add(new OptionError(StringId.ArgSetupOnly));
        return o with { Problems = errors };
    }

    /// <summary>Arguments forwarded from Uninstall.exe to its relocated temp copy.</summary>
    public List<string> ToRelocatedArguments(string target, int parentPid)
    {
        var list = new List<string> { "--uninstall", "--target", target, "--parent-pid", parentPid.ToString(CultureInfo.InvariantCulture) };
        if (Silent) list.Add("--silent");
        if (RemoveSettings is bool r) list.Add(r ? "--remove-settings" : "--keep-settings");
        if (Language is SetupLanguage l) { list.Add("--lang"); list.Add(l == SetupLanguage.Turkish ? "tr" : "en"); }
        if (LogFile != null) { list.Add("--log"); list.Add(LogFile); }
        if (TestRoot != null) { list.Add("--test-root"); list.Add(TestRoot); }
        return list;
    }

    private static string? Value(IReadOnlyList<string> args, ref int i, string sw, List<OptionError> errors)
    {
        if (i + 1 < args.Count && args[i + 1].Length > 0)
            return args[++i];
        errors.Add(new OptionError(StringId.ArgMissingValue, sw));
        return null;
    }

    private static string? FullPath(string? value, string sw, List<OptionError> errors)
    {
        if (value == null) return null;
        try
        {
            if (!Path.IsPathFullyQualified(value)) value = Path.GetFullPath(value);
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            errors.Add(new OptionError(StringId.ArgBadPath, sw, value));
            return null;
        }
    }
}
