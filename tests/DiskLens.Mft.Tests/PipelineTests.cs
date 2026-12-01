using System.Buffers.Binary;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

public class PipelineTests
{
    [Fact]
    public async Task Records_straddling_fragmented_extents_with_small_clusters()
    {
        var model = MftModel.Random(5, dirCount: 20, fileCount: 300);
        // 512-byte clusters: every 1024-byte record spans two clusters; odd extent lengths split records.
        var img = model.ToImage(clusterSize: 512, sectorSize: 512);
        var (image, extents, layout) = img.BuildVolume(extentCount: 7);
        Assert.Equal(7, extents.Length);
        Assert.Contains(extents, e => e.Length % 2 == 1);
        Assert.Contains(layout.PlanChunks(16 * 1024), c => c.Pieces.Length > 1);
        Assert.Contains(Enumerable.Range(1, extents.Length - 1), i => extents[i].Lcn < extents[i - 1].Lcn);

        var (store, stats) = await MftScanCore.ScanAsync(new MemoryByteSource(image), layout, @"C:\", MftTestImage.TestSettings(), null, null, default);
        using (store)
        {
            Assert.Equal(0, stats.BadRecords);
            StoreAssert.MatchesModel(store, model, showMeta: false, countOnce: true);
        }
    }

    [Fact]
    public void Chunk_size_and_thread_count_do_not_change_the_result()
    {
        var model = MftModel.Random(6, dirCount: 30, fileCount: 600);
        var img = model.ToImage();
        foreach (var s in new[]
        {
            MftTestImage.TestSettings() with { ChunkBytes = 4096, ParserThreads = 1, MaxInFlight = 1, BufferCount = 2 },
            MftTestImage.TestSettings() with { ChunkBytes = 1 << 20, ParserThreads = 8, MaxInFlight = 4, BufferCount = 8 },
            MftTestImage.TestSettings() with { ChunkBytes = 12 * 1024, ParserThreads = 5 },
        })
        {
            var (store, _) = img.Scan(s, extentCount: 4);
            using (store) StoreAssert.MatchesModel(store, model, showMeta: false, countOnce: true);
        }
    }

    [Fact]
    public async Task Overlapped_unbuffered_file_handle_reads_the_image()
    {
        var model = MftModel.Random(7, dirCount: 25, fileCount: 400);
        // Sector size 4096 so every read is aligned for any physical sector size of the temp volume.
        var img = model.ToImage(clusterSize: 4096, sectorSize: 4096);
        var (image, _, layout) = img.BuildVolume(extentCount: 3);
        string dir = Path.Combine(Path.GetTempPath(), "DiskLens.Mft.Tests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "volume.img");
        try
        {
            await File.WriteAllBytesAsync(path, image);
            using var handle = Kernel32.CreateFile(path, NtAccess.GenericRead, NtAccess.ShareRead, 0, NtAccess.OpenExisting,
                NtAccess.FlagNoBuffering | NtAccess.FlagOverlapped, 0);
            Assert.False(handle.IsInvalid);
            Assert.True(handle.IsAsync);
            var (store, stats) = await MftScanCore.ScanAsync(new HandleByteSource(handle), layout, @"C:\",
                MftTestImage.TestSettings() with { ChunkBytes = 64 * 1024 }, null, null, default);
            using (store)
            {
                Assert.Equal(layout.Extents.Sum(e => e.Length) * 4096, stats.BytesRead);
                StoreAssert.MatchesModel(store, model, showMeta: false, countOnce: true);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class DictionaryFetcher(Dictionary<uint, byte[]> records, int recordSize) : IMftRecordFetcher
    {
        public int Calls;
        public int RecordSize => recordSize;

        public MftFetchResult TryFetch(uint record, Span<byte> destination)
        {
            Calls++;
            if (!records.TryGetValue(record, out var r)) return MftFetchResult.NotInUse;
            r.CopyTo(destination);
            return MftFetchResult.Ok;
        }
    }

    [Fact]
    public void Torn_record_is_reread_once_through_the_fetcher()
    {
        var model = MftModel.Random(8, dirCount: 10, fileCount: 300);
        var victim = model.Entries.Values.First(e => !e.IsDir && e.InUse && e.Rec > 40 && e.Custom == null &&
            e.Names.All(n => n.ParentRec == 5 || (model.Entries.TryGetValue(n.ParentRec, out var p) && p.InUse && p.Seq == n.ParentSeq)));
        var img = model.ToImage();
        byte[] clean = MftModel.DefaultRecord(victim, img.RecordSize).Build(protect: false); // cache copy: fixups applied
        byte[] torn = img.Records[victim.Rec];
        BinaryPrimitives.WriteUInt16LittleEndian(torn.AsSpan(1022), 0xBEEF);

        var fetcher = new DictionaryFetcher(new() { [victim.Rec] = clean }, img.RecordSize);
        var (store, stats) = img.Scan(fetcher: fetcher);
        int liveWithFetcher;
        using (store)
        {
            Assert.Equal(1, stats.TornRecords);
            Assert.Equal(1, stats.RefetchedRecords);
            Assert.Equal(0, stats.BadRecords);
            Assert.Equal(1, fetcher.Calls);
            StoreAssert.MatchesModel(store, model, showMeta: false, countOnce: true);
            liveWithFetcher = StoreAssert.CountLive(store);
        }

        // Without a fetcher the record is lost and counted as bad (still under the 1% limit).
        var (store2, stats2) = img.Scan();
        using (store2)
        {
            Assert.Equal(1, stats2.BadRecords);
            Assert.Equal(liveWithFetcher - victim.Names.Count(n => n.Ns != NtfsConst.NamespaceDos), StoreAssert.CountLive(store2));
        }
    }

    [Fact]
    public void Too_many_bad_records_fail_validation()
    {
        var model = MftModel.Random(9, dirCount: 5, fileCount: 200);
        var img = model.ToImage();
        var files = model.Entries.Values.Where(e => !e.IsDir && e.Rec > 40).Take(5).ToList();
        foreach (var f in files) img.Records[f.Rec] = MftRecordBuilder.BaadRecord(f.Rec);
        var ex = Assert.Throws<MftValidationException>(() => img.Scan());
        Assert.Contains("failed validation", ex.Message, StringComparison.Ordinal);

        // Within the limit: scan succeeds.
        var ok = model.ToImage();
        ok.Records[files[0].Rec] = MftRecordBuilder.BaadRecord(files[0].Rec);
        var (store, stats) = ok.Scan();
        using (store) Assert.Equal(1, stats.BadRecords);
    }

    [Fact]
    public void Wrong_extents_are_detected_through_record_numbers()
    {
        var model = MftModel.Random(10, dirCount: 10, fileCount: 300);
        var img = model.ToImage();
        var (image, extents, _) = img.BuildVolume(extentCount: 3);
        // Same clusters, wrong order: every record lands in a slot with a different number.
        var swapped = new[]
        {
            new DataRun(0, extents[1].Lcn, extents[1].Length),
            new DataRun(extents[1].Length, extents[0].Lcn, extents[0].Length),
            new DataRun(extents[0].Length + extents[1].Length, extents[2].Lcn, extents[2].Length),
        };
        var layout = MftLayout.Create(img.RecordSize, img.ClusterSize, img.SectorSize, (long)img.EffectiveRecordCount * img.RecordSize, swapped);
        Assert.Throws<MftValidationException>(() =>
            MftScanCore.ScanAsync(new MemoryByteSource(image), layout, @"C:\", MftTestImage.TestSettings(), null, null, default)
                .GetAwaiter().GetResult());
    }

    [Fact]
    public void Invalid_run_lists_are_rejected_by_the_layout()
    {
        Assert.Throws<MftValidationException>(() => MftLayout.Create(1024, 4096, 512, 1 << 20, [new DataRun(0, 10, 100)])); // too short
        Assert.Throws<MftValidationException>(() => MftLayout.Create(1024, 4096, 512, 1 << 20, [new DataRun(0, 10, 100), new DataRun(101, 300, 200)])); // gap
        Assert.Throws<MftValidationException>(() => MftLayout.Create(1024, 4096, 512, 1 << 20, [new DataRun(0, -1, 256)])); // sparse
        Assert.Throws<MftValidationException>(() => MftLayout.Create(1000, 4096, 512, 1 << 20, [new DataRun(0, 10, 256)])); // record size
        var layout = MftLayout.Create(1024, 4096, 512, 1 << 20, [new DataRun(0, 10, 100), new DataRun(100, 300, 1000)]);
        Assert.Equal(1024u, layout.RecordCount);
        Assert.Equal(156, layout.Extents[1].Length); // clipped to the valid data length
        Assert.Equal(10L * 4096 + 5 * 1024, layout.VolumeOffsetOf(5));
        Assert.Equal(300L * 4096, layout.VolumeOffsetOf(400));
    }

    [Fact]
    public async Task Cancellation_stops_the_scan()
    {
        var model = MftModel.Random(11, dirCount: 5, fileCount: 100);
        var (image, _, layout) = model.ToImage().BuildVolume();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MftScanCore.ScanAsync(new MemoryByteSource(image), layout, @"C:\", MftTestImage.TestSettings(), null, null, cts.Token));
    }

    /// <summary>Serves the first reads, then parks every later read until its token is cancelled (a stuck device).</summary>
    private sealed class ParkingSource(IMftByteSource inner, int parkFrom) : IMftByteSource
    {
        private int _reads;
        public int Parked;

        public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _reads) >= parkFrom)
            {
                Interlocked.Increment(ref Parked);
                await Task.Delay(Timeout.Infinite, ct);
            }
            return await inner.ReadAsync(offset, buffer, ct);
        }
    }

    [Fact]
    public async Task Cancellation_with_reads_in_flight_ends_the_pipeline_without_hanging()
    {
        var model = MftModel.Random(13, dirCount: 20, fileCount: 600);
        var (image, _, layout) = model.ToImage().BuildVolume(extentCount: 5);
        using var cts = new CancellationTokenSource();
        var source = new ParkingSource(new MemoryByteSource(image), parkFrom: 6);
        var scan = MftScanCore.ScanAsync(source, layout, @"C:\", MftTestImage.TestSettings() with { ChunkBytes = 8192 }, null, null, cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(Volatile.Read(ref source.Parked) > 0);
    }

    [Fact]
    public void Scan_root_does_not_stop_at_a_junction()
    {
        var m = new MftModel();
        m.AddSystemFiles();
        string junction = "jn-" + Guid.NewGuid().ToString("N");
        m.Add(new ModelEntry
        {
            Rec = 40, IsDir = true, Names = { new(5, 5, junction) }, Attr = 0x410,
            Streams = b => b.IndexRoot().Reparse(ReparseTag.MountPoint, @"\??\C:\Windows\"),
        });
        m.Add(new ModelEntry { Rec = 41, IsDir = true, Names = { new(5, 5, "OneDrive") }, Attr = 0x410, Streams = b => b.IndexRoot().Reparse(ReparseTag.Cloud) });
        m.Add(new ModelEntry { Rec = 42, Names = { new(41, 1, "doc.txt") }, Size = 10 });
        var (store, _) = m.ToImage().Scan();
        using (store)
        {
            uint jn = new PathResolver(store).Resolve(@"C:\" + junction);
            Assert.True(store.IsDir(jn) && store.GetFlags(jn).Has(NodeFlags.Reparse) && !store.GetFlags(jn).Has(NodeFlags.MountPoint));
            // A junction is an empty directory in the MFT; its target (here missing) is resolved, never the junction itself.
            Assert.Throws<MftValidationException>(() => MftScanEngine.ResolveScanRoot(store, @"C:\" + junction));
            // A cloud folder is a real directory (not a name surrogate) and stays the scan root.
            uint od = MftScanEngine.ResolveScanRoot(store, @"C:\OneDrive");
            Assert.Equal("OneDrive", store.GetNameString(od));
            Assert.Equal(10, store.GetTotalSize(od));
        }
    }

    [Fact]
    public void Scan_root_resolves_folders_of_the_volume_store()
    {
        var model = MftModel.Random(12, dirCount: 10, fileCount: 50);
        var (store, _) = model.ToImage().Scan();
        using (store)
        {
            var dir = model.Entries.Values.First(e => e.IsDir && e.Rec >= 40 && e.Names[0].ParentRec == 5 && e.Names[0].Ns != NtfsConst.NamespaceWin32);
            uint node = MftScanEngine.ResolveScanRoot(store, @"C:\" + dir.Names[0].Name);
            Assert.Equal(dir.Names[0].Name, store.GetNameString(node));
            Assert.Equal(NodeStore.RootNode, MftScanEngine.ResolveScanRoot(store, @"C:\"));
            Assert.Throws<MftValidationException>(() => MftScanEngine.ResolveScanRoot(store, @"C:\no-such-folder-" + Guid.NewGuid().ToString("N")));
        }
    }

    [Fact]
    public void CanScan_requires_elevation_ntfs_and_a_local_device()
    {
        var engine = new MftScanEngine();
        Assert.Equal("MFT", engine.Name);
        var req = new ScanRequest { RootPath = @"C:\" };
        var ntfs = new VolumeInfo { RootPath = @"C:\", FileSystem = "NTFS", DriveType = VolumeDriveType.Fixed };
        bool ok = engine.CanScan(req, ntfs, out string? reason);
        if (!Privileges.IsElevated)
        {
            Assert.False(ok);
            Assert.Equal(MftScanEngine.Reasons.NotElevated, reason);
        }
        else
        {
            Assert.True(ok);
            Assert.False(engine.CanScan(req, ntfs with { FileSystem = "ReFS" }, out reason));
            Assert.Equal(MftScanEngine.Reasons.NotNtfs, reason);
            Assert.False(engine.CanScan(req, ntfs with { DriveType = VolumeDriveType.Remote }, out reason));
            Assert.Equal(MftScanEngine.Reasons.NotLocal, reason);
            Assert.False(engine.CanScan(req, ntfs with { RootPath = @"D:\Mount\X\", VolumeGuidPath = null }, out reason));
            Assert.Equal(MftScanEngine.Reasons.NoDevicePath, reason);
        }
    }
}
