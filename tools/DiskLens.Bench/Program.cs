using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;

namespace DiskLens.Bench;

/// <summary>
/// Measurement / validation CLI. Every result is one JSON line on stdout (see README.md).
/// <code>
/// DiskLens.Bench scan &lt;path&gt; [--engine dir|reference|mft|auto] [--threads N] [--repeat K] [--no-dedup] [--show-meta] [--memory] [--alloc]
///                              [--compressed auto|gated|wof|never] [--dir-mode extd|both|full|find]
/// DiskLens.Bench compare &lt;path&gt; [--engines mft,dir|dir,reference|mft,reference] [--limit N]
/// DiskLens.Bench treemap &lt;path&gt; [--width 3840 --height 2160] [--mode size|alloc|count] [--shading cushion|flat]
///                                 [--layout nested|leaves] [--theme light|dark] [--repeat K] [--png out.png]
/// DiskLens.Bench live-check &lt;dir&gt; [--files 10000] [--big-mb 1024] [--watcher auto|dir|usn] [--timeout 120] [--keep]
/// DiskLens.Bench elevated-check [--files 2000] [--big-mb 128]
/// DiskLens.Bench links &lt;path&gt; [--limit N]
/// DiskLens.Bench selftest
/// </code>
/// Exit codes: 0 ok, 1 check failed / differences, 2 usage, 3 needs elevation (or the MFT/USN path is unavailable).
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 1) return Usage(null);
        string command = args[0].ToLowerInvariant();
        if (command is not ("scan" or "compare" or "treemap" or "live-check" or "elevated-check" or "links" or "selftest"))
            return Usage("unknown command " + args[0]);
        bool takesPath = command is not ("elevated-check" or "selftest");
        if (takesPath && args.Length < 2) return Usage("missing <path>");
        var options = BenchOptions.Parse(command, args.AsSpan(takesPath ? 2 : 1), out string? error);
        if (options == null) return Usage(error);
        NtDll.TryExposePlaceholders();

        if (command == "selftest") return SelfTestCommand.Run();
        if (command == "elevated-check") return ElevatedCheckCommand.Run(options);
        if (command == "live-check") return LiveCheckCommand.Run(Path.GetFullPath(args[1]), options);

        string path = PathNormalizer.Normalize(args[1]);
        if (!Directory.Exists(path))
        {
            JsonLine.Error("not a directory: " + path, 2);
            return 2;
        }
        return command switch
        {
            "scan" => ScanCommand.Run(path, options),
            "compare" => CompareCommand.Run(path, options),
            "treemap" => TreemapCommand.Run(path, options),
            "links" => Links(path, options),
            _ => Usage("unknown command " + args[0]),
        };
    }

    private static int Usage(string? error)
    {
        if (error != null) Console.Error.WriteLine("error: " + error);
        Console.Error.WriteLine("""
            usage: DiskLens.Bench scan <path> [--engine dir|reference|mft|auto] [--threads N] [--repeat K] [--no-dedup]
                                  [--show-meta] [--memory] [--alloc] [--no-release] [--compressed auto|gated|wof|never] [--dir-mode extd|both|full|find]
                   DiskLens.Bench compare <path> [--engines mft,dir|dir,reference|mft,reference] [--limit N] [--threads N]
                   DiskLens.Bench treemap <path> [--width 3840] [--height 2160] [--mode size|alloc|count]
                                  [--shading cushion|flat] [--layout nested|leaves] [--theme light|dark] [--repeat K] [--png out.png]
                   DiskLens.Bench live-check <dir> [--files 10000] [--big-mb 1024] [--watcher auto|dir|usn] [--timeout 120] [--keep]
                   DiskLens.Bench elevated-check [--files 2000] [--big-mb 128]
                   DiskLens.Bench links <path> [--limit N]
                   DiskLens.Bench selftest
            exit codes: 0 ok, 1 differences/failure, 2 usage, 3 needs elevation / MFT or USN unavailable
            """);
        return 2;
    }

    /// <summary>Hard-link groups whose directory entries disagree on size/alloc (stale entries), before any re-query.</summary>
    private static int Links(string path, BenchOptions o)
    {
        var request = new ScanRequest
        {
            RootPath = path,
            Options = o.ScanOptions(countLinksOnce: !o.NoDedup),
        };
        var engine = new DirScanEngine(o.DirSettings with { RequeryStaleHardLinks = false });
        var session = ScanRunner.Run(request, [engine]);
        using var store = session.Store;
        if (store == null) return JsonLine.Error("scan failed: " + session.Fault?.Message, 1);
        int groups = 0, disagree = 0;
        foreach (var (fileId, nodes) in store.HardLinks.Snapshot().OrderBy(g => g.Key))
        {
            groups++;
            bool differ = nodes.Any(n => store.Size[n] != store.Size[nodes[0]] || store.Alloc[n] != store.Alloc[nodes[0]]);
            if (!differ) continue;
            if (disagree++ >= o.Limit) continue;
            var j = new JsonLine().Str("kind", "staleLink").Num("record", (long)fileId);
            foreach (uint n in nodes)
                j.Str(PathBuilder.GetRelativePath(store, NodeStore.RootNode, n),
                    $"size={store.Size[n]} alloc={store.Alloc[n]} mtime={store.MTime[n]} flags={store.GetFlags(n)}");
            j.Print();
        }
        new JsonLine().Str("kind", "summary").Num("groups", groups).Num("disagreeing", disagree).Print();
        return 0;
    }
}
