using DiskLens.Core.Interop;
using DiskLens.Core.Model;

[assembly: CollectionBehavior(DisableTestParallelization = true)] // Loc / culture are process-wide

namespace DiskLens.App.Tests;

/// <summary>
/// Small, fully known tree built through the real publication path (Core <see cref="DirectoryPublisher"/>):
/// <code>
/// X:\
///   big\      a.bin 5000, b.txt 100, sub\ (c.jpg 3000)        = 8100
///   small\    d.txt 10                                         = 10
///   empty\                                                     = 0
///   r1.dat 700, r2.dat 50                                      = 750 ("[2 files]")
/// </code>
/// </summary>
internal sealed class FixtureTree : IDisposable
{
    public NodeStore Store { get; }
    public uint Big, Small, Empty, R1, R2, Sub, A, B, D, C;

    public FixtureTree(bool finalize = true)
    {
        Store = new NodeStore(@"X:\", 1u << 16);
        Store.CreateRoot(FileAttr.Directory, mtime: 10);
        var names = new NameStore.Writer(Store.Names);
        var batch = new DirectoryBatch();

        batch.Clear();
        Dir(batch, "big");
        Dir(batch, "small");
        Dir(batch, "empty");
        File(batch, "r1.dat", 700, 4096, 500);
        File(batch, "r2.dat", 50, 4096, 600);
        var root = DirectoryPublisher.Publish(Store, NodeStore.RootDir, batch, names, dedupHardLinks: false);
        Big = root.FirstNode;
        Small = root.FirstNode + 1;
        Empty = root.FirstNode + 2;
        R1 = root.FirstNode + 3;
        R2 = root.FirstNode + 4;
        uint bigDir = root.FirstChildDir, smallDir = root.FirstChildDir + 1, emptyDir = root.FirstChildDir + 2;

        batch.Clear();
        Dir(batch, "sub");
        File(batch, "a.bin", 5000, 8192, 900);
        File(batch, "b.txt", 100, 4096, 300);
        var big = DirectoryPublisher.Publish(Store, bigDir, batch, names, dedupHardLinks: false);
        Sub = big.FirstNode;
        A = big.FirstNode + 1;
        B = big.FirstNode + 2;
        uint subDir = big.FirstChildDir;

        batch.Clear();
        File(batch, "d.txt", 10, 4096, 200);
        D = DirectoryPublisher.Publish(Store, smallDir, batch, names, dedupHardLinks: false).FirstNode;

        batch.Clear();
        DirectoryPublisher.Publish(Store, emptyDir, batch, names, dedupHardLinks: false);

        batch.Clear();
        File(batch, "c.jpg", 3000, 4096, 1000);
        C = DirectoryPublisher.Publish(Store, subDir, batch, names, dedupHardLinks: false).FirstNode;

        if (finalize) StoreFinalizer.Finalize(Store);
    }

    private static void Dir(DirectoryBatch b, string name)
    {
        ref var e = ref b.Add(name);
        e.Flags = NodeFlags.IsDir;
        e.Attributes = FileAttr.Directory;
    }

    private static void File(DirectoryBatch b, string name, long size, long alloc, long mtime)
    {
        ref var e = ref b.Add(name);
        e.Size = size;
        e.Alloc = alloc;
        e.MTime = mtime;
        e.Attributes = FileAttr.Archive;
    }

    public void Dispose() => Store.Dispose();
}

/// <summary>Creates and removes a scratch directory under %TEMP%.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DiskLensAppTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
