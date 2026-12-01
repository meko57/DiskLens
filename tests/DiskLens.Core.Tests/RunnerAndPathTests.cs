using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.Core.Tests;

public class ScanRunnerFallbackTests
{
    /// <summary>Publishes a store with two files under the root, then fails (like a Dir worker fault after PublishStore).</summary>
    private sealed class PublishThenThrowEngine : IScanEngine
    {
        public const string Message = "worker failed after publish";
        public NodeStore? Published { get; private set; }
        public string Name => "PublishThenThrow";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public Task RunAsync(ScanSession session, CancellationToken ct)
        {
            var store = new NodeStore(session.Request.RootPath, session.Request.EffectiveNodeCapacity) { Volume = session.Volume, EngineName = Name };
            store.CreateRoot();
            Published = store;
            session.PublishStore(store);
            session.SetPhase(ScanPhase.Enumerating);
            using var batch = new DirectoryBatch();
            ref var small = ref batch.Add("small.bin");
            small.Size = 10;
            small.Alloc = 4096;
            ref var big = ref batch.Add("big.bin");
            big.Size = 5000;
            big.Alloc = 8192;
            DirectoryPublisher.Publish(store, NodeStore.RootDir, batch, new NameStore.Writer(store.Names), dedupHardLinks: false);
            throw new InvalidOperationException(Message);
        }
    }

    /// <summary>Fails before publishing anything (the runner must fall back).</summary>
    private sealed class ThrowBeforePublishEngine : IScanEngine
    {
        public string Name => "ThrowFirst";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public Task RunAsync(ScanSession session, CancellationToken ct) => throw new IOException("boom");
    }

    private static string CreateFixture()
    {
        string root = Path.Combine(Path.GetTempPath(), "dl-runner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllBytes(Path.Combine(root, "sub", "a.bin"), new byte[123]);
        return root;
    }

    private static ScanRequest Request(string root) => new() { RootPath = PathNormalizer.Normalize(root), NodeCapacityHint = 1u << 16 };

    [Fact]
    public void Engine_failing_after_publish_does_not_fall_back_and_keeps_its_finalized_store()
    {
        string root = CreateFixture();
        try
        {
            var failing = new PublishThenThrowEngine();
            var published = new List<NodeStore>();
            var session = ScanRunner.Run(Request(root), [failing, new ReferenceWalker()],
                s => s.StoreAvailable += (_, st) => { lock (published) published.Add(st); });
            try
            {
                // Exactly one store per session: the fallback engine never ran, so nothing can hold a second store.
                Assert.Single(published);
                Assert.Same(failing.Published, published[0]);
                Assert.Same(failing.Published, session.Store);
                Assert.Equal("PublishThenThrow", session.EngineName);

                // The engine's failure is reported, not swallowed into a fallback note.
                Assert.Equal(ScanPhase.Failed, session.Phase);
                var fault = Assert.IsType<InvalidOperationException>(session.Fault);
                Assert.Equal(PublishThenThrowEngine.Message, fault.Message);
                Assert.Equal(PublishThenThrowEngine.Message, session.PhaseDetail);

                // The partial results stay readable: the store was finalized (sorted, phase Complete).
                var store = session.Store!;
                Assert.Equal(StorePhase.Complete, store.Phase);
                Assert.Equal("PublishThenThrow", store.EngineName);
                Assert.Equal(5010, store.Dirs.TotSize[NodeStore.RootDir]);
                var children = store.GetChildren(NodeStore.RootDir).ToArray();
                Assert.Equal(2, children.Length);
                Assert.Equal("big.bin", store.GetNameString(children[0]));
                Assert.Equal("small.bin", store.GetNameString(children[1]));
            }
            finally
            {
                foreach (var st in published) st.Dispose();
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Last_engine_failing_after_publish_still_finalizes_its_store()
    {
        string root = CreateFixture();
        try
        {
            var failing = new PublishThenThrowEngine();
            var session = ScanRunner.Run(Request(root), [failing]);
            using var store = failing.Published!;
            Assert.Same(store, session.Store);
            Assert.Equal(ScanPhase.Failed, session.Phase);
            Assert.IsType<InvalidOperationException>(session.Fault);
            Assert.Equal(StorePhase.Complete, store.Phase);
            Assert.Equal("big.bin", store.GetNameString(store.GetChildren(NodeStore.RootDir)[0]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Engine_failing_before_publish_still_falls_back()
    {
        string root = CreateFixture();
        try
        {
            int published = 0;
            var session = ScanRunner.Run(Request(root), [new ThrowBeforePublishEngine(), new ReferenceWalker()],
                s => s.StoreAvailable += (_, _) => Interlocked.Increment(ref published));
            using var store = session.Store!;
            Assert.Equal(1, published);
            Assert.Equal(ScanPhase.Complete, session.Phase);
            Assert.Null(session.Fault);
            Assert.Equal("Reference", session.EngineName);
            Assert.Equal("ThrowFirst: boom", session.Notice);
            Assert.Equal(123, store.Dirs.TotSize[NodeStore.RootDir]);
        }
        finally { Directory.Delete(root, true); }
    }
}

public class PathBuilderDepthTests
{
    [Fact]
    public void Full_path_of_a_chain_deeper_than_4097_levels_is_not_truncated()
    {
        const int depth = 5000;
        using var s = SyntheticTree.Build(depth: depth, subdirs: 1, files: 1, capacity: 1u << 16);
        // The last node published is the file of the deepest directory: X:\d0\d0\...\d0\f0.txt (depth × "d0").
        uint leaf = s.NodeCount - 1;
        Assert.Equal("f0.txt", s.GetNameString(leaf));
        Assert.Equal(depth + 1, PathBuilder.GetDepth(s, leaf));

        string expected = @"X:\" + string.Join('\\', Enumerable.Repeat("d0", depth)) + @"\f0.txt";
        string actual = PathBuilder.GetFullPath(s, leaf);
        Assert.Equal(expected.Length, actual.Length);
        Assert.Equal(expected, actual);
        Assert.Equal(leaf, new PathResolver(s).Resolve(actual));
    }

    [Fact]
    public void Full_path_of_a_parent_cycle_throws_instead_of_returning_a_truncated_path()
    {
        using var s = SyntheticTree.Build(depth: 3, subdirs: 1, files: 1, capacity: 1u << 12);
        var resolver = new PathResolver(s);
        uint d1 = resolver.Resolve(@"X:\d0");
        uint d3 = resolver.Resolve(@"X:\d0\d0\d0");
        uint leaf = resolver.Resolve(@"X:\d0\d0\d0\f0.txt");
        Assert.NotEqual(NodeStore.None, d1);
        Assert.NotEqual(NodeStore.None, d3);
        Assert.NotEqual(NodeStore.None, leaf);
        Assert.Equal(@"X:\d0\d0\d0\f0.txt", PathBuilder.GetFullPath(s, leaf));

        s.Parent[d1] = d3; // corrupt: d1 → d3 → d2 → d1 …
        Assert.Throws<InvalidDataException>(() => PathBuilder.GetFullPath(s, leaf));
    }
}
