using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using DiskLens.Core.Scanning;

namespace DiskLens.Dir.Tests;

/// <summary>
/// A temporary tree under %TEMP% with known sizes and every tricky case the directory engine must handle:
/// empty dirs, a &gt;260-char path, Turkish names, a junction (must not be followed), three hard links,
/// an ADS, an NTFS-compressed file, a sparse file, a WOF (CompactOS) file, a resident tiny file and a
/// directory with a deny ACL. Everything is removed (ACL restored first) on dispose.
/// </summary>
public sealed class TempTreeFixture : IDisposable
{
    public const string TurkishName = "çğıöşü İI.txt";
    public const int HardLinkCount = 3;

    private FileSystemAccessRule? _denyRule;

    public string Root { get; }
    public long SizeLinksOnce { get; private set; }
    public long SizeAllLinks { get; private set; }
    public int FilesLinksOnce { get; private set; }
    public int FilesAllLinks { get; private set; }
    public int Dirs { get; private set; }

    public string JunctionPath { get; }
    public string JunctionTarget { get; }
    public string LongFile { get; }
    public string TinyFile { get; }
    public string AdsFile { get; }
    public string CompressedFile { get; }
    public string SparseFile { get; }
    public string WofFile { get; }
    public string DeniedDir { get; }
    public string[] HardLinks { get; }
    public long HardLinkSize { get; } = 10_000;

    public bool HasCompression { get; }
    public bool HasSparse { get; }
    public bool HasWof { get; }
    public bool HasDenied { get; }
    public List<string> Notes { get; } = new();

    public TempTreeFixture()
    {
        string temp = Path.Combine(Path.GetTempPath(), "DiskLens.DirTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        Root = PathNormalizer.ResolveFinalPath(temp); // long-name form (TEMP is often an 8.3 path)

        try
        {
            AddFile(@"a\file1.bin", 1000);
            AddFile(@"a\file2.bin", 5000);
            AddFile(@"a\sub\deep.bin", 12_345);
            AddDir("empty");
            AddDir(@"empty2\nested");

            string longRel = "long";
            for (int i = 0; i < 6; i++) longRel = Path.Combine(longRel, new string((char)('a' + i), 50));
            LongFile = AddFile(Path.Combine(longRel, "long.txt"), 777);

            AddFile(TurkishName, 321);
            TinyFile = AddFile("tiny.txt", 10);

            // Hard links: links\original.dat, links2\hl_b.dat, links2\sub\hl_a.dat
            string original = AddFile(@"links\original.dat", HardLinkSize);
            string l2 = Path.Combine(Root, "links2", "hl_b.dat");
            string l3 = Path.Combine(Root, "links2", "sub", "hl_a.dat");
            AddDir(@"links2\sub");
            TestNative.CreateHardLink(l2, original);
            TestNative.CreateHardLink(l3, original);
            HardLinks = [original, l2, l3];
            SizeAllLinks += 2 * HardLinkSize;
            FilesAllLinks += 2;

            // Junction to "a": following it would double-count a's content.
            JunctionTarget = Path.Combine(Root, "a");
            JunctionPath = Path.Combine(Root, "junction");
            TestNative.CreateJunction(JunctionPath, JunctionTarget);
            Dirs++;

            // ADS: only the unnamed stream counts in the directory engine.
            AdsFile = AddFile("ads.txt", 100);
            File.WriteAllBytes(AdsFile + ":stream", new byte[5000]);

            CompressedFile = Path.Combine(Root, "compressed.bin");
            HasCompression = CreateCompressed(CompressedFile, 256 * 1024);
            Count(256 * 1024);

            SparseFile = Path.Combine(Root, "sparse.bin");
            HasSparse = CreateSparse(SparseFile, 64L << 20);
            Count(64L << 20);

            WofFile = AddFile("wof.txt", 0, compressible: 500_000);
            HasWof = TryCompactWof(WofFile);

            DeniedDir = Path.Combine(Root, "denied");
            AddFile(@"denied\secret.txt", 100, counted: false);
            HasDenied = TryDeny(DeniedDir);
            if (!HasDenied)
            {
                SizeLinksOnce += 100; SizeAllLinks += 100; FilesLinksOnce++; FilesAllLinks++;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Count(long size)
    {
        SizeLinksOnce += size;
        SizeAllLinks += size;
        FilesLinksOnce++;
        FilesAllLinks++;
    }

    private string AddFile(string relative, long size, bool counted = true, int compressible = 0)
    {
        string path = Path.Combine(Root, relative);
        string? dir = Path.GetDirectoryName(path);
        if (dir != null && !Directory.Exists(dir)) AddDir(Path.GetRelativePath(Root, dir));
        if (compressible > 0)
        {
            byte[] data = new byte[compressible];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)("DiskLens compressible text "[i % 27]);
            File.WriteAllBytes(path, data);
            size = compressible;
        }
        else
        {
            var data = new byte[size];
            new Random(relative.Length).NextBytes(data);
            File.WriteAllBytes(path, data);
        }
        if (counted) Count(size);
        return path;
    }

    private void AddDir(string relative)
    {
        string path = Root;
        foreach (string part in relative.Split('\\'))
        {
            path = Path.Combine(path, part);
            if (Directory.Exists(path)) continue;
            Directory.CreateDirectory(path);
            Dirs++;
        }
    }

    private static bool CreateCompressed(string path, int size)
    {
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite))
        {
            bool ok = TestNative.TrySetCompression(fs.SafeFileHandle);
            var data = new byte[size];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(i % 251 < 200 ? 'x' : i % 7);
            fs.Write(data);
            fs.Flush(flushToDisk: true); // NTFS compresses when the cache flushes
            if (!ok) return false;
        }
        return (File.GetAttributes(path) & FileAttributes.Compressed) != 0;
    }

    private static bool CreateSparse(string path, long length)
    {
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite))
        {
            if (!TestNative.TrySetSparse(fs.SafeFileHandle)) { fs.SetLength(length); return false; }
            fs.SetLength(length);
            var data = new byte[64 * 1024];
            new Random(7).NextBytes(data);
            RandomAccess.Write(fs.SafeFileHandle, data, 1L << 20);
            fs.Flush(flushToDisk: true);
        }
        return (File.GetAttributes(path) & FileAttributes.SparseFile) != 0;
    }

    private bool TryCompactWof(string path)
    {
        try
        {
            var psi = new ProcessStartInfo("compact.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("/exe:xpress4k");
            psi.ArgumentList.Add(path);
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(30_000);
            bool ok = p.ExitCode == 0 && TestNative.GetCompressedFileSize(path) < new FileInfo(path).Length;
            if (!ok) Notes.Add("WOF compaction not available");
            return ok;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Notes.Add("WOF compaction failed: " + ex.Message);
            return false;
        }
    }

    private bool TryDeny(string dir)
    {
        if (Privileges.IsElevated)
        {
            // SeBackupPrivilege + FILE_OPEN_FOR_BACKUP_INTENT would read it anyway; see the admin test.
            Notes.Add("elevated: deny-ACL case not set up");
            return false;
        }
        try
        {
            var user = WindowsIdentity.GetCurrent().User!;
            var info = new DirectoryInfo(dir);
            var security = info.GetAccessControl();
            _denyRule = new FileSystemAccessRule(user, FileSystemRights.ListDirectory, AccessControlType.Deny);
            security.AddAccessRule(_denyRule);
            info.SetAccessControl(security);
            try
            {
                Directory.EnumerateFileSystemEntries(dir).GetEnumerator().MoveNext();
                Notes.Add("deny ACL did not take effect (elevated?)");
                RestoreAcl();
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            Notes.Add("deny ACL failed: " + ex.Message);
            return false;
        }
    }

    private void RestoreAcl()
    {
        if (_denyRule == null) return;
        var info = new DirectoryInfo(DeniedDir);
        var security = info.GetAccessControl();
        security.RemoveAccessRuleSpecific(_denyRule);
        info.SetAccessControl(security);
        _denyRule = null;
    }

    public void Dispose()
    {
        try { RestoreAcl(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException) { }
        try
        {
            if (JunctionPath != null && Directory.Exists(JunctionPath)) Directory.Delete(JunctionPath); // removes the link only
            if (Directory.Exists(Root)) Directory.Delete(TestNative.Extended(Root), recursive: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
    }
}
