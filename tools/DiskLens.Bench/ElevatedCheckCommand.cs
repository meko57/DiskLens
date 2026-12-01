using DiskLens.Core.Scanning;

namespace DiskLens.Bench;

/// <summary>
/// <c>elevated-check</c>: the admin-only half of the validation (plan M3/M8). When elevated it runs
/// <c>scan --engine mft</c> and <c>compare --engines mft,dir</c> on C:\ and D:\ (each that exists and is local NTFS),
/// then a short USN <c>live-check</c> under %TEMP% (on C:), and prints one summary line. Not elevated: prints
/// instructions and exits 3.
/// </summary>
internal static class ElevatedCheckCommand
{
    private static readonly string[] Targets = [@"C:\", @"D:\"];

    public static int Run(BenchOptions o)
    {
        if (!Privileges.IsElevated)
        {
            Console.Error.WriteLine("""
                elevated-check needs an elevated (administrator) process: the MFT engine opens the raw volume and the
                USN live check reads the change journal. Open "Terminal (Admin)" in the repository and run:
                  & "C:\Program Files\dotnet\dotnet.exe" build tools\DiskLens.Bench -c Release --artifacts-path artifacts\bench
                  & artifacts\bench\bin\DiskLens.Bench\release_win-x64\DiskLens.Bench.exe elevated-check
                (scripts\bench-matrix.ps1 and scripts\live-check.ps1 -Usn also add the MFT / USN runs when elevated).
                The non-admin checks are: scan, compare --engines dir,reference, treemap and live-check --watcher dir.
                """);
            return JsonLine.Error("not elevated", 3, "run elevated-check from an elevated (administrator) prompt");
        }

        bool ok = true;
        var summary = new JsonLine().Str("kind", "elevatedCheck");
        foreach (string target in Targets)
        {
            string key = target[..1].ToLowerInvariant();
            if (!Directory.Exists(target))
            {
                summary.Str(key, "missing");
                continue;
            }
            var volume = VolumeInspector.Inspect(target);
            if (!EngineFactory.MftUsable(volume))
            {
                summary.Str(key, "skipped: " + volume.FileSystem + " " + volume.DriveType);
                continue;
            }

            JsonLine? scan = null;
            var so = o.Clone();
            so.Engine = EngineChoice.Mft;
            so.Repeat = 1;
            // Plan M3 / design cross-check 3: root Allocated *plus the NTFS metafiles* against the used space, so the
            // scan step keeps $MFT, $LogFile, ... under the synthetic metadata node (the compare step does not).
            so.ShowMeta = true;
            int scanExit = ScanCommand.Run(target, so, j => scan = j);

            JsonLine? cmp = null;
            var co = o.Clone();
            co.Engines = [EngineChoice.Mft, EngineChoice.Dir];
            int cmpExit = CompareCommand.Run(target, co, j => cmp = j);

            var t = new JsonLine().Num("scanExit", scanExit).Num("compareExit", cmpExit);
            if (scan != null)
            {
                double pct = scan.GetDouble("allocPctOfUsed");
                t.Num("mftMs", scan.GetLong("ms"))
                    .Num("nodes", scan.GetLong("nodes"))
                    .Num("recordsParsed", scan.GetLong("recordsParsed"))
                    .Dbl("readMBps", scan.GetDouble("readMBps"), "0.0")
                    .Dbl("allocPctOfUsed", pct, "0.00")
                    // Informational (not part of "ok"): VSS diff areas, reserved storage and ReFS block cloning move it.
                    .Raw("allocWithin2PctOfUsed", double.IsFinite(pct) ? (Math.Abs(pct - 100) <= 2 ? "true" : "false") : "null")
                    .Bool("usnCaptured", scan.GetBool("usnCaptured"))
                    .Num("peakWorkingSet", scan.GetLong("peakWorkingSet"));
                if (scan.TryGet("bytesPerNode", out string bpn)) t.Raw("bytesPerNode", bpn);
            }
            if (cmp != null)
            {
                t.Bool("compareOk", cmp.GetBool("ok"))
                    .Num("differences", cmp.GetLong("differences"))
                    .Num("unexplained", cmp.GetLong("unexplained"))
                    .Num("sizeDelta", cmp.GetLong("sizeDelta"))
                    .Num("allocDelta", cmp.GetLong("allocDelta"))
                    .Num("filesDelta", cmp.GetLong("filesDelta"));
                if (cmp.TryGet("categories", out string cats)) t.Raw("categories", cats);
            }
            ok &= scanExit == 0 && cmpExit == 0;
            summary.Obj(key, t);
        }

        // Short USN live check under %TEMP% (on C:).
        JsonLine? live = null;
        var lo = o.Clone();
        lo.Watcher = WatcherChoice.Usn;
        lo.Files ??= 2000;
        lo.BigMb ??= 128;
        string tempRoot = Path.Combine(Path.GetTempPath(), "DiskLens.Bench");
        int liveExit = LiveCheckCommand.Run(tempRoot, lo, j => live = j);
        try
        {
            if (Directory.Exists(tempRoot) && !Directory.EnumerateFileSystemEntries(tempRoot).Any()) Directory.Delete(tempRoot);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var l = new JsonLine().Num("exit", liveExit);
        if (live != null)
        {
            l.Str("watcher", live.TryGet("watcher", out string w) ? w.Trim('"') : "?")
                .Num("events", live.GetLong("events"))
                .Num("batches", live.GetLong("batches"))
                .Dbl("maxLockHoldMs", live.GetDouble("maxLockHoldMs"), "0.000")
                .Dbl("convergenceMs", live.GetDouble("convergenceMs"), "0")
                .Num("diffCount", live.GetLong("diffCount"))
                .Num("consistencyDiffs", live.GetLong("consistencyDiffs"));
        }
        ok &= liveExit == 0;
        summary.Obj("usnLiveCheck", l).Bool("ok", ok);
        summary.Print();
        return ok ? 0 : 1;
    }
}
