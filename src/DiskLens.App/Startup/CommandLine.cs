using System.Globalization;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Startup;

/// <summary>Parsed command line (see <see cref="CommandLine.Parse"/>).</summary>
internal sealed record CommandLineOptions
{
    public ScanEngineKind? Engine { get; init; }
    public int? Threads { get; init; }
    public string? Language { get; init; }
    public bool NoLive { get; init; }
    public bool Restarted { get; init; }
    public bool NewWindow { get; init; }
    public string? TraceTimingFile { get; init; }
    public bool ExitWhenDone { get; init; }
    /// <summary>Diagnostics: keep the startup code pages in the working set when a scan starts (A/B memory runs).</summary>
    public bool NoTrim { get; init; }
    /// <summary>"scan", "usn" (the live watcher) or "render" (test switch).</summary>
    public string? InjectFault { get; init; }
    /// <summary>Test helper: write the received argv and the parse result to this file and exit.</summary>
    public string? EchoArgsFile { get; init; }
    /// <summary>Test helper (installer smoke test): create a WinForms window handle without showing it, write the result to this file and exit.</summary>
    public string? ProbeUiFile { get; init; }
    /// <summary>Diagnostics: with --trace-timing, save a PNG of the window at the idle point.</summary>
    public string? ScreenshotFile { get; init; }
    /// <summary>Diagnostics: with --trace-timing, save a PNG of the treemap pane (its own paint path) at the idle point.</summary>
    public string? TreemapScreenshotFile { get; init; }
    /// <summary>Theme for this run (overrides the setting; screenshots of both themes).</summary>
    public Settings.ThemeMode? Theme { get; init; }
    /// <summary>Diagnostics: expand the tree to this level when the scan completes (UI smoke runs).</summary>
    public int? ExpandLevel { get; init; }
    /// <summary>Normalized path to scan (null = start screen).</summary>
    public string? Path { get; init; }
    /// <summary>The raw path argument before normalization (for diagnostics).</summary>
    public string? RawPath { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

/// <summary>
/// <c>DiskLens.exe [--engine auto|mft|dir] [--threads N] [--lang tr|en|es|fr|zh|hi|pt] [--no-live] [--restarted]
/// [--new-window] [--trace-timing file] [--exit-when-done] [--inject-fault scan|usn|render] [path]</c>.
/// Hand-written parser; tolerant of unknown switches (they are reported in <see cref="CommandLineOptions.Errors"/>).
/// </summary>
internal static class CommandLine
{
    public static CommandLineOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var errors = new List<string>();
        ScanEngineKind? engine = null;
        int? threads = null, expandLevel = null;
        string? lang = null, trace = null, fault = null, echo = null, probeUi = null, rawPath = null, shot = null, tmShot = null;
        Settings.ThemeMode? theme = null;
        bool noLive = false, restarted = false, newWindow = false, exitWhenDone = false, noTrim = false;

        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (a.Length == 0) continue;
            if (IsSwitch(a))
            {
                string name = a.TrimStart('-', '/').ToLowerInvariant();
                switch (name)
                {
                    case "engine":
                        if (TryValue(args, ref i, out string? ev))
                        {
                            switch (ev.ToLowerInvariant())
                            {
                                case "auto": engine = ScanEngineKind.Auto; break;
                                case "mft": engine = ScanEngineKind.Mft; break;
                                case "dir": engine = ScanEngineKind.Dir; break;
                                case "reference": engine = ScanEngineKind.Reference; break;
                                default: errors.Add("--engine: " + ev); break;
                            }
                        }
                        else errors.Add("--engine: missing value");
                        break;
                    case "threads":
                        if (TryValue(args, ref i, out string? tv) &&
                            int.TryParse(tv, NumberStyles.Integer, CultureInfo.InvariantCulture, out int t) && t >= 0 && t <= 256)
                            threads = t;
                        else errors.Add("--threads: invalid value");
                        break;
                    case "lang":
                        if (TryValue(args, ref i, out string? lv) && Localization.Loc.Normalize(lv) is string l) lang = l;
                        else errors.Add("--lang: invalid value");
                        break;
                    case "no-live": noLive = true; break;
                    case "restarted": restarted = true; break;
                    case "new-window": newWindow = true; break;
                    case "exit-when-done": exitWhenDone = true; break;
                    case "no-trim": noTrim = true; break;
                    case "trace-timing":
                        if (TryValue(args, ref i, out string? tf)) trace = tf;
                        else errors.Add("--trace-timing: missing file");
                        break;
                    case "inject-fault":
                        if (!TryValue(args, ref i, out string? fv))
                        {
                            errors.Add("--inject-fault: missing value");
                            break;
                        }
                        string fl = fv.ToLowerInvariant();
                        if (fl is "scan" or "usn" or "render") fault = fl;
                        else errors.Add("--inject-fault: invalid value " + fv);
                        break;
                    case "expand-level":
                        if (TryValue(args, ref i, out string? xv) &&
                            int.TryParse(xv, NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) && x >= 1)
                            expandLevel = x;
                        else errors.Add("--expand-level: invalid value");
                        break;
                    case "screenshot":
                        if (TryValue(args, ref i, out string? sf)) shot = sf;
                        break;
                    case "treemap-screenshot":
                        if (TryValue(args, ref i, out string? tsf)) tmShot = tsf;
                        break;
                    case "theme":
                        if (TryValue(args, ref i, out string? thv))
                        {
                            switch (thv.ToLowerInvariant())
                            {
                                case "light": theme = Settings.ThemeMode.Light; break;
                                case "dark": theme = Settings.ThemeMode.Dark; break;
                                case "system": theme = Settings.ThemeMode.System; break;
                                default: errors.Add("--theme: " + thv); break;
                            }
                        }
                        else errors.Add("--theme: missing value");
                        break;
                    case "echo-args":
                        if (TryValue(args, ref i, out string? ef)) echo = ef;
                        break;
                    case "probe-ui":
                        if (TryValue(args, ref i, out string? pf)) probeUi = pf;
                        break;
                    default:
                        errors.Add("unknown switch: " + a);
                        break;
                }
                continue;
            }
            // Positional: the last one wins (Explorer passes exactly one).
            rawPath = a;
        }

        string? path = null;
        if (rawPath != null)
        {
            path = TryNormalizePath(rawPath, out string? err);
            if (path == null) errors.Add("path: " + (err ?? rawPath));
        }

        return new CommandLineOptions
        {
            Engine = engine,
            Threads = threads,
            Language = lang,
            NoLive = noLive,
            Restarted = restarted,
            NewWindow = newWindow,
            TraceTimingFile = trace,
            ExitWhenDone = exitWhenDone,
            NoTrim = noTrim,
            InjectFault = fault,
            EchoArgsFile = echo,
            ProbeUiFile = probeUi,
            ScreenshotFile = shot,
            TreemapScreenshotFile = tmShot,
            Theme = theme,
            ExpandLevel = expandLevel,
            Path = path,
            RawPath = rawPath,
            Errors = errors,
        };
    }

    /// <summary>
    /// Repairs and normalizes a path argument. Handles the <c>"%V"</c> drive artifact (<c>C:"</c> → <c>C:\</c>),
    /// stray quotes, <c>\\?\</c> prefixes (except volume GUID paths) and relative paths.
    /// </summary>
    public static string? TryNormalizePath(string raw, out string? error)
    {
        error = null;
        try
        {
            string p = raw.Trim();
            // CommandLineToArgvW turns "C:\" into C:" and "D:\a b\" into D:\a b" – drop the stray quote(s).
            p = p.Trim('"').Trim();
            if (p.Length == 0) { error = "empty"; return null; }
            return PathNormalizer.Normalize(p);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Builds the argument list for re-launching (elevated restart, forwarding to the primary instance):
    /// flags first, the path last, one element per argv entry. Use with <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>
    /// so quoting (trailing backslashes, spaces) is always correct.
    /// </summary>
    public static List<string> ToArgumentList(CommandLineOptions o, bool includeTestSwitches = false)
    {
        var list = new List<string>();
        if (o.Engine is ScanEngineKind e)
        {
            list.Add("--engine");
            list.Add(e switch { ScanEngineKind.Mft => "mft", ScanEngineKind.Dir => "dir", ScanEngineKind.Reference => "reference", _ => "auto" });
        }
        if (o.Threads is int t) { list.Add("--threads"); list.Add(t.ToString(CultureInfo.InvariantCulture)); }
        if (o.Language != null) { list.Add("--lang"); list.Add(o.Language); }
        if (o.NoLive) list.Add("--no-live");
        if (o.Restarted) list.Add("--restarted");
        if (o.NewWindow) list.Add("--new-window");
        if (o.Theme is Settings.ThemeMode th) { list.Add("--theme"); list.Add(th switch { Settings.ThemeMode.Light => "light", Settings.ThemeMode.Dark => "dark", _ => "system" }); }
        if (includeTestSwitches)
        {
            if (o.TraceTimingFile != null) { list.Add("--trace-timing"); list.Add(o.TraceTimingFile); }
            if (o.ExitWhenDone) list.Add("--exit-when-done");
            if (o.NoTrim) list.Add("--no-trim");
            if (o.InjectFault != null) { list.Add("--inject-fault"); list.Add(o.InjectFault); }
            if (o.EchoArgsFile != null) { list.Add("--echo-args"); list.Add(o.EchoArgsFile); }
            if (o.ProbeUiFile != null) { list.Add("--probe-ui"); list.Add(o.ProbeUiFile); }
            if (o.ScreenshotFile != null) { list.Add("--screenshot"); list.Add(o.ScreenshotFile); }
            if (o.TreemapScreenshotFile != null) { list.Add("--treemap-screenshot"); list.Add(o.TreemapScreenshotFile); }
            if (o.ExpandLevel is int xl) { list.Add("--expand-level"); list.Add(xl.ToString(CultureInfo.InvariantCulture)); }
        }
        if (o.Path != null) list.Add(o.Path);
        return list;
    }

    /// <summary>Writes the echo file used by the command-line round-trip test (argv entries, then the parsed path).</summary>
    public static void WriteEcho(string file, IReadOnlyList<string> argv, CommandLineOptions parsed)
    {
        var lines = new List<string>(argv.Count + 2) { "argc=" + argv.Count.ToString(CultureInfo.InvariantCulture) };
        foreach (string a in argv) lines.Add("arg=" + a);
        lines.Add("path=" + (parsed.Path ?? ""));
        lines.Add("engine=" + (parsed.Engine?.ToString() ?? ""));
        lines.Add("restarted=" + (parsed.Restarted ? "1" : "0"));
        File.WriteAllLines(file, lines, System.Text.Encoding.UTF8);
    }

    private static bool IsSwitch(string a) =>
        a.StartsWith("--", StringComparison.Ordinal) ||
        (a.Length > 1 && a[0] == '/' && char.IsLetter(a[1]) && !a.Contains('\\', StringComparison.Ordinal) && !a.Contains(':', StringComparison.Ordinal));

    private static bool TryValue(IReadOnlyList<string> args, ref int i, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
    {
        if (i + 1 < args.Count)
        {
            value = args[++i];
            return true;
        }
        value = null;
        return false;
    }
}
