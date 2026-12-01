using System.Diagnostics;
using DiskLens.App.Services;
using DiskLens.Setup.Core;
using DiskLens.Setup.Core.Engine;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Registry;
using Microsoft.Win32;
using Xunit.Abstractions;

namespace DiskLens.Setup.Tests;

/// <summary>Runs only when dist\DiskLensSetup.exe exists (".\build.ps1 installer" builds it, then runs this).</summary>
public sealed class InstallerFactAttribute : FactAttribute
{
    public InstallerFactAttribute()
    {
        if (InstallerEndToEndTests.FindInstaller() == null) Skip = @"dist\DiskLensSetup.exe has not been built (run .\build.ps1 installer).";
    }
}

/// <summary>
/// End-to-end runs of the shipped dist\DiskLensSetup.exe, always with --test-root in a %TEMP% folder (nothing real is
/// installed; every test checks the real per-user locations are unchanged where it matters).
/// </summary>
[Trait("Category", "Installer")]
[Collection("Installer")] // one at a time: they start processes and dialogs
public sealed class InstallerEndToEndTests(ITestOutputHelper output)
{
    private static readonly TimeSpan UiTimeout = TimeSpan.FromSeconds(60);

    public static string? FindInstaller()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            if (!File.Exists(Path.Combine(d.FullName, "DiskLens.slnx"))) continue;
            string exe = Path.Combine(d.FullName, "dist", "DiskLensSetup.exe");
            return File.Exists(exe) ? exe : null;
        }
        return null;
    }

    /// <summary>The product version (Directory.Build.props), never a literal.</summary>
    private static string ProductVersion => typeof(ShellIntegration).Assembly.GetName().Version!.ToString(3);

    [InstallerFact]
    public void Silent_install_run_reinstall_and_uninstall_in_a_test_root()
    {
        string setup = FindInstaller()!;
        var realBefore = RealState();
        using var t = new TempDir();
        string root = Path.Combine(t.Path, "root");
        string dir = Path.Combine(root, "Programs", "DiskLens");

        // The shipped exe really carries the manifest (asInvoker etc.) and a valid payload.
        Assert.Empty(PeManifest.CheckSetupManifest(PeManifest.TryRead(setup)));
        using (var pkg = SetupPackage.TryOpen(setup, out string? corrupt))
        {
            Assert.Null(corrupt);
            Assert.NotNull(pkg);
            pkg.VerifyHash();
            Assert.Equal(ProductVersion, pkg.ReadManifest().Version);
        }

        Assert.Equal(0, Run(setup, "--silent", "--test-root", root, "--desktop-shortcut"));
        Assert.True(File.Exists(Path.Combine(dir, "DiskLens.exe")));
        Assert.True(File.Exists(Path.Combine(dir, "Uninstall.exe")));
        Assert.True(File.Exists(Path.Combine(root, "StartMenu", "DiskLens.lnk")));
        Assert.True(File.Exists(Path.Combine(root, "Desktop", "DiskLens.lnk")));
        var reg = new FileRegistry(Path.Combine(root, "registry.json"));
        Assert.Equal(dir, reg.GetString(SetupConstants.UninstallKeyPath, "InstallLocation"));
        Assert.Equal(ProductVersion, InstallManifest.TryRead(dir)!.Version);
        Assert.Empty(PeManifest.CheckSetupManifest(PeManifest.TryRead(Path.Combine(dir, "Uninstall.exe"))));
        Assert.False(SetupPackage.HasOverlay(Path.Combine(dir, "Uninstall.exe")));

        // The installed (self-contained) DiskLens starts...
        string echo = Path.Combine(t.Path, "echo.txt");
        Assert.Equal(0, Run(Path.Combine(dir, "DiskLens.exe"), "--echo-args", echo, "C:\\"));
        var lines = File.ReadAllLines(echo);
        output.WriteLine(string.Join(" | ", lines));
        Assert.Contains("argc=3", lines);
        Assert.Contains(@"path=C:\", lines);
        // ...and its WinForms runtime works (--echo-args returns before any WinForms code).
        string probe = Path.Combine(t.Path, "probe.txt");
        Assert.Equal(0, Run(Path.Combine(dir, "DiskLens.exe"), "--probe-ui", probe));
        var probeLines = File.ReadAllLines(probe);
        output.WriteLine(string.Join(" | ", probeLines));
        Assert.Contains("ui=ok", probeLines);

        // Same version again → reinstall through the swap path.
        Assert.Equal(0, Run(setup, "--silent", "--test-root", root));
        Assert.True(File.Exists(Path.Combine(root, "Desktop", "DiskLens.lnk")));

        // The uninstaller relocates itself to Temp and returns only when the work is done (lifecycle-1).
        Assert.Equal(0, Run(Path.Combine(dir, "Uninstall.exe"), "--silent", "--test-root", root));
        Assert.False(Directory.Exists(dir), "install dir still exists when Uninstall.exe returned");
        Assert.Empty(new FileRegistry(Path.Combine(root, "registry.json")).AllKeys);
        WaitForRelocationCleanup(root);

        // Only the log and the (now empty) fake registry remain; no stray files anywhere in the test root.
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        output.WriteLine("leftover files: " + string.Join(", ", files));
        Assert.All(files, f => Assert.Contains(f, new[] { "registry.json", "setup.log", "setup.1.log" }));
        string log = File.ReadAllText(Path.Combine(root, "setup.log"));
        Assert.Contains("Install completed", log, StringComparison.Ordinal);
        Assert.Contains("Uninstall completed", log, StringComparison.Ordinal);
        Assert.Contains("Moved the running Uninstall.exe", log, StringComparison.Ordinal);

        Assert.Equal(realBefore, RealState());
    }

    [InstallerFact]
    public void Silent_uninstall_reports_its_real_result_and_a_reinstall_right_after_it_works()
    {
        // lifecycle-1 / packaging-ux-6: Uninstall.exe --silent used to return 0 at once and finish in the background,
        // so a following setup lost the mutex race (exit 7) and DiskLens ended up not installed.
        string setup = FindInstaller()!;
        using var t = new TempDir();
        string root = Path.Combine(t.Path, "root");
        string dir = Path.Combine(root, "Programs", "DiskLens");
        Assert.Equal(0, Run(setup, "--silent", "--test-root", root, "--no-desktop-shortcut"));

        // (b) DiskLens (here: any exe) running from the install folder → 3, and nothing is removed.
        string helper = Path.Combine(dir, "helper.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), helper);
        using (var running = StartHidden(helper, "-n 120 127.0.0.1"))
        {
            try
            {
                Assert.Equal(3, Run(Path.Combine(dir, "Uninstall.exe"), "--silent", "--test-root", root));
                Assert.True(File.Exists(Path.Combine(dir, "DiskLens.exe")));
                Assert.NotEmpty(new FileRegistry(Path.Combine(root, "registry.json")).AllKeys);
            }
            finally { Kill(running); }
        }
        File.Delete(helper);

        // (a) uninstall immediately followed by install, three times.
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(0, Run(Path.Combine(dir, "Uninstall.exe"), "--silent", "--test-root", root));
            Assert.False(Directory.Exists(dir));
            Assert.Equal(0, Run(setup, "--silent", "--test-root", root, "--no-desktop-shortcut"));
            Assert.True(File.Exists(Path.Combine(dir, "DiskLens.exe")));
            Assert.Equal(dir, new FileRegistry(Path.Combine(root, "registry.json")).GetString(SetupConstants.UninstallKeyPath, "InstallLocation"));
        }
        WaitForRelocationCleanup(root);
    }

    [InstallerFact]
    public void Test_root_confines_the_uninstaller()
    {
        // safety-2: an install outside the test root must survive Uninstall.exe --test-root X and --target outside X.
        string setup = FindInstaller()!;
        var realBefore = RealState();
        using var t = new TempDir();
        string rootA = Path.Combine(t.Path, "A"), rootB = Path.Combine(t.Path, "B");
        string dirA = Path.Combine(rootA, "Programs", "DiskLens");
        Assert.Equal(0, Run(setup, "--silent", "--test-root", rootA, "--no-desktop-shortcut"));
        int files = Directory.GetFiles(dirA, "*", SearchOption.AllDirectories).Length;

        Assert.Equal(10, Run(Path.Combine(dirA, "Uninstall.exe"), "--silent", "--test-root", rootB));
        Assert.Equal(10, Run(setup, "--uninstall", "--silent", "--target", dirA, "--test-root", rootB));
        Assert.Equal(files, Directory.GetFiles(dirA, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(dirA, new FileRegistry(Path.Combine(rootA, "registry.json")).GetString(SetupConstants.UninstallKeyPath, "InstallLocation"));
        Assert.Contains("outside the test root", File.ReadAllText(Path.Combine(rootB, "setup.log")), StringComparison.Ordinal);
        Assert.Equal(realBefore, RealState());
    }

    [InstallerFact]
    public void Working_directory_inside_the_install_folder_gives_exit_3_not_a_generic_error()
    {
        // lifecycle-2
        string setup = FindInstaller()!;
        using var t = new TempDir();
        string root = Path.Combine(t.Path, "root");
        string dir = Path.Combine(root, "Programs", "DiskLens");
        Assert.Equal(0, Run(setup, "--silent", "--test-root", root, "--no-desktop-shortcut"));
        using (var holder = StartHidden(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 120 127.0.0.1", workingDir: dir))
        {
            try { Assert.Equal(3, Run(setup, "--silent", "--test-root", root)); }
            finally { Kill(holder); }
        }
        Assert.Contains("The install folder is in use", File.ReadAllText(Path.Combine(root, "setup.log")), StringComparison.Ordinal);
        Assert.Equal(0, Run(setup, "--silent", "--test-root", root));
    }

    [InstallerFact]
    public void Unreadable_install_manifest_is_reported_as_not_installed()
    {
        // packaging-ux-10: used to say "this file contains no setup data" (exit 4).
        string setup = FindInstaller()!;
        using var t = new TempDir();
        string root = Path.Combine(t.Path, "root");
        string dir = Path.Combine(root, "Programs", "DiskLens");
        Assert.Equal(0, Run(setup, "--silent", "--test-root", root, "--no-desktop-shortcut"));
        File.WriteAllText(InstallManifest.PathIn(dir), "{ not json");
        Assert.Equal(10, Run(Path.Combine(dir, "Uninstall.exe"), "--silent", "--test-root", root));
        Assert.True(File.Exists(Path.Combine(dir, "DiskLens.exe")));
    }

    [InstallerFact]
    public void Corrupted_copy_is_refused_with_exit_code_4()
    {
        string setup = FindInstaller()!;
        using var t = new TempDir();
        string copy = Path.Combine(t.Path, "DiskLensSetup.exe");
        byte[] bytes = File.ReadAllBytes(setup);
        long len = bytes.Length;
        bytes[len - PayloadTrailer.Size - 1000] ^= 0x42; // inside the payload
        File.WriteAllBytes(copy, bytes);
        string root = Path.Combine(t.Path, "root");
        Assert.Equal(4, Run(copy, "--silent", "--test-root", root));
        Assert.False(Directory.Exists(Path.Combine(root, "Programs")));

        File.WriteAllBytes(copy, File.ReadAllBytes(setup)[..^4096]); // truncated download
        Assert.Equal(4, Run(copy, "--silent", "--test-root", root));
        Assert.False(Directory.Exists(Path.Combine(root, "Programs")));
    }

    [InstallerFact]
    public void Interactive_install_cancel_and_uninstall_through_the_dialog()
    {
        // packaging-ux-2: the default double-click path (TaskDialog, page navigation, the [UnmanagedCallersOnly]
        // callback in the AOT build, interactive exit codes), driven like a user.
        string setup = FindInstaller()!;
        var realBefore = RealState();
        using var t = new TempDir();
        string root = Path.Combine(t.Path, "root");
        string dir = Path.Combine(root, "Programs", "DiskLens");

        // Cancel on the confirm page → 2, nothing written.
        using (var p = StartHidden(setup, "--test-root " + Q(root) + " --lang en"))
        {
            try
            {
                nint dlg = DialogDriver.WaitForDialog(pid => pid == p.Id, "DiskLens Setup", UiTimeout, p);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "Install", "Cancel");
                DialogDriver.Click(dlg, 2);
                Assert.True(p.WaitForExit(60_000));
                Assert.Equal(2, p.ExitCode);
            }
            finally { Kill(p); }
        }
        Assert.False(Directory.Exists(Path.Combine(root, "Programs")));

        // Install → progress → Done → Close → 0 (Turkish UI).
        using (var p = StartHidden(setup, "--test-root " + Q(root) + " --lang tr"))
        {
            try
            {
                nint dlg = DialogDriver.WaitForDialog(pid => pid == p.Id, "DiskLens Kurulumu", UiTimeout, p);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "Kur", "İptal");
                DialogDriver.Click(dlg, 100);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "DiskLens'i başlat", "Kapat");
                DialogDriver.Click(dlg, 102);
                Assert.True(p.WaitForExit(60_000));
                Assert.Equal(0, p.ExitCode);
            }
            finally { Kill(p); }
        }
        Assert.True(File.Exists(Path.Combine(dir, "DiskLens.exe")));
        Assert.True(File.Exists(Path.Combine(root, "Desktop", "DiskLens.lnk")));

        // Running page: an exe runs from the install folder. "Close DiskLens" cannot close it (no window): the button
        // stays usable instead of a misleading 8 s "closing…" (packaging-ux-1); Retry after it exits goes on to Done.
        string helper = Path.Combine(dir, "helper.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), helper);
        var running = StartHidden(helper, "-n 120 127.0.0.1");
        using (var p = StartHidden(setup, "--test-root " + Q(root) + " --lang en"))
        {
            try
            {
                nint dlg = DialogDriver.WaitForDialog(pid => pid == p.Id, "DiskLens Setup", UiTimeout, p);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "Reinstall", "Cancel");
                DialogDriver.Click(dlg, 100);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "Retry", "Close DiskLens", "Cancel");
                DialogDriver.Click(dlg, 103);
                Thread.Sleep(1500);
                Assert.True(DialogDriver.Buttons(dlg).Single(b => b.Text == "Close DiskLens").Enabled);
                Kill(running);
                DialogDriver.Click(dlg, 4);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "Start DiskLens", "Close");
                DialogDriver.Click(dlg, 102);
                Assert.True(p.WaitForExit(60_000));
                Assert.Equal(0, p.ExitCode);
            }
            finally
            {
                Kill(p);
                Kill(running);
                running.Dispose();
            }
        }
        string log = TextFiles.ReadShared(Path.Combine(root, "setup.log"));
        Assert.Contains("Asked 1 process(es) to close (0 window(s)).", log, StringComparison.Ordinal);
        Assert.Contains("Running from the install folder: helper#", log, StringComparison.Ordinal); // the page names the program
        File.Delete(helper);

        // Interactive uninstall: the dialog belongs to the relocated copy; the parent returns its exit code.
        string tempDir = Path.Combine(root, "Temp");
        using (var parent = StartHidden(Path.Combine(dir, "Uninstall.exe"), "--test-root " + Q(root) + " --lang en"))
        {
            try
            {
                nint dlg = DialogDriver.WaitForDialog(pid => IsUnder(pid, tempDir), "Uninstall DiskLens", UiTimeout, parent);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "Uninstall", "Cancel");
                DialogDriver.Click(dlg, 100);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "Close");
                Assert.False(parent.HasExited); // waits for the copy
                DialogDriver.Click(dlg, 102);
                Assert.True(parent.WaitForExit(60_000));
                Assert.Equal(0, parent.ExitCode);
            }
            finally { Kill(parent); }
        }
        Assert.False(Directory.Exists(dir));
        Assert.False(File.Exists(Path.Combine(root, "Desktop", "DiskLens.lnk")));
        WaitForRelocationCleanup(root);
        Assert.Equal(realBefore, RealState());
    }

    [InstallerFact]
    public void No_dll_is_loaded_from_the_folder_the_setup_runs_from()
    {
        // safety-1: the CoreCLR single-file setup mapped a planted kernel32.dll / BCrypt.dll from its own folder (e.g.
        // Downloads). Genuine System32 copies are planted next to the exe; none may be mapped from there.
        string setup = FindInstaller()!;
        using var t = new TempDir();
        string downloads = t.Sub("Downloads");
        string exe = Path.Combine(downloads, "DiskLensSetup.exe");
        File.Copy(setup, exe);
        int planted = 0;
        foreach (string name in PlantedDlls)
        {
            string src = Path.Combine(Environment.SystemDirectory, name + ".dll");
            if (!File.Exists(src)) continue;
            File.Copy(src, Path.Combine(downloads, name + ".dll"));
            planted++;
        }
        output.WriteLine(planted + " genuine System32 DLLs planted next to the setup");
        Assert.True(planted > 50);
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string root = Path.Combine(t.Path, "root");

        // 1. Startup, static imports and the TaskDialog (usage page).
        using (var p = StartHidden(exe, "--help --lang en", workingDir: downloads))
        {
            try
            {
                nint dlg = DialogDriver.WaitForDialog(pid => pid == p.Id, "DiskLens Setup: command line", UiTimeout, p);
                Thread.Sleep(500);
                ModuleProbe.MappedFrom(p, downloads, mapped);
                DialogDriver.Click(dlg, 102);
                Assert.True(p.WaitForExit(30_000));
            }
            finally { Kill(p); }
        }

        // 2. A whole interactive install (hashing, Brotli, tar, COM shell links, known folders, process list), checked on
        //    the Done page: lazily loaded DLLs stay mapped, so everything the install loaded is visible there.
        using (var p = StartHidden(exe, "--test-root " + Q(root) + " --lang en", workingDir: downloads))
        {
            try
            {
                nint dlg = DialogDriver.WaitForDialog(pid => pid == p.Id, "DiskLens Setup", UiTimeout, p);
                DialogDriver.Click(dlg, 100);
                var sw = Stopwatch.StartNew();
                while (!DialogDriver.ButtonTexts(dlg).Contains("Start DiskLens") && sw.Elapsed < UiTimeout)
                {
                    ModuleProbe.MappedFrom(p, downloads, mapped);
                    Thread.Sleep(20);
                }
                ModuleProbe.MappedFrom(p, downloads, mapped);
                DialogDriver.WaitForButtons(dlg, UiTimeout, "Start DiskLens", "Close");
                DialogDriver.Click(dlg, 102);
                Assert.True(p.WaitForExit(30_000));
                Assert.Equal(0, p.ExitCode);
            }
            finally { Kill(p); }
        }

        // 3. Silent uninstall of that install by the downloaded copy's sibling (the installed Uninstall.exe runs from
        //    the install folder; here the setup itself handles --uninstall from Downloads).
        using (var p = StartHidden(exe, "--uninstall --silent --test-root " + Q(root), workingDir: downloads))
        {
            try
            {
                while (!p.HasExited) { ModuleProbe.MappedFrom(p, downloads, mapped); Thread.Sleep(10); }
                Assert.Equal(0, p.ExitCode);
            }
            finally { Kill(p); }
        }
        mapped.Remove(exe);
        Assert.True(mapped.Count == 0, "mapped from the setup folder: " + ModuleProbe.Describe(mapped));
    }

    /// <summary>Genuine System32 DLLs planted next to the setup: KnownDLLs, the setup's static imports, and what the OS loads for it.</summary>
    private static readonly string[] PlantedDlls =
    [
        "kernel32", "ntdll", "kernelbase", "bcrypt", "bcryptprimitives", "version", "comctl32", "advapi32", "user32", "ole32", "oleaut32",
        "shell32", "combase", "shlwapi", "gdi32", "gdi32full", "win32u", "msvcp_win", "ucrtbase", "msvcrt", "rpcrt4", "sechost", "imm32",
        "uxtheme", "dwmapi", "propsys", "windows.storage", "cfgmgr32", "shcore", "msctf", "textinputframework", "coremessaging",
        "coreuicomponents", "wintypes", "kernel.appcore", "cryptbase", "apphelp", "profapi", "powrprof", "umpdc", "wldp", "clbcatq", "ntmarta",
        "crypt32", "msasn1", "sspicli", "secur32", "ws2_32", "iphlpapi", "dnsapi", "userenv", "winmm", "dbghelp", "dbgcore", "psapi",
        "wtsapi32", "mpr", "netapi32", "cryptsp", "rsaenh", "ncrypt", "ntasn1", "dpapi", "edputil", "urlmon", "iertutil", "srpapi", "oleacc",
        "dui70", "duser", "xmllite", "atlthunk", "winsta", "uiautomationcore", "sxs", "dxgi", "d3d11", "wininet", "windowscodecs",
        "policymanager", "twinapi.appcore", "directmanipulation", "cryptnet", "wintrust", "imagehlp", "devobj", "setupapi", "ntshrui",
        "cscapi", "linkinfo", "explorerframe", "thumbcache", "dcomp", "d2d1", "dwrite", "textshaping", "bcp47langs", "bcp47mrm", "mrmcorer",
        "windows.ui", "ninput", "oleaccrc", "mlang", "actxprxy", "comdlg32", "normaliz", "nsi", "wldap32",
    ];

    private static bool IsUnder(int pid, string folder)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            string? path = p.MainModule?.FileName;
            return path != null && Core.Locations.SetupEnvironment.IsSameOrUnder(path, folder);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void WaitForRelocationCleanup(string root)
    {
        // The relocated copy's folder (with both uninstaller images) is removed by a delayed cmd after both exited.
        string tempDir = Path.Combine(root, "Temp");
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(60) && Directory.Exists(tempDir) && Directory.EnumerateFileSystemEntries(tempDir).Any()) Thread.Sleep(250);
        Assert.True(!Directory.Exists(tempDir) || !Directory.EnumerateFileSystemEntries(tempDir).Any(), "relocated uninstaller not cleaned up");
    }

    private static string Q(string path) => "\"" + path + "\"";

    private static Process StartHidden(string exe, string arguments, string? workingDir = null)
    {
        var psi = new ProcessStartInfo(exe, arguments) { UseShellExecute = false, CreateNoWindow = true };
        if (workingDir != null) psi.WorkingDirectory = workingDir;
        return Process.Start(psi)!;
    }

    private static void Kill(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            p.WaitForExit(10_000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private int Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi)!;
        Assert.True(p.WaitForExit(180_000), exe + " did not exit");
        output.WriteLine(Path.GetFileName(exe) + " " + string.Join(' ', args) + " → " + p.ExitCode + " (" + sw.ElapsedMilliseconds + " ms)");
        return p.ExitCode;
    }

    /// <summary>Read-only fingerprint of the real per-user locations an install would touch.</summary>
    private static string RealState()
    {
        var env = Core.Locations.SetupEnvironment.CreateReal();
        var parts = new List<string>
        {
            "dir=" + Directory.Exists(env.DefaultInstallDir),
            "start=" + Stamp(env.StartMenuShortcut),
            "desktop=" + Stamp(env.DesktopShortcut),
            "roaming=" + Directory.Exists(env.RoamingSettingsDir),
            "local=" + Directory.Exists(env.LocalSettingsDir),
        };
        using (var k = Registry.CurrentUser.OpenSubKey(SetupConstants.UninstallKeyPath))
            parts.Add("uninstallKey=" + (k == null ? "-" : string.Join(",", k.GetValueNames().Select(n => n + "=" + k.GetValue(n)))));
        foreach (string target in SetupConstants.ShellVerbTargets)
        {
            using var k = Registry.CurrentUser.OpenSubKey(SetupConstants.ShellVerbKeyPath(target) + "\\command");
            parts.Add(target + "=" + (k?.GetValue("") ?? "-"));
        }
        return string.Join("\n", parts);
    }

    private static string Stamp(string file) => File.Exists(file) ? File.GetLastWriteTimeUtc(file).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";
}

[CollectionDefinition("Installer", DisableParallelization = true)]
public sealed class InstallerCollection;
