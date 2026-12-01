using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Metadata;
using DiskLens.Live.Usn;

namespace DiskLens.Live.Tests;

/// <summary>A unique directory under %TEMP%\DiskLens.LiveTests, deleted on dispose.</summary>
internal sealed class TempTree : IDisposable
{
    public TempTree(string name)
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "DiskLens.LiveTests");
        System.IO.Directory.CreateDirectory(baseDir);
        string root = Path.Combine(baseDir, name + "-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(root);
        // %TEMP% is usually an 8.3 path (ALPEMI~1): normalize like the App does.
        Root = PathNormalizer.ResolveFinalPath(root);
    }

    public string Root { get; }

    public string P(string rel) => Path.Combine(Root, rel);

    public string File(string rel, int size, byte fill = 0x5A)
    {
        string full = P(rel);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var data = new byte[size];
        Array.Fill(data, fill);
        System.IO.File.WriteAllBytes(full, data);
        return full;
    }

    public string Dir(string rel)
    {
        string full = P(rel);
        System.IO.Directory.CreateDirectory(full);
        return full;
    }

    public void Dispose()
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                if (System.IO.Directory.Exists(Root)) System.IO.Directory.Delete(Root, recursive: true);
                return;
            }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}

/// <summary>Per-path view of a store used to compare a live store with a fresh scan.</summary>
internal static class StoreSnapshot
{
    public readonly record struct Entry(bool IsDir, long Size, long Alloc, long Files, long Dirs);

    public static SortedDictionary<string, Entry> Take(NodeStore s, uint start = NodeStore.RootNode)
    {
        s.Lock.EnterReadLock();
        try
        {
            var result = new SortedDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<(uint Node, string Rel)>();
            stack.Push((start, ""));
            while (stack.Count > 0)
            {
                var (n, rel) = stack.Pop();
                if (s.IsDir(n))
                {
                    uint d = s.DirIdOf[n];
                    result[rel] = new Entry(true, s.Dirs.TotSize[d], s.Dirs.TotAlloc[d], s.Dirs.Files[d], s.Dirs.Dirs[d]);
                    foreach (uint c in s.GetChildren(d))
                        if (s.IsLive(c)) stack.Push((c, rel.Length == 0 ? s.GetNameString(c) : rel + "\\" + s.GetNameString(c)));
                }
                else
                {
                    result[rel] = new Entry(false, s.Size[n], s.Alloc[n], s.IsCounted(n) ? 1 : 0, 0);
                }
            }
            return result;
        }
        finally
        {
            s.Lock.ExitReadLock();
        }
    }

    public static string Diff(SortedDictionary<string, Entry> expected, SortedDictionary<string, Entry> actual)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var kv in expected)
        {
            if (!actual.TryGetValue(kv.Key, out var a)) sb.Append("missing: ").Append(kv.Key).Append(' ').Append(kv.Value).AppendLine();
            else if (a != kv.Value) sb.Append("differs: ").Append(kv.Key).Append(" expected ").Append(kv.Value).Append(" actual ").Append(a).AppendLine();
        }
        foreach (var kv in actual)
            if (!expected.ContainsKey(kv.Key)) sb.Append("extra: ").Append(kv.Key).Append(' ').Append(kv.Value).AppendLine();
        return sb.ToString();
    }

    /// <summary>Exact totals: RecomputeAll from scratch must not change any live directory's aggregate.</summary>
    public static void AssertConsistent(NodeStore s)
    {
        s.Lock.EnterWriteLock();
        try
        {
            var before = DirTotals(s);
            Aggregator.RecomputeAll(s);
            var after = DirTotals(s);
            Assert.Equal(before, after);
        }
        finally
        {
            s.Lock.ExitWriteLock();
        }
    }

    private static List<(uint Dir, long Size, long Alloc, uint Files, uint Dirs, uint Errors, long MTime)> DirTotals(NodeStore s)
    {
        var list = new List<(uint, long, long, uint, uint, uint, long)>();
        uint n = s.Dirs.ReadableCount;
        for (uint d = 0; d < n; d++)
        {
            if (!s.IsLive(s.Dirs.Node[d])) continue;
            list.Add((d, s.Dirs.TotSize[d], s.Dirs.TotAlloc[d], s.Dirs.Files[d], s.Dirs.Dirs[d], s.Dirs.Errors[d], s.Dirs.LatestMTime[d]));
        }
        return list;
    }

    /// <summary>Fresh reference scan of <paramref name="root"/> (finalized store; caller disposes).</summary>
    public static NodeStore FreshScan(string root)
    {
        var session = ScanRunner.Run(new ScanRequest { RootPath = root, Engine = ScanEngineKind.Reference }, [new ReferenceWalker()]);
        Assert.Null(session.Fault);
        return session.Store!;
    }

    /// <summary>Waits until no batch was applied for <paramref name="quiet"/> (or the timeout).</summary>
    public static void WaitForQuiescence(ILiveWatcher watcher, TimeSpan quiet, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        long quietTicks = (long)(quiet.TotalSeconds * Stopwatch.Frequency);
        long start = Stopwatch.GetTimestamp();
        while (sw.Elapsed < timeout)
        {
            Thread.Sleep(100);
            long last = Math.Max(start, watcher.Counters.LastBatchTimestamp);
            if (Stopwatch.GetTimestamp() - last >= quietTicks) return;
        }
    }

    /// <summary>Fresh directory-engine scan of <paramref name="root"/> (same size semantics as a Dir-engine live store).</summary>
    public static NodeStore FreshDirScan(string root)
    {
        var session = ScanRunner.Run(new ScanRequest { RootPath = root, Engine = ScanEngineKind.Dir }, [new DiskLens.Engines.Dir.DirScanEngine()]);
        Assert.Null(session.Fault);
        return session.Store!;
    }

    /// <summary>Quiescence, then compare with a fresh scan; retries (late SIZE/LAST_WRITE notifications) until the timeout.</summary>
    public static void AssertEventuallyMatches(ILiveWatcher watcher, NodeStore live, string root, TimeSpan timeout,
        uint liveStart = NodeStore.RootNode, Func<string, NodeStore>? freshScan = null)
    {
        var sw = Stopwatch.StartNew();
        string diff = "";
        while (true)
        {
            WaitForQuiescence(watcher, TimeSpan.FromSeconds(2), timeout);
            using var fresh = (freshScan ?? FreshScan)(root);
            var expected = Take(fresh);
            var actual = Take(live, liveStart);
            diff = Diff(expected, actual);
            if (diff.Length == 0) return;
            if (sw.Elapsed > timeout)
                Assert.Fail($"Live store differs from a fresh scan after {sw.Elapsed}:{Environment.NewLine}{diff}" +
                            $"state={watcher.State} batches={watcher.Counters.Batches} ops={watcher.Counters.Operations} " +
                            $"rescans={watcher.Counters.Rescans} overflows={watcher.Counters.Overflows} lastError={watcher.Counters.LastError}");
            Thread.Sleep(500);
        }
    }
}

/// <summary>In-memory metadata source for pure applier tests.</summary>
internal sealed class FakeMetadataSource : IFileMetadataSource
{
    public readonly Dictionary<ulong, FileMetadata> ById = new();
    public readonly Dictionary<string, FileMetadata> ByPath = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<ulong> IdQueries = new();
    public readonly List<string> PathQueries = new();
    /// <summary>When set, queries issued while this store's write lock is held (on the calling thread) are counted.</summary>
    public NodeStore? LockProbe;
    public int QueriesUnderLock;

    private void Probe()
    {
        if (LockProbe != null && LockProbe.Lock.IsWriteLockHeld) QueriesUnderLock++;
    }

    public MetadataStatus TryQuery(ulong fileId, uint attributesHint, out FileMetadata meta)
    {
        Probe();
        IdQueries.Add(fileId);
        if (ById.TryGetValue(fileId, out meta)) return meta.Status;
        meta = new FileMetadata { Status = MetadataStatus.NotFound };
        return MetadataStatus.NotFound;
    }

    public MetadataStatus TryQuery(string fullPath, out FileMetadata meta)
    {
        Probe();
        PathQueries.Add(fullPath);
        if (ByPath.TryGetValue(fullPath.TrimEnd('\\'), out meta)) return meta.Status;
        meta = new FileMetadata { Status = MetadataStatus.NotFound };
        return MetadataStatus.NotFound;
    }

    public static FileMetadata File(long size, ulong id = 0, ushort links = 1, long mtime = 1000) => new()
    {
        Status = MetadataStatus.Ok,
        Size = size,
        Alloc = MetadataFlags.RoundUp(size, 4096),
        MTime = mtime,
        Attributes = FileAttr.Archive,
        LinkCount = links,
        FileId = id,
    };

    public static FileMetadata Dir(ulong id = 0, long mtime = 500) => new()
    {
        Status = MetadataStatus.Ok,
        IsDirectory = true,
        Attributes = FileAttr.Directory,
        MTime = mtime,
        LinkCount = 1,
        FileId = id,
        Flags = NodeFlags.IsDir,
    };
}

/// <summary>
/// Native metadata source that records device-removal calls and counts queries made while its handles were released
/// (which must not happen: the watcher applies nothing while closed).
/// </summary>
internal sealed class RecordingMetadataSource(NativeFileMetadataSource inner) : IFileMetadataSource, IVolumeHandleOwner, IDisposable
{
    private int _queries, _queriesWhileReleased, _releases, _reacquires;
    private volatile bool _released;

    public int Queries => Volatile.Read(ref _queries);
    public int QueriesWhileReleased => Volatile.Read(ref _queriesWhileReleased);
    public int Releases => Volatile.Read(ref _releases);
    public int Reacquires => Volatile.Read(ref _reacquires);
    public bool Released => _released;

    private void Count()
    {
        Interlocked.Increment(ref _queries);
        if (_released) Interlocked.Increment(ref _queriesWhileReleased);
    }

    public MetadataStatus TryQuery(ulong fileId, uint attributesHint, out FileMetadata meta)
    {
        Count();
        return inner.TryQuery(fileId, attributesHint, out meta);
    }

    public MetadataStatus TryQuery(string fullPath, out FileMetadata meta)
    {
        Count();
        return inner.TryQuery(fullPath, out meta);
    }

    public void ReleaseHandles()
    {
        _released = true;
        Interlocked.Increment(ref _releases);
        inner.ReleaseHandles();
    }

    public void ReacquireHandles()
    {
        Interlocked.Increment(ref _reacquires);
        inner.ReacquireHandles();
        _released = false;
    }

    public void Dispose() => inner.Dispose();
}

/// <summary>
/// Rescan engine wrapper: signals <see cref="Entered"/>, waits for <see cref="Gate"/> (ignoring cancellation, like a
/// scan stuck in a kernel call), runs the inner engine (or a canned build), then calls <see cref="AfterScan"/> before
/// returning the temporary store.
/// </summary>
internal sealed class GatedEngine(IScanEngine? inner = null, Action<NodeStore>? build = null) : IScanEngine
{
    public readonly ManualResetEventSlim Entered = new(false);
    public readonly ManualResetEventSlim Gate = new(true);
    public Action<string>? AfterScan;
    public int Runs;
    public string Name => "Gated";

    public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
    {
        reason = null;
        return true;
    }

    public async Task RunAsync(ScanSession session, CancellationToken ct)
    {
        Interlocked.Increment(ref Runs);
        Entered.Set();
        Gate.Wait(TimeSpan.FromSeconds(60));
        if (inner != null)
        {
            var innerSession = new ScanSession(session.Request with { Engine = ScanEngineKind.Dir }, session.Volume);
            innerSession.StoreAvailable += (_, s) => session.PublishStore(s);
            await inner.RunAsync(innerSession, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            var s = new NodeStore(session.Request.RootPath, 1u << 12) { EngineName = Name };
            s.CreateRoot();
            s.Lock.EnterWriteLock();
            try { build?.Invoke(s); }
            finally { s.Lock.ExitWriteLock(); }
            session.PublishStore(s);
        }
        AfterScan?.Invoke(session.Request.RootPath);
    }
}

/// <summary>Engine that builds a canned temporary store (no disk access) for rescanner tests.</summary>
internal sealed class FakeEngine(Action<NodeStore> build) : IScanEngine
{
    public int Runs;
    public string Name => "Fake";

    public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
    {
        reason = null;
        return true;
    }

    public Task RunAsync(ScanSession session, CancellationToken ct)
    {
        Interlocked.Increment(ref Runs);
        var s = new NodeStore(session.Request.RootPath, 1u << 12) { EngineName = Name };
        s.CreateRoot();
        s.Lock.EnterWriteLock();
        try { build(s); }
        finally { s.Lock.ExitWriteLock(); }
        session.PublishStore(s);
        return Task.CompletedTask;
    }
}

/// <summary>Synthetic store with an FRN map, built through StoreMutator (root "X:\").</summary>
internal sealed class SynthStore : IDisposable
{
    public const uint RootRecord = 5;
    public readonly NodeStore S;
    public readonly Dictionary<string, uint> Nodes = new(StringComparer.OrdinalIgnoreCase);

    public SynthStore(bool countLinksOnce = true)
    {
        S = new NodeStore(@"X:\", 1u << 16)
        {
            Volume = new VolumeInfo { RootPath = @"X:\", FileSystem = "NTFS", ClusterSize = 4096, DriveType = VolumeDriveType.Fixed },
            EngineName = "Dir",
            CountHardLinksOnce = countLinksOnce,
        };
        S.CreateRoot(frn: Frn(RootRecord));
        S.Frn = new FrnMap(1u << 16);
        S.Frn.Set(Frn(RootRecord), NodeStore.RootNode);
        Nodes[""] = NodeStore.RootNode;
    }

    public static ulong Frn(uint record, ushort seq = 1) => record | ((ulong)seq << 48);

    /// <param name="mapFrn">false = no FRN anywhere (like content grafted by a reference rescan).</param>
    public uint Dir(string rel, uint record, bool mapFrn = true)
    {
        S.Lock.EnterWriteLock();
        try
        {
            uint parent = Nodes[Parent(rel)];
            uint n = StoreMutator.AddDirectory(S, S.DirIdOf[parent], Leaf(rel), FileAttr.Directory, 50, frn: mapFrn ? Frn(record) : 0);
            if (mapFrn) S.Frn!.Set(Frn(record), n);
            Nodes[rel] = n;
            return n;
        }
        finally { S.Lock.ExitWriteLock(); }
    }

    public uint File(string rel, uint record, long size, long mtime = 100, ushort links = 1, bool secondary = false, bool mapFrn = true)
    {
        S.Lock.EnterWriteLock();
        try
        {
            uint parent = Nodes[Parent(rel)];
            uint n = StoreMutator.AddFile(S, S.DirIdOf[parent], Leaf(rel), FileAttr.Archive, size, MetadataFlags.RoundUp(size, 4096), mtime,
                secondary ? NodeFlags.HardLinkSecondary : NodeFlags.None, links);
            if (!secondary && mapFrn) S.Frn!.Set(Frn(record), n);
            Nodes[rel] = n;
            return n;
        }
        finally { S.Lock.ExitWriteLock(); }
    }

    public void Complete() => S.Phase = StorePhase.Complete;

    public uint Resolve(string rel)
    {
        S.Lock.EnterReadLock();
        try { return rel.Length == 0 ? NodeStore.RootNode : new PathResolver(S).ResolveRelative(NodeStore.RootNode, rel); }
        finally { S.Lock.ExitReadLock(); }
    }

    private static string Parent(string rel)
    {
        int i = rel.LastIndexOf('\\');
        return i < 0 ? "" : rel[..i];
    }

    private static string Leaf(string rel)
    {
        int i = rel.LastIndexOf('\\');
        return i < 0 ? rel : rel[(i + 1)..];
    }

    public void Dispose() => S.Dispose();
}

/// <summary>Builds USN records for batches.</summary>
internal sealed class UsnFeed
{
    private long _usn = 1000;

    public void Add(UsnChangeBatch batch, ulong frn, ulong parent, uint reason, string name, uint attributes = FileAttr.Archive)
    {
        var r = new UsnRecord
        {
            MajorVersion = 2,
            Frn = frn,
            ParentFrn = parent,
            Usn = _usn += 96,
            Reason = reason,
            FileAttributes = attributes,
        };
        batch.Add(r, name);
    }
}

/// <summary>
/// A UI-like single-threaded <see cref="SynchronizationContext"/>: one STA thread runs posted callbacks in order (like
/// a WinForms message loop). <see cref="Send"/> is not supported (the live library must never wait for this thread).
/// Counts posts that other threads make while the UI thread is marked <see cref="Blocked"/> (e.g. inside Dispose).
/// </summary>
internal sealed class UiThreadContext : SynchronizationContext, IDisposable
{
    private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly Thread _thread;
    private int _postsWhileBlocked;
    private int _sends;

    public UiThreadContext()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Test-UI" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public bool IsUiThread => Thread.CurrentThread == _thread;

    /// <summary>Set by a callback while it waits (the UI thread processes nothing else meanwhile).</summary>
    public volatile bool Blocked;

    public int PostsFromOtherThreadsWhileBlocked => Volatile.Read(ref _postsWhileBlocked);
    public int Sends => Volatile.Read(ref _sends);
    public Exception? Fault { get; private set; }

    public override void Post(SendOrPostCallback d, object? state)
    {
        if (Blocked && !IsUiThread) Interlocked.Increment(ref _postsWhileBlocked);
        _queue.Add((d, state));
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        Interlocked.Increment(ref _sends);
        throw new NotSupportedException("The UI thread must never be waited for synchronously.");
    }

    /// <summary>Completes once every callback posted before this call has run.</summary>
    public Task Drain()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(_ => tcs.SetResult(), null);
        return tcs.Task;
    }

    private void Loop()
    {
        SetSynchronizationContext(this);
        foreach (var (callback, state) in _queue.GetConsumingEnumerable())
        {
            try { callback(state); }
            catch (Exception ex) { Fault ??= ex; }
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(10));
        _queue.Dispose();
    }
}

internal static partial class TestNative
{
    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CreateHardLink(string newLink, string existing, nint securityAttributes);
}
