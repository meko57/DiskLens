using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

/// <summary>Skips the test unless the process is elevated (MFT access needs an administrator token).</summary>
public sealed class AdminFactAttribute : FactAttribute
{
    public AdminFactAttribute()
    {
        if (!Privileges.IsElevated) Skip = "Requires an elevated (administrator) process.";
    }
}

/// <summary>Smoke tests against the real C: and D: volumes. Run with <c>.\build.ps1 test -Admin</c>.</summary>
[Trait("Requires", "Admin")]
public class LiveVolumeTests
{
    [AdminFact]
    public void Scans_C_and_D_volumes()
    {
        foreach (string root in new[] { @"C:\", @"D:\" })
        {
            var volume = VolumeInspector.Inspect(root);
            if (!volume.IsNtfs || !volume.IsLocal) continue;
            var session = ScanRunner.Run(new ScanRequest { RootPath = root }, [new MftScanEngine()]);
            Assert.Null(session.Fault);
            Assert.Equal(ScanPhase.Complete, session.Phase);
            Assert.Equal("MFT", session.EngineName);
            var store = session.Store!;
            using (store)
            {
                Assert.Equal(StorePhase.Complete, store.Phase);
                long alloc = store.GetTotalAlloc(NodeStore.RootNode);
                Assert.True(store.NodeCount > 1000);
                Assert.True(alloc > 0 && alloc <= volume.UsedBytes + volume.UsedBytes / 50,
                    $"{root}: allocated {alloc} vs used {volume.UsedBytes}");
                Assert.True(session.UsnJournalId != 0 || !volume.SupportsUsnJournal || session.StartUsn == 0);
                Assert.NotNull(store.Frn);
            }
        }
    }

    [AdminFact]
    public void Sub_folder_scan_reroots_and_matches_the_reference_walker()
    {
        string target = Directory.Exists(@"D:\Projects\DiskLens\docs") ? @"D:\Projects\DiskLens\docs" : @"C:\Program Files\dotnet";
        var mft = ScanRunner.Run(new ScanRequest { RootPath = target }, [new MftScanEngine()]);
        var reference = ScanRunner.Run(new ScanRequest { RootPath = target }, [new ReferenceWalker()]);
        Assert.Null(mft.Fault);
        using var a = mft.Store!;
        using var b = reference.Store!;
        uint root = a.ScanRoot;
        Assert.NotEqual(NodeStore.RootNode, root);
        Assert.Equal(target, PathBuilder.GetFullPath(a, root), ignoreCase: true);
        Assert.Equal(b.GetFileCount(NodeStore.RootNode), a.GetFileCount(root));
        Assert.Equal(b.GetTotalSize(NodeStore.RootNode), a.GetTotalSize(root));
    }

    [AdminFact]
    public void File_record_reader_requeries_a_known_file()
    {
        string file = Path.Combine(Path.GetTempPath(), "DiskLens.Mft.Live." + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            File.WriteAllBytes(file, new byte[12345]);
            ulong frn;
            using (var h = File.OpenHandle(file))
                frn = GetFileId(h);
            var volume = VolumeInspector.Inspect(file);
            using var reader = MftFileRecordReader.Open(volume);
            Assert.True(reader.TryRead(frn, out var info));
            Assert.Equal(12345, info.Size);
            Assert.Equal(frn & NtfsConst.RecordMask, info.Frn & NtfsConst.RecordMask);
            Assert.Contains(info.Links, l => l.Name == Path.GetFileName(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static unsafe ulong GetFileId(Microsoft.Win32.SafeHandles.SafeFileHandle h)
    {
        // FILE_ID_INFO is 24 bytes (VolumeSerialNumber u64 + FileId 128-bit); FileIdInfo = 18.
        byte* buf = stackalloc byte[24];
        if (DiskLens.Core.Interop.Kernel32.GetFileInformationByHandleEx(h.DangerousGetHandle(), 18, buf, 24) == 0)
            throw new IOException("GetFileInformationByHandleEx failed");
        return *(ulong*)(buf + 8);
    }
}
