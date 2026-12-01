using System.Globalization;
using System.Text;
using DiskLens.App.Localization;

namespace DiskLens.App.Startup;

/// <summary>
/// Last-chance exception handling: writes <c>%LOCALAPPDATA%\DiskLens\crash\crash-*.txt</c> and shows a dialog with a
/// Copy button. UI-thread exceptions (<see cref="Application.ThreadException"/>) let the user continue.
/// </summary>
internal static class CrashHandler
{
    private static int _dialogOpen;

    public static void Install()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception, "UI thread", canContinue: true);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Report(e.ExceptionObject as Exception ?? new InvalidOperationException(e.ExceptionObject?.ToString()), "AppDomain", canContinue: false);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            string file = Write(e.Exception, "UnobservedTask");
            // Never block the finalizer thread: surface it on the UI thread if a form exists.
            var form = Application.OpenForms.Count > 0 ? Application.OpenForms[0] : null;
            if (form is { IsHandleCreated: true, IsDisposed: false })
                form.BeginInvoke(() => ShowDialog(e.Exception, file, canContinue: true));
        };
    }

    public static string CrashDirectory
    {
        get
        {
            string? overrideDir = Environment.GetEnvironmentVariable(Settings.SettingsService.DataDirVariable);
            string root = !string.IsNullOrWhiteSpace(overrideDir)
                ? overrideDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskLens");
            return Path.Combine(root, "crash");
        }
    }

    public static void Report(Exception ex, string origin, bool canContinue)
    {
        string file = Write(ex, origin);
        ShowDialog(ex, file, canContinue);
        if (!canContinue) Environment.Exit(3);
    }

    /// <summary>Writes the crash report; returns its path (or an empty string if it could not be written).</summary>
    public static string Write(Exception ex, string origin)
    {
        try
        {
            string dir = CrashDirectory;
            Directory.CreateDirectory(dir);
            string name = "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".txt";
            string path = Path.Combine(dir, name);
            File.WriteAllText(path, BuildReport(ex, origin), Encoding.UTF8);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public static string BuildReport(Exception ex, string origin)
    {
        var sb = new StringBuilder();
        sb.Append("DiskLens ").Append(Loc.AppVersion).AppendLine();
        sb.Append("Time: ").Append(DateTime.Now.ToString("O", CultureInfo.InvariantCulture)).AppendLine();
        sb.Append("Origin: ").Append(origin).AppendLine();
        sb.Append("OS: ").Append(Environment.OSVersion.VersionString).AppendLine();
        sb.Append(".NET: ").Append(Environment.Version.ToString()).AppendLine();
        sb.Append("Elevated: ").Append(Environment.IsPrivilegedProcess ? "yes" : "no").AppendLine();
        sb.Append("Language: ").Append(Loc.Language).AppendLine();
        sb.Append("Command line: ").Append(Environment.CommandLine).AppendLine();
        sb.AppendLine();
        sb.Append(ex.ToString()).AppendLine();
        return sb.ToString();
    }

    /// <summary>
    /// The dialog (and its Copy button: the clipboard needs OLE) only works on an STA thread. A background-thread crash
    /// (AppDomain.UnhandledException) arrives on its own MTA pool or dedicated thread, so it is shown on a new STA thread.
    /// </summary>
    private static void ShowDialog(Exception ex, string file, bool canContinue) => RunInSta(() => ShowDialogCore(ex, file, canContinue));

    /// <summary>Runs <paramref name="action"/> on the calling thread when it is STA, otherwise on a new STA thread (waits for it).</summary>
    internal static void RunInSta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            action();
            return;
        }
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ThreadStateException)
            {
                // The crash file is the record; nothing more can be shown.
            }
        })
        {
            IsBackground = true,
            Name = "DL-CrashDialog",
        };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
    }

    /// <summary>Copies the report; false when the clipboard is unavailable (busy, or not an STA thread).</summary>
    internal static bool TryCopy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or ThreadStateException)
        {
            return false;
        }
    }

    private static void ShowDialogCore(Exception ex, string file, bool canContinue)
    {
        if (Interlocked.Exchange(ref _dialogOpen, 1) == 1) return; // one dialog at a time
        try
        {
            using var dlg = new CrashDialog(ex, file, canContinue);
            var result = dlg.ShowDialog();
            if (canContinue && result == DialogResult.Abort) Environment.Exit(3);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No message loop available (e.g. process is terminating) – the file is the record.
        }
        finally
        {
            Volatile.Write(ref _dialogOpen, 0);
        }
    }
}

/// <summary>Crash dialog: message, report file path, details, Copy / Continue / Exit.</summary>
internal sealed class CrashDialog : Form
{
    public CrashDialog(Exception ex, string file, bool canContinue)
    {
        Text = Loc.T(S.AppName);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = true;
        Theming.AppIcon.Apply(this);
        Size = new Size(640, 420);
        Font = SystemFonts.MessageBoxFont ?? Font;

        string report = CrashHandler.BuildReport(ex, "dialog");
        var title = new Label
        {
            Text = Loc.T(S.CrashTitle),
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 28,
            Font = new Font(Font.FontFamily, Font.Size * 1.2f, FontStyle.Bold),
            Padding = new Padding(8, 6, 8, 0),
        };
        var where = new Label
        {
            Text = file.Length > 0 ? Loc.F(S.CrashText, file) : ex.Message,
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 44,
            Padding = new Padding(8, 4, 8, 0),
        };
        var details = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Dock = DockStyle.Fill,
            Text = report,
            Font = new Font(FontFamily.GenericMonospace, Font.Size),
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 44, Padding = new Padding(6) };
        var exit = new Button { Text = Loc.T(S.CrashExit), DialogResult = DialogResult.Abort, AutoSize = true };
        var cont = new Button { Text = Loc.T(S.CrashContinue), DialogResult = DialogResult.OK, AutoSize = true, Visible = canContinue };
        var copy = new Button { Text = Loc.T(S.Copy), AutoSize = true };
        copy.Click += (_, _) => CrashHandler.TryCopy(report);
        buttons.Controls.AddRange([exit, cont, copy]);
        Controls.Add(details);
        Controls.Add(buttons);
        Controls.Add(where);
        Controls.Add(title);
        AcceptButton = canContinue ? cont : exit;
        CancelButton = canContinue ? cont : exit;
        Theming.ThemeManager.ApplyToForm(this);
    }
}
