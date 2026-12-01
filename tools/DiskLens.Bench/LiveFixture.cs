namespace DiskLens.Bench;

/// <summary>
/// The live-check fixture and its churn workload (UX critique #11 / plan M8): files in nested directories, appends,
/// renames, moves between directories (files and a whole directory), a subtree delete, single deletes, one big file
/// written in chunks, and case-only renames of a file and a directory.
/// </summary>
internal sealed class LiveFixture
{
    private const int ChunkBytes = 4 << 20;
    private readonly byte[] _data = new byte[ChunkBytes];
    private readonly HashSet<string> _dirs = new(StringComparer.OrdinalIgnoreCase);

    public LiveFixture(string root)
    {
        Root = root;
        for (int i = 0; i < _data.Length; i++) _data[i] = (byte)(i * 31 + 7);
    }

    public string Root { get; }

    public long Created;
    public long Appended;
    public long Renamed;
    public long Moved;
    public long Deleted;
    public long DirsMoved;
    public long SubtreesDeleted;
    public long CaseRenames;
    public long BigBytes;
    public readonly List<string> Notes = [];

    private string P(string relative) => Path.Combine(Root, relative);

    private static int SizeOf(int i) => (i * 131) % 20000 + (i % 7 == 0 ? 0 : 100); // some empty, some resident, most non-resident

    public void Write(string relative, int size)
    {
        string full = P(relative);
        string dir = Path.GetDirectoryName(full)!;
        if (_dirs.Add(dir)) Directory.CreateDirectory(dir);
        using var fs = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.None);
        int left = size;
        while (left > 0)
        {
            int n = Math.Min(left, _data.Length);
            fs.Write(_data, 0, n);
            left -= n;
        }
    }

    private void Append(string relative, int bytes)
    {
        using var fs = new FileStream(P(relative), FileMode.Append, FileAccess.Write, FileShare.Read, 1, FileOptions.None);
        fs.Write(_data, 0, bytes);
    }

    /// <summary>Initial content scanned before the watcher attaches.</summary>
    public void Seed(int files)
    {
        int seed = Math.Max(100, files / 10);
        for (int i = 0; i < seed; i++) Write($@"seed\s{i % 10}\t{(i / 10) % 5}\f{i}.txt", SizeOf(i));
        int doomed = Math.Max(50, files / 20);
        for (int i = 0; i < doomed; i++) Write($@"doomed\x{i % 5}\y{(i / 5) % 3}\f{i}.bin", SizeOf(i + 3));
        Write("CaseFile.txt", 123);
        Write(@"CaseDir\inner.txt", 4567);
        for (int i = 0; i < 20; i++) Write($@"movesrc\m{i}.dat", 1000 + i * 100);
        Write(@"moveme\a\b\c.txt", 789);
        Write(@"moveme\a\d.txt", 10);
    }

    /// <summary>Changes made after the scan but before Attach: captured early and replayed on attach.</summary>
    public void PreAttach()
    {
        for (int i = 0; i < 10; i++) Write($@"preattach\p{i}.txt", 300 + i);
        File.Delete(P(@"seed\s0\t0\f0.txt"));
        Append(@"seed\s1\t0\f1.txt", 5000);
    }

    /// <summary>The churn workload (in-process, as fast as the disk allows).</summary>
    public void Churn(int files, int bigMb)
    {
        static string Name(int i) => $@"churn\c{i % 20}\d{(i / 20) % 10}\f{i}.dat";

        // a) create
        for (int i = 0; i < files; i++)
        {
            Write(Name(i), SizeOf(i));
            Created++;
        }
        // b) append (every 10th)
        for (int i = 3; i < files; i += 10)
        {
            Append(Name(i), 1000 + i % 3000);
            Appended++;
        }
        // c) rename (every 20th)
        for (int i = 7; i < files; i += 20)
        {
            File.Move(P(Name(i)), P(Path.ChangeExtension(Name(i), ".renamed")));
            Renamed++;
        }
        // d) move between directories (every 25th file; disjoint from the renamed ones), a directory, and a batch of files
        for (int i = 11; i < files; i += 25)
        {
            string dst = $@"churn\c{(i + 1) % 20}\moved\f{i}.dat";
            string dstDir = Path.GetDirectoryName(P(dst))!;
            if (_dirs.Add(dstDir)) Directory.CreateDirectory(dstDir);
            File.Move(P(Name(i)), P(dst));
            Moved++;
        }
        Directory.Move(P("moveme"), P(@"seed\s0\moveme"));
        DirsMoved++;
        for (int i = 0; i < 20; i++)
        {
            File.Move(P($@"movesrc\m{i}.dat"), P($@"seed\s1\m{i}.dat"));
            Moved++;
        }
        // e) delete a subtree, f) single deletes (every 50th; never renamed or moved)
        Directory.Delete(P("doomed"), recursive: true);
        SubtreesDeleted++;
        for (int i = 13; i < files; i += 50)
        {
            File.Delete(P(Name(i)));
            Deleted++;
        }
        // g) one big file written in chunks (flushed per chunk so the size grows while it is open)
        if (bigMb > 0)
        {
            string big = P(@"big\big.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(big)!);
            using var fs = new FileStream(big, FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.None);
            long total = (long)bigMb << 20;
            while (BigBytes < total)
            {
                int n = (int)Math.Min(_data.Length, total - BigBytes);
                fs.Write(_data, 0, n);
                fs.Flush();
                BigBytes += n;
            }
        }
        // h) case-only renames
        File.Move(P("CaseFile.txt"), P("casefile.TXT"));
        CaseRenames++;
        try
        {
            Directory.Move(P("CaseDir"), P("CASEDIR"));
            CaseRenames++;
        }
        catch (IOException ex)
        {
            Notes.Add("case-only directory rename failed: " + ex.Message);
        }
    }

    /// <summary>Deletes the fixture (retries while scanners or antivirus still hold handles).</summary>
    public static bool TryDelete(string root)
    {
        for (int i = 0; i < 10; i++)
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                return true;
            }
            catch (IOException) { Thread.Sleep(300); }
            catch (UnauthorizedAccessException) { Thread.Sleep(300); }
        }
        return !Directory.Exists(root);
    }
}
