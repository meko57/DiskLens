using System.Diagnostics;
using DiskLens.App.Services;
using DiskLens.App.Startup;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Tests;

public class CommandLineTests
{
    [Fact]
    public void Parses_switches_and_path()
    {
        var o = CommandLine.Parse(["--engine", "mft", "--threads", "8", "--lang", "EN", "--no-live", "--restarted", "--new-window", @"C:\Windows"]);
        Assert.Equal(ScanEngineKind.Mft, o.Engine);
        Assert.Equal(8, o.Threads);
        Assert.Equal("en", o.Language);
        Assert.True(o.NoLive);
        Assert.True(o.Restarted);
        Assert.True(o.NewWindow);
        Assert.Equal(@"C:\Windows", o.Path);
        Assert.Empty(o.Errors);
    }

    [Fact]
    public void Reports_bad_values_without_throwing()
    {
        var o = CommandLine.Parse(["--engine", "warp", "--threads", "lots", "--bogus", "--lang", "de"]);
        Assert.Null(o.Engine);
        Assert.Null(o.Threads);
        Assert.Null(o.Language);
        Assert.Equal(4, o.Errors.Count);
        Assert.Null(o.Path);
    }

    [Theory]
    [InlineData("C:\"", @"C:\")]              // "%V" on a drive root through CommandLineToArgvW
    [InlineData("C:", @"C:\")]
    [InlineData("\"C:\\\"", @"C:\")]
    [InlineData(@"D:\a b\", @"D:\a b")]
    [InlineData("D:\\a b\"", @"D:\a b")]      // "D:\a b\" mangled the same way
    [InlineData(@"\\?\C:\Windows", @"C:\Windows")]
    [InlineData(@"  C:\Windows\  ", @"C:\Windows")]
    public void Repairs_and_normalizes_paths(string raw, string expected)
    {
        var o = CommandLine.Parse([raw]);
        Assert.Equal(expected, o.Path);
    }

    [Fact]
    public void Volume_guid_paths_are_kept()
    {
        const string vol = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\";
        Assert.Equal(vol, CommandLine.Parse([vol]).Path);
    }

    [Fact]
    public void Argument_list_puts_flags_first_and_path_last_and_round_trips_in_process()
    {
        var o = new CommandLineOptions { Engine = ScanEngineKind.Dir, Threads = 3, Language = "tr", NoLive = true, Restarted = true, Path = @"D:\a b" };
        var list = CommandLine.ToArgumentList(o);
        Assert.Equal(@"D:\a b", list[^1]);
        Assert.Equal("--engine", list[0]);
        var back = CommandLine.Parse(list);
        Assert.Equal(o.Engine, back.Engine);
        Assert.Equal(o.Threads, back.Threads);
        Assert.Equal(o.Language, back.Language);
        Assert.Equal(o.NoLive, back.NoLive);
        Assert.Equal(o.Restarted, back.Restarted);
        Assert.Equal(o.Path, back.Path);
    }

    [Fact]
    public void Elevated_restart_start_info_uses_runas_and_argument_list()
    {
        var psi = ElevationService.BuildStartInfo(@"C:\x\DiskLens.exe", new CommandLineOptions { Engine = ScanEngineKind.Auto }, @"C:\");
        Assert.Equal("runas", psi.Verb);
        Assert.True(psi.UseShellExecute);
        Assert.Equal(new[] { "--engine", "auto", "--restarted", @"C:\" }, psi.ArgumentList);
        Assert.Equal("", psi.Arguments);
    }

    public static TheoryData<string> RoundTripPaths()
    {
        var data = new TheoryData<string> { @"C:\", @"D:\a b\", @"C:\Program Files\dotnet\", "C:\\x\"y" };
        try
        {
            string? guid = VolumeInspector.Inspect(@"C:\").VolumeGuidPath;
            if (!string.IsNullOrEmpty(guid)) data.Add(guid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return data;
    }

    /// <summary>
    /// Real child process: the argv the elevated restart would produce (ArgumentList → CommandLineToArgvW) must
    /// arrive unchanged, flags must survive a trailing backslash in the path, and the path must normalize.
    /// </summary>
    [Theory]
    [MemberData(nameof(RoundTripPaths))]
    public void Argv_round_trips_through_a_real_child_process(string path)
    {
        string? exe = FindExe();
        Assert.True(exe != null, "DiskLens.exe not found next to the tests or in the App output folder.");
        using var tmp = new TempDir();
        string echo = Path.Combine(tmp.Path, "echo.txt");

        var psi = ElevationService.BuildStartInfo(exe!, new CommandLineOptions { Engine = ScanEngineKind.Mft }, path, elevate: false);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.ArgumentList.Insert(0, echo);
        psi.ArgumentList.Insert(0, "--echo-args");
        var expected = psi.ArgumentList.ToArray();

        using var p = Process.Start(psi)!;
        Assert.True(p.WaitForExit(30_000));
        Assert.Equal(0, p.ExitCode);

        var lines = File.ReadAllLines(echo);
        var args = lines.Where(l => l.StartsWith("arg=", StringComparison.Ordinal)).Select(l => l[4..]).ToArray();
        Assert.Equal(expected, args);
        Assert.Contains("restarted=1", lines);
        Assert.Contains("engine=Mft", lines);
        string parsed = lines.Single(l => l.StartsWith("path=", StringComparison.Ordinal))[5..];
        Assert.Equal(CommandLine.TryNormalizePath(path, out _), parsed);
    }

    /// <summary>
    /// Same argv through ShellExecuteEx (UseShellExecute = true, as the elevated restart does), only without the
    /// "runas" verb so no UAC prompt appears.
    /// </summary>
    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:\a b\")]
    public void Argv_round_trips_through_shell_execute(string path)
    {
        string? exe = FindExe();
        Assert.True(exe != null, "DiskLens.exe not found.");
        using var tmp = new TempDir();
        string echo = Path.Combine(tmp.Path, "echo.txt");
        var psi = ElevationService.BuildStartInfo(exe!, new CommandLineOptions(), path, elevate: false);
        Assert.True(psi.UseShellExecute);
        psi.WindowStyle = ProcessWindowStyle.Hidden;
        psi.ArgumentList.Insert(0, echo);
        psi.ArgumentList.Insert(0, "--echo-args");
        var expected = psi.ArgumentList.ToArray();
        using var p = Process.Start(psi)!;
        Assert.True(p.WaitForExit(30_000));
        var args = File.ReadAllLines(echo).Where(l => l.StartsWith("arg=", StringComparison.Ordinal)).Select(l => l[4..]).ToArray();
        Assert.Equal(expected, args);
    }

    internal static string? FindExe()
    {
        string baseDir = AppContext.BaseDirectory;
        string local = Path.Combine(baseDir, "DiskLens.exe");
        if (File.Exists(local)) return local;
        // artifacts\app\bin\DiskLens.App.Tests\debug_win-x64 → artifacts\app\bin\DiskLens.App\debug_win-x64
        var dir = new DirectoryInfo(baseDir.TrimEnd('\\'));
        string? sibling = dir.Parent?.Parent is DirectoryInfo bin ? Path.Combine(bin.FullName, "DiskLens.App", dir.Name, "DiskLens.exe") : null;
        return sibling != null && File.Exists(sibling) ? sibling : null;
    }
}
