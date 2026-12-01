using DiskLens.Core.Interop;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

/// <summary>
/// FSCTL_GET_RETRIEVAL_POINTERS loop (ERROR_MORE_DATA) on a sparse temp file. Windows 11 denies this FSCTL to
/// non-elevated callers, so the test needs an administrator token.
/// </summary>
[Trait("Requires", "Admin")]
public class RetrievalPointersTests
{
    private const uint FsctlSetSparse = 0x000900C4;

    [AdminFact]
    public unsafe void Sparse_file_extents_are_read_across_more_data_calls()
    {
        string dir = Path.Combine(Path.GetTempPath(), "DiskLens.Mft.Tests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "sparse.bin");
        try
        {
            const int Regions = 9;
            const long Stride = 1L << 20;
            bool sparse;
            using (var h = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                sparse = Kernel32.DeviceIoControl(h, FsctlSetSparse, null, 0, null, 0, out _, null) != 0;
                var data = new byte[64 * 1024];
                Array.Fill(data, (byte)0x5A);
                for (int i = 0; i < Regions; i++) RandomAccess.Write(h, data, i * Stride);
                RandomAccess.FlushToDisk(h);
            }

            var volume = DiskLens.Core.Scanning.VolumeInspector.Inspect(path);
            long cluster = volume.ClusterSize;
            long fileClusters = ((Regions - 1) * Stride + 64 * 1024 + cluster - 1) / cluster;

            // 48-byte buffer: header + two extents per call → the ERROR_MORE_DATA loop runs many times.
            var small = MftVolumeReader.TryGetRetrievalPointers(path, out int err, 48, NtAccess.ReadAttributes);
            var big = MftVolumeReader.TryGetRetrievalPointers(path, out int err2);
            Assert.True(small != null, "error " + err);
            Assert.True(big != null, "error " + err2);
            Assert.Equal(big, small);
            Assert.Equal(fileClusters, RunListDecoder.ContiguousClusters(small));
            Assert.All(small, r => Assert.True(r.Length > 0 && (r.IsSparse || r.Lcn >= 0)));
            if (sparse)
            {
                Assert.True(small.Count >= 2 * Regions - 1, "expected allocated and sparse runs, got " + small.Count);
                Assert.Contains(small, r => r.IsSparse);
            }
            Assert.Null(MftVolumeReader.TryGetRetrievalPointers(Path.Combine(dir, "missing.bin"), out int missingError));
            Assert.Equal(Win32Error.FileNotFound, missingError);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [AdminFact]
    public void Mft_extents_resolve_and_cross_check_on_the_system_volume()
    {
        var volume = DiskLens.Core.Scanning.VolumeInspector.Inspect(@"C:\");
        using var reader = MftVolumeReader.Open(volume);
        var extents = reader.ResolveMftExtents(out string? note);
        Assert.Null(note);
        long clusters = (reader.VolumeData.MftValidDataLength + reader.VolumeData.BytesPerCluster - 1) / reader.VolumeData.BytesPerCluster;
        Assert.True(RunListDecoder.ContiguousClusters(extents) >= clusters);
        Assert.Equal(reader.VolumeData.MftStartLcn, extents[0].Lcn);
    }
}
