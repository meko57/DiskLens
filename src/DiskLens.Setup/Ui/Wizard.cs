using System.Diagnostics;
using DiskLens.Setup.Core;
using DiskLens.Setup.Core.Engine;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Processes;
using DiskLens.Setup.Core.Text;
using static DiskLens.Setup.Ui.TaskDialogNative;

namespace DiskLens.Setup.Ui;

internal static class ButtonIds
{
    public const int Cancel = IDCANCEL; // also Esc and the title-bar X (TDF_ALLOW_DIALOG_CANCELLATION)
    public const int Retry = IDRETRY;
    public const int Primary = 100;
    public const int Launch = 101;
    public const int Close = 102;
    public const int CloseApp = 103;
    public const int Continue = 104;
}

/// <summary>Runs the engine on a worker thread; the dialog's timer polls <see cref="Progress"/> and <see cref="Done"/>.</summary>
internal sealed class BackgroundWork
{
    private readonly Thread _thread;
    private volatile bool _done;

    public BackgroundWork(Action<SetupProgress, CancellationToken> work)
    {
        _thread = new Thread(() =>
        {
            try { work(Progress, Cts.Token); }
            catch (Exception ex) { Error = ex; }
            finally { _done = true; }
        })
        { IsBackground = true, Name = "DiskLens setup worker" };
    }

    public SetupProgress Progress { get; } = new();
    public CancellationTokenSource Cts { get; } = new();
    public Exception? Error { get; private set; }
    public bool Done => _done;

    public void Start() => _thread.Start();

    /// <summary>Cancels (when still allowed) and waits for the worker: the process must never exit mid-install.</summary>
    public void CancelAndWait()
    {
        if (_thread.ThreadState == System.Threading.ThreadState.Unstarted) return;
        if (Progress.CanCancel) Cts.Cancel();
        _thread.Join();
    }
}

/// <summary>Shared page flow: confirm → (DiskLens running? retry/close) → progress → done / cancelled / error.</summary>
internal abstract class Wizard
{
    private const int ProcessPollMs = 500;
    private BackgroundWork? _work;
    private long _closingDeadline;
    private long _lastPoll;
    private bool _cancelDisabled;

    protected Wizard(SetupContext ctx, SetupLanguage lang, string targetDir)
    {
        Ctx = ctx;
        Lang = lang;
        TargetDir = targetDir;
    }

    protected SetupContext Ctx { get; }
    protected SetupLanguage Lang { get; }
    protected string TargetDir { get; }
    protected SetupExitCode Exit { get; set; } = SetupExitCode.Cancelled;
    protected abstract StringId TitleId { get; }
    protected abstract StringId ProgressInstructionId { get; }
    protected abstract StringId ErrorInstructionId { get; }
    protected abstract StringId CancelledInstructionId { get; }

    protected string S(StringId id) => Strings.Get(Lang, id);
    protected string F(StringId id, params string[] args) => Strings.Format(Lang, id, args);

    protected abstract TaskDialogPage ConfirmPage();

    /// <summary>The engine call (runs on the worker thread).</summary>
    protected abstract void DoWork(SetupProgress progress, CancellationToken ct);

    protected abstract TaskDialogPage DonePage();

    /// <summary>Content of the warning shown first when the setup runs elevated.</summary>
    protected abstract StringId ElevatedContentId { get; }

    public SetupExitCode Run()
    {
        using var host = new TaskDialogHost();
        try
        {
            host.Show(Ctx.IsElevated ? ElevatedPage() : ConfirmPage());
        }
        finally
        {
            _work?.CancelAndWait();
        }
        if (host.HandlerError != null)
        {
            Ctx.Log.Error("Dialog handler failed", host.HandlerError);
            return SetupExitCode.Error;
        }
        return Exit;
    }

    /// <summary>The user confirmed: check for running DiskLens, then start the work.</summary>
    protected void Proceed(TaskDialogHost host)
    {
        var blocking = Ctx.FindBlockingProcesses(TargetDir);
        if (blocking.Count > 0)
        {
            Ctx.Log.Info("Running from the install folder: " + string.Join(", ", blocking.Select(p =>
                p.Name + "#" + p.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + " (" + (p.ImagePath ?? "path not readable") + ")")));
            host.Navigate(RunningPage(folderInUse: false));
        }
        else host.Navigate(ProgressPage());
    }

    /// <summary>Elevated run: say whose profile is affected before anything else; Continue goes to the confirm page.</summary>
    private TaskDialogPage ElevatedPage() => new()
    {
        Title = S(TitleId),
        Icon = TD_WARNING_ICON,
        MainInstruction = S(StringId.ElevatedInstruction),
        Content = S(ElevatedContentId),
        Buttons = [(ButtonIds.Continue, S(StringId.ContinueButton)), (ButtonIds.Cancel, S(StringId.CancelButton))],
        DefaultButton = ButtonIds.Cancel,
        ButtonClicked = (h, id) =>
        {
            if (id != ButtonIds.Continue)
            {
                Exit = SetupExitCode.Cancelled;
                Ctx.Log.Info("Cancelled on the elevation warning.");
                return true;
            }
            h.Navigate(ConfirmPage());
            return false;
        },
    };

    /// <summary>Content of the running page: the message plus the programs that block (name and path).</summary>
    private string RunningText(StringId message)
    {
        var procs = Ctx.FindBlockingProcesses(TargetDir);
        if (procs.Count == 0) return S(message);
        var lines = procs.Select(p => p.ImagePath != null ? p.Name + " (" + p.ImagePath + ")" : p.Name + " (PID " + p.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")")
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8);
        return S(message) + "\n\n" + F(StringId.BlockingProcesses, string.Join("\n", lines));
    }

    /// <summary>Shared by the setup and the uninstaller wizard: whether the work failed only because the folder is in use.</summary>
    private static bool IsFolderInUse(Exception? e) => e is SetupException { MessageId: StringId.ErrorFolderInUse };

    /// <summary>
    /// DiskLens (or another program) runs from the install folder, or (<paramref name="folderInUse"/>) the folder could
    /// not be renamed because a program has its current directory in it. Retry re-checks and runs the work again.
    /// </summary>
    private TaskDialogPage RunningPage(bool folderInUse)
    {
        StringId still = folderInUse ? StringId.FolderInUseContent : StringId.StillRunning;
        return new TaskDialogPage
        {
            Title = S(TitleId),
            Icon = TD_WARNING_ICON,
            MainInstruction = S(folderInUse ? StringId.FolderInUseInstruction : StringId.RunningInstruction),
            Content = folderInUse ? S(StringId.FolderInUseContent) : RunningText(StringId.RunningContent),
            Buttons = folderInUse
                ? [(ButtonIds.Retry, S(StringId.RetryButton)), (ButtonIds.Cancel, S(StringId.CancelButton))]
                : [(ButtonIds.Retry, S(StringId.RetryButton)), (ButtonIds.CloseApp, S(StringId.CloseAppButton)), (ButtonIds.Cancel, S(StringId.CancelButton))],
            DefaultButton = ButtonIds.Retry,
            Timer = true,
            ButtonClicked = (h, id) =>
            {
                switch (id)
                {
                    case ButtonIds.Retry:
                        if (Ctx.FindBlockingProcesses(TargetDir).Count > 0) h.SetContent(RunningText(still));
                        else h.Navigate(ProgressPage());
                        return false;
                    case ButtonIds.CloseApp:
                        var pids = Ctx.FindBlockingProcesses(TargetDir).Select(p => p.Pid).ToList();
                        int posted = AppCloser.RequestClose(pids);
                        Ctx.Log.Info("Asked " + pids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " process(es) to close (" +
                                     posted.ToString(System.Globalization.CultureInfo.InvariantCulture) + " window(s)).");
                        if (posted == 0)
                        {
                            // No window took the message (an elevated DiskLens is behind UIPI, or the process has no window).
                            h.SetContent(RunningText(StringId.CannotCloseApp));
                            return false;
                        }
                        _closingDeadline = Environment.TickCount64 + 8000;
                        h.SetContent(S(StringId.ClosingApp));
                        h.EnableButton(ButtonIds.CloseApp, false);
                        return false;
                    default:
                        Exit = SetupExitCode.Cancelled;
                        return true;
                }
            },
            Tick = h =>
            {
                if (_closingDeadline == 0) return;
                long now = Environment.TickCount64;
                if (now - _lastPoll < ProcessPollMs) return;
                _lastPoll = now;
                if (Ctx.FindBlockingProcesses(TargetDir).Count == 0)
                {
                    _closingDeadline = 0;
                    h.Navigate(ProgressPage());
                }
                else if (now > _closingDeadline)
                {
                    _closingDeadline = 0;
                    h.SetContent(RunningText(StringId.StillRunning));
                    h.EnableButton(ButtonIds.CloseApp, true);
                }
            },
        };
    }

    private TaskDialogPage ProgressPage() => new()
    {
        Title = S(TitleId),
        MainInstruction = S(ProgressInstructionId),
        Content = S(StringId.PleaseWait),
        ProgressBar = true,
        Timer = true,
        Buttons = [(ButtonIds.Cancel, S(StringId.CancelButton))],
        DefaultButton = ButtonIds.Cancel,
        Shown = h =>
        {
            h.SetProgressRange(1000);
            if (_work != null) return;
            _cancelDisabled = false;
            _work = new BackgroundWork(DoWork);
            _work.Start();
        },
        ButtonClicked = (h, _) =>
        {
            if (_work is { Done: false } w && w.Progress.CanCancel && !w.Cts.IsCancellationRequested)
            {
                Ctx.Log.Info("Cancel requested by the user.");
                w.Cts.Cancel();
                h.SetContent(S(StringId.Cancelling));
                h.EnableButton(ButtonIds.Cancel, false);
                _cancelDisabled = true;
            }
            return false; // the work decides when the dialog moves on
        },
        Tick = h =>
        {
            var w = _work;
            if (w == null) return;
            h.SetProgress(w.Progress.Permille);
            if (!w.Progress.CanCancel && !_cancelDisabled)
            {
                h.EnableButton(ButtonIds.Cancel, false);
                _cancelDisabled = true;
            }
            if (!w.Done) return;
            if (w.Error == null)
            {
                h.SetProgress(1000);
                Exit = SetupExitCode.Ok;
                h.Navigate(DonePage());
            }
            else if (w.Error is OperationCanceledException)
            {
                Exit = SetupExitCode.Cancelled;
                h.Navigate(MessagePage(S(CancelledInstructionId), S(StringId.InstallCancelledContent), TD_INFORMATION_ICON));
            }
            else if (IsFolderInUse(w.Error))
            {
                // Rolled back completely; once the other program is closed the whole work can simply run again.
                Ctx.Log.Warn("The install folder is in use; offering Retry.");
                Exit = SetupExitCode.AppRunning;
                _work = null;
                h.Navigate(RunningPage(folderInUse: true));
            }
            else
            {
                h.Navigate(ErrorPage(w.Error));
            }
        },
    };

    protected TaskDialogPage ErrorPage(Exception error)
    {
        string message;
        if (error is SetupException se)
        {
            Exit = se.Code;
            message = se.Describe(Lang);
        }
        else
        {
            Exit = SetupExitCode.Error;
            message = F(StringId.ErrorGeneric, error.Message);
        }
        Ctx.Log.Error("Shown to the user: " + message.Replace('\n', ' '), error is SetupException ? null : error);
        string content = Ctx.Log.Path != null ? message + "\n\n" + F(StringId.LogFileLine, Ctx.Log.Path) : message;
        return MessagePage(S(ErrorInstructionId), content, TD_ERROR_ICON);
    }

    protected TaskDialogPage MessagePage(string instruction, string content, nint icon) => new()
    {
        Title = S(TitleId),
        Icon = icon,
        MainInstruction = instruction,
        Content = content,
        Buttons = [(ButtonIds.Close, S(StringId.CloseButton))],
        DefaultButton = ButtonIds.Close,
        ButtonClicked = (_, _) => true,
    };

    /// <summary>
    /// Starts the installed DiskLens (asInvoker). Its working directory is the user profile, never the install folder:
    /// programs DiskLens opens inherit it, and one that stays open would block the folder rename of the next upgrade.
    /// </summary>
    internal static void LaunchApp(SetupContext ctx, string dir)
    {
        string exe = Path.Combine(dir, SetupConstants.AppExeName);
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = ctx.Env.AppWorkingDir, UseShellExecute = false };
        if (ctx.Env.TestRoot != null)
        {
            // --test-root: prove the launch without starting the real UI (which would touch the real profile).
            psi.ArgumentList.Add("--echo-args");
            psi.ArgumentList.Add(Path.Combine(ctx.Env.TestRoot, "launch-echo.txt"));
        }
        try
        {
            using var p = Process.Start(psi);
            if (p != null) AppCloser.AllowForeground(p.Id);
            ctx.Log.Info("Started " + exe);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ctx.Log.Error("Could not start " + exe, ex);
        }
    }
}

internal sealed class InstallWizard : Wizard
{
    private readonly SetupPackage _package;
    private readonly InstallPlan _plan;
    private readonly bool? _desktopOverride;
    private bool _desktop;
    private InstallResult? _result;

    public InstallWizard(SetupContext ctx, SetupLanguage lang, SetupPackage package, InstallPlan plan, bool? desktopOverride)
        : base(ctx, lang, plan.TargetDir)
    {
        _package = package;
        _plan = plan;
        _desktopOverride = desktopOverride;
    }

    protected override StringId TitleId => StringId.SetupWindowTitle;
    protected override StringId ProgressInstructionId => StringId.InstallProgressInstruction;
    protected override StringId ErrorInstructionId => StringId.InstallErrorInstruction;
    protected override StringId CancelledInstructionId => StringId.InstallCancelledInstruction;
    protected override StringId ElevatedContentId => StringId.ElevatedInstallContent;

    protected override TaskDialogPage ConfirmPage()
    {
        bool downgrade = _plan.Kind == InstallKind.Downgrade;
        string existing = _plan.ExistingVersion ?? "";
        string instruction = _plan.Kind switch
        {
            InstallKind.Upgrade => F(StringId.UpgradeInstruction, existing, _plan.Version),
            InstallKind.Reinstall => F(StringId.ReinstallInstruction, _plan.Version),
            InstallKind.Downgrade => F(StringId.DowngradeInstruction, existing),
            _ => F(StringId.InstallInstruction, _plan.Version),
        };
        string button = S(_plan.Kind switch
        {
            InstallKind.Upgrade => StringId.UpdateButton,
            InstallKind.Reinstall => StringId.ReinstallButton,
            InstallKind.Downgrade => StringId.DowngradeButton,
            _ => StringId.InstallButton,
        });
        string content = F(StringId.ConfirmLocation, _plan.TargetDir) + "\n" +
                         F(StringId.ConfirmSpace, SizeFormat.Format(_plan.RequiredBytes, Lang)) + "\n" +
                         S(StringId.ConfirmNoAdmin);
        if (downgrade) content += "\n\n" + F(StringId.DowngradeWarning, _plan.Version, button);
        return new TaskDialogPage
        {
            Title = S(TitleId),
            Icon = downgrade ? TD_WARNING_ICON : 0,
            MainInstruction = instruction,
            Content = content,
            Buttons = [(ButtonIds.Primary, button), (ButtonIds.Cancel, S(StringId.CancelButton))],
            // A downgrade needs a deliberate click: Enter does not confirm it.
            DefaultButton = downgrade ? ButtonIds.Cancel : ButtonIds.Primary,
            VerificationText = S(StringId.DesktopShortcut),
            VerificationChecked = _desktopOverride ?? _plan.DesktopShortcutDefault,
            ButtonClicked = (h, id) =>
            {
                if (id != ButtonIds.Primary)
                {
                    Exit = SetupExitCode.Cancelled;
                    Ctx.Log.Info("Cancelled on the confirm page.");
                    return true;
                }
                _desktop = h.VerificationChecked;
                Proceed(h);
                return false;
            },
        };
    }

    protected override void DoWork(SetupProgress progress, CancellationToken ct) =>
        _result = new InstallEngine(Ctx).Install(_package, _plan, _desktop, allowDowngrade: true, progress, ct);

    protected override TaskDialogPage DonePage()
    {
        string content = F(StringId.InstallDoneContent, _result?.Version ?? _plan.Version, _result?.InstallDir ?? _plan.TargetDir);
        // Elevated: DiskLens would start as the elevating account (which may not be the signed-in user).
        bool canLaunch = !Ctx.IsElevated;
        if (!canLaunch) content += "\n\n" + S(StringId.ElevatedLaunchNote);
        return new TaskDialogPage
        {
            Title = S(TitleId),
            Icon = TD_INFORMATION_ICON,
            MainInstruction = S(StringId.InstallDoneInstruction),
            Content = content,
            Buttons = canLaunch
                ? [(ButtonIds.Launch, S(StringId.LaunchButton)), (ButtonIds.Close, S(StringId.CloseButton))]
                : [(ButtonIds.Close, S(StringId.CloseButton))],
            DefaultButton = canLaunch ? ButtonIds.Launch : ButtonIds.Close,
            ButtonClicked = (_, id) =>
            {
                if (id == ButtonIds.Launch && canLaunch) LaunchApp(Ctx, _result?.InstallDir ?? _plan.TargetDir);
                return true;
            },
        };
    }
}

internal sealed class UninstallWizard : Wizard
{
    private readonly InstallManifest _manifest;
    private readonly bool? _removeSettingsOverride;
    private readonly UninstallEngine _engine;
    private bool _removeSettings;
    private UninstallResult? _result;

    public UninstallWizard(SetupContext ctx, SetupLanguage lang, string installDir, InstallManifest manifest, bool? removeSettings, UninstallEngine engine)
        : base(ctx, lang, installDir)
    {
        _manifest = manifest;
        _removeSettingsOverride = removeSettings;
        _engine = engine;
    }

    protected override StringId TitleId => StringId.UninstallWindowTitle;
    protected override StringId ProgressInstructionId => StringId.UninstallProgressInstruction;
    protected override StringId ErrorInstructionId => StringId.UninstallErrorInstruction;
    protected override StringId CancelledInstructionId => StringId.UninstallCancelledInstruction;
    protected override StringId ElevatedContentId => StringId.ElevatedUninstallContent;

    protected override TaskDialogPage ConfirmPage() => new()
    {
        Title = S(TitleId),
        MainInstruction = S(StringId.UninstallInstruction),
        Content = F(StringId.UninstallContent, _manifest.Version, TargetDir),
        Buttons = [(ButtonIds.Primary, S(StringId.UninstallButton)), (ButtonIds.Cancel, S(StringId.CancelButton))],
        DefaultButton = ButtonIds.Primary,
        VerificationText = S(StringId.RemoveSettings),
        VerificationChecked = _removeSettingsOverride ?? false,
        ButtonClicked = (h, id) =>
        {
            if (id != ButtonIds.Primary)
            {
                Exit = SetupExitCode.Cancelled;
                Ctx.Log.Info("Uninstall cancelled on the confirm page.");
                return true;
            }
            _removeSettings = h.VerificationChecked;
            Proceed(h);
            return false;
        },
    };

    protected override void DoWork(SetupProgress progress, CancellationToken ct) =>
        _result = _engine.Uninstall(TargetDir, _removeSettings, progress, ct);

    protected override TaskDialogPage DonePage()
    {
        string content = S(StringId.UninstallDoneContent);
        if (_result is { FolderRemoved: false }) content += "\n\n" + F(StringId.UninstallLeftDir, TargetDir);
        return MessagePage(S(StringId.UninstallDoneInstruction), content, TD_INFORMATION_ICON);
    }
}
