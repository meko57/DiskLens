using System.Globalization;
using System.Text;

namespace DiskLens.App.Startup;

/// <summary>
/// <c>DiskLens.exe --probe-ui &lt;file&gt;</c>: initializes WinForms, creates (never shows) a form with a control so the
/// native window handles exist, writes the result to the file and exits. Used by the installer smoke test to prove that
/// an installed self-contained copy has a working Microsoft.WindowsDesktop.App runtime (--echo-args returns before any
/// WinForms code runs). Touches no settings, no single-instance pipe and no registry.
/// </summary>
internal static class UiProbe
{
    public static int Run(string file)
    {
        ApplicationConfiguration.Initialize();
        using var form = new Form
        {
            Text = "DiskLens UI probe",
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            Size = new Size(240, 120),
        };
        using var label = new Label { Text = "ok", AutoSize = true };
        form.Controls.Add(label);
        nint formHandle = form.Handle;
        nint labelHandle = label.Handle;
        bool ok = formHandle != 0 && labelHandle != 0;
        string[] lines =
        [
            ok ? "ui=ok" : "ui=failed",
            "winforms=" + typeof(Form).Assembly.GetName().Version,
            "runtime=" + Environment.Version,
            "dpi=" + form.DeviceDpi.ToString(CultureInfo.InvariantCulture),
        ];
        File.WriteAllLines(file, lines, Encoding.UTF8);
        return ok ? 0 : 1;
    }
}
