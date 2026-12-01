using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Startup;
using DiskLens.App.Theming;
using DiskLens.Core.Interop;

namespace DiskLens.App;

internal static class Program
{
    /// <summary>
    /// Startup order (plan §5): command line → single instance → PHCM → ApplicationConfiguration → ThemeManager →
    /// Loc → MainForm. Nothing heavy runs before the first paint (drives are read in the background).
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        TraceTiming.MarkMain();
        var cl = CommandLine.Parse(args);

        // Test helper for the argv round-trip test: no UI, no single instance.
        if (cl.EchoArgsFile != null)
        {
            CommandLine.WriteEcho(cl.EchoArgsFile, args, cl);
            return 0;
        }

        // Test helper for the installer smoke test: proves the (self-contained) WinForms runtime loads, without the
        // settings, the single instance or the Explorer verb.
        if (cl.ProbeUiFile != null) return UiProbe.Run(cl.ProbeUiFile);

        TraceTiming.OutputFile = cl.TraceTimingFile;
        var settingsService = new SettingsService(SettingsService.DefaultDirectory) { ReadOnly = TraceTiming.Enabled };
        var settings = settingsService.Load();

        // Single instance per user (benchmark runs and --new-window never participate).
        SingleInstance? single = null;
        if (settings.SingleInstance && !cl.NewWindow && !TraceTiming.Enabled)
        {
            single = SingleInstance.TryCreatePrimary(waitForPrevious: cl.Restarted);
            if (single == null && SingleInstance.TryForward(CommandLine.ToArgumentList(cl)))
                return 0;
        }

        NtDll.TryExposePlaceholders();
        CrashHandler.Install();
        ApplicationConfiguration.Initialize();
        ThemeManager.Initialize(cl.Theme ?? settings.Theme);
        Loc.Initialize(Loc.ResolveLanguage(cl.Language, settings.Language));
        EngineCatalog.InjectScanFault = string.Equals(cl.InjectFault, "scan", StringComparison.Ordinal);
        LiveHost.InjectLiveFault = string.Equals(cl.InjectFault, "usn", StringComparison.Ordinal);
        WorkingSetTrim.Enabled = !cl.NoTrim;

        if (settings.AlwaysElevated && !ElevationService.IsElevated && !cl.Restarted && !TraceTiming.Enabled)
        {
            var r = ElevationService.RestartElevated(cl, cl.Path, single, out _);
            if (r == ElevationService.RestartResult.Started)
            {
                single?.Dispose();
                return 0;
            }
        }

        using (single)
        using (var form = new MainForm(settings, settingsService, cl, single))
        {
            AppIcon.Apply(form);
            Application.Run(form);
        }
        return 0;
    }
}
