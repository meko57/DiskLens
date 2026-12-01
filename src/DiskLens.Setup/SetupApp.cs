using System.Diagnostics;
using System.Globalization;
using DiskLens.Setup.Core;
using DiskLens.Setup.Core.CommandLine;
using DiskLens.Setup.Core.Engine;
using DiskLens.Setup.Core.Locations;
using DiskLens.Setup.Core.Logging;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Processes;
using DiskLens.Setup.Core.Text;
using DiskLens.Setup.Ui;

namespace DiskLens.Setup;

/// <summary>
/// Mode detection and the top-level flows. The same binary is both programs:
/// with a payload overlay it is the installer (DiskLensSetup.exe); without one (or with --uninstall) it is the
/// uninstaller (Uninstall.exe in the install directory).
/// </summary>
internal static class SetupApp
{
    public static SetupExitCode Run(string[] args)
    {
        var o = SetupOptions.Parse(args);
        var lang = o.Language ?? LanguageDetector.Detect();
        if (o.Help)
        {
            if (!o.Silent) Dialogs.Message(lang, StringId.UsageTitle, Strings.Get(lang, StringId.UsageTitle), Strings.Get(lang, StringId.UsageText), 0);
            return SetupExitCode.Ok;
        }
        if (o.Problems.Count > 0)
        {
            if (!o.Silent)
                Dialogs.Message(lang, StringId.UsageTitle, Strings.Format(lang, StringId.ErrorInvalidArguments, o.DescribeErrors(lang)),
                    Strings.Get(lang, StringId.UsageText), TaskDialogNative.TD_ERROR_ICON);
            return SetupExitCode.InvalidArguments;
        }

        SetupEnvironment env;
        try
        {
            env = o.TestRoot != null ? SetupEnvironment.CreateForTestRoot(o.TestRoot, o.LogFile) : SetupEnvironment.CreateReal(o.LogFile);
        }
        catch (ArgumentException ex)
        {
            if (!o.Silent) Dialogs.Message(lang, StringId.UsageTitle, Strings.Format(lang, StringId.ErrorInvalidArguments, ex.Message), "", TaskDialogNative.TD_ERROR_ICON);
            return SetupExitCode.InvalidArguments;
        }

        using var log = new SetupLog(env.LogFile);
        var ctx = new SetupContext(env, log)
        {
            IgnoredPids = o.ParentPid is int parent ? [parent] : [],
            // --test-root never touches the real profile, so elevation does not matter there.
            IsElevated = env.TestRoot == null && Environment.IsPrivilegedProcess,
        };
        string self = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
        log.Info("DiskLens setup " + typeof(SetupApp).Assembly.GetName().Version + " started: " + self + " " + string.Join(' ', args.Select(Quote)) +
                 (env.TestRoot != null ? " [test root " + env.TestRoot + "]" : ""));
        if (ctx.IsElevated) log.Warn("Running elevated: the known folders and HKCU are those of the elevating account.");
        try
        {
            SetupPackage? package;
            string? corrupt;
            try { package = SetupPackage.TryOpen(self, out corrupt); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(ctx, lang, o.Silent, StringId.SetupWindowTitle, new SetupException(SetupExitCode.Error, StringId.ErrorGeneric, [ex.Message], inner: ex));
            }
            using (package)
            {
                if (corrupt != null)
                    return Fail(ctx, lang, o.Silent, StringId.SetupWindowTitle, SetupException.Corrupt("trailer: " + corrupt));
                var code = package != null && !o.Uninstall
                    ? RunInstall(ctx, o, lang, package)
                    : RunUninstall(ctx, o, lang, self, hasOverlay: package != null);
                log.Info("Exit code " + ((int)code).ToString(CultureInfo.InvariantCulture) + " (" + code + ")");
                return code;
            }
        }
        catch (Exception ex)
        {
            log.Error("Unhandled", ex);
            if (!o.Silent) Dialogs.Error(lang, StringId.SetupWindowTitle, StringId.InstallErrorInstruction, Strings.Format(lang, StringId.ErrorGeneric, ex.Message), log.Path);
            return SetupExitCode.Error;
        }
    }

    private static SetupExitCode RunInstall(SetupContext ctx, SetupOptions o, SetupLanguage lang, SetupPackage package)
    {
        using var mutex = SetupMutex.TryAcquire(ctx.Env.MutexName);
        if (mutex == null)
            return Fail(ctx, lang, o.Silent, StringId.SetupWindowTitle, new SetupException(SetupExitCode.AnotherInstanceRunning, StringId.ErrorAnotherInstance, []));
        var engine = new InstallEngine(ctx);
        InstallPlan plan;
        try
        {
            package.VerifyHash();
            var manifest = package.ReadManifest();
            plan = engine.Plan(package, manifest, o.Dir);
            ctx.Log.Info("Plan: " + plan.Kind + " " + (plan.ExistingVersion ?? "-") + " -> " + plan.Version + " in " + plan.TargetDir + " (" + plan.Target.State + ")" +
                         ", " + manifest.FileCount.ToString(CultureInfo.InvariantCulture) + " files, " + plan.RequiredBytes.ToString(CultureInfo.InvariantCulture) + " bytes needed");
        }
        catch (SetupException ex)
        {
            return Fail(ctx, lang, o.Silent, StringId.SetupWindowTitle, ex);
        }

        if (!o.Silent)
            return new InstallWizard(ctx, lang, package, plan, o.DesktopShortcut).Run();

        if (plan.Kind == InstallKind.Downgrade && !o.AllowDowngrade)
            return Fail(ctx, lang, true, StringId.SetupWindowTitle, new SetupException(SetupExitCode.DowngradeRefused, StringId.ErrorDowngrade, [plan.ExistingVersion ?? ""]));
        if (ctx.FindBlockingProcesses(plan.TargetDir).Count > 0)
            return Fail(ctx, lang, true, StringId.SetupWindowTitle, new SetupException(SetupExitCode.AppRunning, StringId.ErrorRunning, []));
        try
        {
            var result = engine.Install(package, plan, o.DesktopShortcut ?? plan.DesktopShortcutDefault, o.AllowDowngrade);
            if (o.Launch)
            {
                if (ctx.IsElevated) ctx.Log.Warn("--launch skipped: setup runs elevated (DiskLens would start as the elevating account).");
                else Wizard.LaunchApp(ctx, result.InstallDir);
            }
            return SetupExitCode.Ok;
        }
        catch (SetupException ex)
        {
            return Fail(ctx, lang, true, StringId.SetupWindowTitle, ex);
        }
        catch (OperationCanceledException)
        {
            return SetupExitCode.Cancelled;
        }
    }

    private static SetupExitCode RunUninstall(SetupContext ctx, SetupOptions o, SetupLanguage lang, string self, bool hasOverlay)
    {
        var log = ctx.Log;
        string selfDir = Path.GetDirectoryName(self)!;
        bool relocated = o.ParentPid != null && UninstallRelocation.IsRelocatedCopy(self, ctx.Env.TempDir);
        var engine = new UninstallEngine(ctx) { RunningUninstallerParkDir = relocated ? selfDir : null };
        string? target = o.Target;
        if (target == null)
        {
            if (InstallManifest.TryRead(selfDir) != null) target = selfDir;
            else if (File.Exists(InstallManifest.PathIn(selfDir)))
                return Fail(ctx, lang, o.Silent, StringId.UninstallWindowTitle,
                    new SetupException(SetupExitCode.NotInstalled, StringId.ErrorInstallManifestUnreadable, [], detail: "unreadable " + InstallManifest.PathIn(selfDir)));
            else if (o.Uninstall) target = engine.FindRegisteredInstall();
            if (target == null)
            {
                // No overlay and not inside an install: most likely a truncated copy of DiskLensSetup.exe.
                bool truncatedSetup = !hasOverlay && !o.Uninstall;
                var ex = truncatedSetup
                    ? new SetupException(SetupExitCode.CorruptPayload, StringId.ErrorMissingSetupData, [])
                    : new SetupException(SetupExitCode.NotInstalled, StringId.ErrorNotInstalled, []);
                return Fail(ctx, lang, o.Silent, truncatedSetup ? StringId.SetupWindowTitle : StringId.UninstallWindowTitle, ex);
            }
        }
        // --test-root is a promise that nothing outside the test root is touched: never uninstall a real install.
        if (ctx.Env.TestRoot != null && !SetupEnvironment.IsSameOrUnder(target, ctx.Env.TestRoot))
            return Fail(ctx, lang, o.Silent, StringId.UninstallWindowTitle,
                new SetupException(SetupExitCode.NotInstalled, StringId.ErrorNotInstalled, [], detail: target + " is outside the test root " + ctx.Env.TestRoot));

        // Running from inside the install directory: hand over to a temp copy so every file can be deleted.
        if (SetupEnvironment.IsSameOrUnder(self, target)) return RelocateAndWait(ctx, o, lang, self, target, engine);

        try
        {
            using var mutex = SetupMutex.TryAcquire(ctx.Env.MutexName, timeoutMs: 2000);
            if (mutex == null)
                return Fail(ctx, lang, o.Silent, StringId.UninstallWindowTitle, new SetupException(SetupExitCode.AnotherInstanceRunning, StringId.ErrorAnotherInstance, []));
            InstallManifest manifest;
            try { manifest = engine.Inspect(target); }
            catch (SetupException ex) { return Fail(ctx, lang, o.Silent, StringId.UninstallWindowTitle, ex); }

            if (!o.Silent)
                return new UninstallWizard(ctx, lang, target, manifest, o.RemoveSettings, engine).Run();
            try
            {
                engine.Uninstall(target, o.RemoveSettings ?? false);
                return SetupExitCode.Ok;
            }
            catch (SetupException ex)
            {
                return Fail(ctx, lang, true, StringId.UninstallWindowTitle, ex);
            }
        }
        finally
        {
            if (UninstallRelocation.IsRelocatedCopy(self, ctx.Env.TempDir)) ScheduleSelfDelete(self, ctx.Log);
        }
    }

    /// <summary>
    /// The Uninstall.exe in the install folder: checks what it can up front (another setup running, not installed,
    /// DiskLens running), starts the relocated copy, waits for it and returns its exit code. The caller of
    /// <c>Uninstall.exe /S</c> (Apps &amp; Features, winget, a script) therefore gets the real result only when the
    /// uninstall is over; the copy moves this process's image out of the folder, since it cannot be deleted while we wait.
    /// </summary>
    private static SetupExitCode RelocateAndWait(SetupContext ctx, SetupOptions o, SetupLanguage lang, string self, string target, UninstallEngine engine)
    {
        var log = ctx.Log;
        using (var probe = SetupMutex.TryAcquire(ctx.Env.MutexName, timeoutMs: 2000))
        {
            if (probe == null)
                return Fail(ctx, lang, o.Silent, StringId.UninstallWindowTitle, new SetupException(SetupExitCode.AnotherInstanceRunning, StringId.ErrorAnotherInstance, []));
        }
        try { engine.Inspect(target); }
        catch (SetupException ex) { return Fail(ctx, lang, o.Silent, StringId.UninstallWindowTitle, ex); }
        // Interactive runs get the Retry page of the copy instead.
        if (o.Silent && ctx.FindBlockingProcesses(target).Count > 0)
            return Fail(ctx, lang, true, StringId.UninstallWindowTitle, new SetupException(SetupExitCode.AppRunning, StringId.ErrorRunning, []));
        try
        {
            string copy = UninstallRelocation.CreateCopy(self, ctx.Env.TempDir);
            var psi = new ProcessStartInfo(copy) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(copy)! };
            foreach (string a in o.ToRelocatedArguments(target, Environment.ProcessId)) psi.ArgumentList.Add(a);
            using var child = Process.Start(psi) ?? throw new InvalidOperationException("The uninstaller copy did not start.");
            AppCloser.AllowForeground(child.Id);
            log.Info("Relocated to " + copy + " (pid " + child.Id.ToString(CultureInfo.InvariantCulture) + "); waiting for it.");
            child.WaitForExit();
            int raw = child.ExitCode;
            var code = Enum.IsDefined((SetupExitCode)raw) ? (SetupExitCode)raw : SetupExitCode.Error;
            log.Info("Relocated uninstaller finished with exit code " + raw.ToString(CultureInfo.InvariantCulture));
            return code;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Fail(ctx, lang, o.Silent, StringId.UninstallWindowTitle, new SetupException(SetupExitCode.Error, StringId.ErrorGeneric, [ex.Message], inner: ex));
        }
    }

    private static void ScheduleSelfDelete(string self, SetupLog log)
    {
        try
        {
            var psi = UninstallRelocation.BuildSelfDelete(Path.GetDirectoryName(self)!, Environment.SystemDirectory);
            using var p = Process.Start(psi);
            log.Info("Scheduled removal of " + Path.GetDirectoryName(self));
        }
        catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Error("Could not schedule the removal of the temporary uninstaller", ex);
        }
    }

    private static SetupExitCode Fail(SetupContext ctx, SetupLanguage lang, bool silent, StringId title, SetupException ex)
    {
        ctx.Log.Error("Failed: " + ex.Message, ex.InnerException);
        if (!silent)
        {
            StringId instruction = title == StringId.UninstallWindowTitle ? StringId.UninstallErrorInstruction : StringId.InstallErrorInstruction;
            Dialogs.Error(lang, title, instruction, ex.Describe(lang), ctx.Log.Path);
        }
        return ex.Code;
    }

    private static string Quote(string a) => a.Length == 0 || a.Contains(' ', StringComparison.Ordinal) ? "\"" + a + "\"" : a;
}

/// <summary>One-page dialogs (errors, usage).</summary>
internal static class Dialogs
{
    public static void Message(SetupLanguage lang, StringId title, string instruction, string content, nint icon)
    {
        using var host = new TaskDialogHost();
        host.Show(new TaskDialogPage
        {
            Title = Strings.Get(lang, title),
            Icon = icon,
            MainInstruction = instruction,
            Content = content,
            Buttons = [(ButtonIds.Close, Strings.Get(lang, StringId.CloseButton))],
            DefaultButton = ButtonIds.Close,
            ButtonClicked = (_, _) => true,
        });
    }

    public static void Error(SetupLanguage lang, StringId title, StringId instruction, string message, string? logPath)
    {
        string content = logPath != null ? message + "\n\n" + Strings.Format(lang, StringId.LogFileLine, logPath) : message;
        Message(lang, title, Strings.Get(lang, instruction), content, TaskDialogNative.TD_ERROR_ICON);
    }
}
