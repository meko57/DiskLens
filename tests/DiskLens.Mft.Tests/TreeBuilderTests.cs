using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

public class TreeBuilderTests
{
    [Theory]
    [InlineData(1, 1024, false, true)]
    [InlineData(2, 1024, true, true)]
    [InlineData(3, 4096, false, false)]
    [InlineData(4, 4096, true, false)]
    public void Random_volume_totals_match_brute_force(int seed, int recordSize, bool showMeta, bool countOnce)
    {
        var model = MftModel.Random(seed, dirCount: 60, fileCount: recordSize == 1024 ? 1500 : 700, recordSize);
        var (store, stats) = model.ToImage().Scan(MftTestImage.TestSettings(showMeta, countOnce));
        using (store)
        {
            Assert.Equal(0, stats.BadRecords);
            Assert.Equal(0, stats.CorruptAttributeRecords);
            Assert.True(stats.ExtensionRecords > 0);
            Assert.True(stats.Build!.MultiLinkRecords > 0);
            Assert.True(stats.Build.OrphanLinks > 0);
            StoreAssert.MatchesModel(store, model, showMeta, countOnce);
            Assert.NotNull(store.Frn);
        }
    }

    private static MftModel Fixture(out Dictionary<string, uint> recs)
    {
        var m = new MftModel();
        m.AddSystemFiles();
        recs = new Dictionary<string, uint>();
        ModelName In(uint dir, ushort seq, string name, byte ns = NtfsConst.NamespaceWin32AndDos) => new(dir, seq, name, ns);
        m.Add(new ModelEntry { Rec = 40, Seq = 3, IsDir = true, Names = { In(5, 5, "Alpha") }, Attr = 0x10 });
        m.Add(new ModelEntry
        {
            Rec = 41, Seq = 1, IsDir = true, Names = { In(40, 3, "Beta") }, Attr = 0x10,
            Streams = b => b.IndexRoot().IndexAllocation(16384),
        });
        m.Add(new ModelEntry { Rec = 50, Names = { In(40, 3, "res.txt") }, Size = 100, Alloc = 0 });
        m.Add(new ModelEntry { Rec = 51, Names = { In(41, 1, "big.bin") }, Size = 1_000_000, Alloc = 1_003_520 });
        // Hard link: (Beta, seq 1) has the smaller full parent FRN than (Alpha, seq 3) → primary is in Beta.
        m.Add(new ModelEntry
        {
            Rec = 52, Seq = 2, Size = 5000, Alloc = 8192,
            Names = { In(40, 3, "one.txt", NtfsConst.NamespaceWin32), In(40, 3, "ONE~1.TXT", NtfsConst.NamespaceDos), In(41, 1, "two.txt") },
        });
        m.Add(new ModelEntry
        {
            Rec = 53, Names = { In(41, 1, "packed.log") }, Size = 300_000, Alloc = 65_536, Attr = 0x820,
            Streams = b => b.DataNonResident(300_000, 327_680, flags: 1, totalAllocated: 65_536),
        });
        m.Add(new ModelEntry
        {
            Rec = 54, Names = { In(40, 3, "download.zip") }, Size = 5000, Alloc = 8192 + 12288,
            Streams = b => b.DataNonResident(5000, 8192).Data(26, name: "Zone.Identifier").DataNonResident(9000, 12288, name: "thumb"),
        });
        m.Add(new ModelEntry { Rec = 55, Names = { In(40, 4, "lost.txt") }, Size = 10, Alloc = 0 }); // stale parent seq
        m.Add(new ModelEntry
        {
            Rec = 56, IsDir = true, Names = { In(5, 5, "Mount") }, Attr = 0x410,
            Streams = b => b.IndexRoot().Reparse(ReparseTag.MountPoint, @"\??\Volume{00000000-1111-2222-3333-444444444444}\"),
        });
        m.Add(new ModelEntry
        {
            Rec = 57, Names = { In(41, 1, "app.exe") }, Size = 100_000, Alloc = 32_768, Attr = 0x620,
            Streams = b => b.DataNonResident(100_000, 102_400, flags: NtfsConst.AttrFlagSparse, totalAllocated: 0)
                .Reparse(ReparseTag.Wof).DataNonResident(30_000, 32_768, name: NtfsConst.WofStreamName),
        });
        m.Add(new ModelEntry
        {
            Rec = 58, Names = { In(5, 5, "cloud.docx") }, Size = 40_000, Alloc = 0, Attr = 0x400420,
            Streams = b => b.Reparse(0x9000001A).DataNonResident(40_000, 40_960, flags: NtfsConst.AttrFlagSparse, totalAllocated: 0),
        });
        // Names and an ADS in an extension record (record 70); base carries $ATTRIBUTE_LIST.
        m.Add(new ModelEntry
        {
            Rec = 59, Seq = 9, Names = { In(40, 3, "split.dat"), In(5, 5, "split-link.dat") }, Size = 2000, Alloc = 4096 + 8192,
            Custom = (e, size) =>
            [
                MftModel.DefaultRecord(e, size, includeNames: false, includeStreams: false).DataNonResident(2000, 4096)
                    .AttributeList((NtfsConst.AttrFileName, 0, NtfsConst.MakeReference(70, 1), null)),
                new MftRecordBuilder(70, 1, size).ExtensionOf(59, 9)
                    .Name(40, 3, "split.dat").Name(5, 5, "split-link.dat").DataNonResident(7000, 8192, name: "meta"),
            ],
        });
        // Hard link whose minimum link (parent $RmMetadata, record 26 < Alpha's record 40) lies in the metadata tree.
        m.Add(new ModelEntry { Rec = 60, Names = { In(26, 2, "linked.bin"), In(40, 3, "linked.bin") }, Size = 4000, Alloc = 4096 });
        recs["Alpha"] = 40;
        return m;
    }

    [Fact]
    public void Fixture_volume_semantics()
    {
        var model = Fixture(out _);
        var (store, stats) = model.ToImage().Scan(MftTestImage.TestSettings(showMeta: true, countOnce: true));
        using (store)
        {
            StoreAssert.MatchesModel(store, model, showMeta: true, countOnce: true);
            var r = new PathResolver(store);

            Assert.Equal(@"C:\", store.RootPath);
            Assert.Equal(NodeStore.RootNode, store.ScanRoot);
            Assert.Equal(NtfsConst.MakeReference(5, 5), store.Dirs.Frn[0]);
            Assert.Equal(0u, store.Frn!.Get(5));

            uint res = r.Resolve(@"C:\Alpha\res.txt");
            Assert.True(store.GetFlags(res).Has(NodeFlags.Resident));
            Assert.Equal("txt", store.Extensions.GetName(store.ExtId[res]));

            uint two = r.Resolve(@"C:\Alpha\Beta\two.txt");
            uint one = r.Resolve(@"C:\Alpha\one.txt");
            // Core HardLinkOrder: parent record number first (Alpha = 40 < Beta = 41), sequence numbers ignored.
            Assert.False(store.GetFlags(one).Has(NodeFlags.HardLinkSecondary));
            Assert.True(store.GetFlags(two).Has(NodeFlags.HardLinkSecondary));
            Assert.Equal(2, (int)store.LinkCount[two]);
            Assert.Equal(one, store.Frn.Get(52));
            Assert.Equal((ushort)2, store.Frn.Seq[52]);
            Assert.True(store.HardLinks.TryGetLinks(52, out var group));
            Assert.Equal(new[] { one, two }.Order(), group.Order());
            Assert.Equal(NodeStore.None, r.Resolve(@"C:\Alpha\ONE~1.TXT"));

            uint packed = r.Resolve(@"C:\Alpha\Beta\packed.log");
            Assert.True(store.GetFlags(packed).Has(NodeFlags.Compressed));

            uint dl = r.Resolve(@"C:\Alpha\download.zip");
            Assert.True(store.GetFlags(dl).Has(NodeFlags.HasAds));
            Assert.Equal((26L + 9000, 2), store.AdsInfo[dl]);

            uint lost = r.Resolve(MftModel.Orphans + @"\lost.txt");
            Assert.NotEqual(NodeStore.None, lost);
            Assert.True(store.GetFlags(store.Parent[lost]).Has(NodeFlags.Synthetic));

            uint mount = r.Resolve(@"C:\Mount");
            Assert.True(store.GetFlags(mount).Has(NodeFlags.MountPoint));
            Assert.Equal(@"\\?\Volume{00000000-1111-2222-3333-444444444444}\", store.MountTargets[mount]);
            Assert.Equal(ReparseTag.MountPoint, store.ReparseTags[mount]);

            uint wof = r.Resolve(@"C:\Alpha\Beta\app.exe");
            Assert.True(store.GetFlags(wof).Has(NodeFlags.Wof));
            Assert.False(store.GetFlags(wof).Has(NodeFlags.HasAds));

            uint cloud = r.Resolve(@"C:\cloud.docx");
            Assert.True(store.GetFlags(cloud).Has(NodeFlags.CloudPlaceholder));

            uint split = r.Resolve(@"C:\Alpha\split.dat");
            uint splitLink = r.Resolve(@"C:\split-link.dat");
            Assert.Equal(2, (int)store.LinkCount[split]);
            // Core HardLinkOrder compares parent record numbers only: root (5) < Alpha (40) → the root link is primary.
            Assert.True(store.GetFlags(split).Has(NodeFlags.HardLinkSecondary));
            Assert.False(store.GetFlags(splitLink).Has(NodeFlags.HardLinkSecondary));
            Assert.True(store.GetFlags(split).Has(NodeFlags.HasAds) || store.GetFlags(splitLink).Has(NodeFlags.HasAds));
            Assert.Equal(1, stats.ExtensionRecords);

            // Metadata shown: $MFT under the synthetic node, $Extend subtree intact, $BadClus:$Bad ignored.
            uint mft = r.Resolve(MftModel.Meta + @"\$MFT");
            Assert.NotEqual(NodeStore.None, mft);
            Assert.NotEqual(NodeStore.None, r.Resolve(MftModel.Meta + @"\$Extend\$RmMetadata\$Txf\$Tops"));
            Assert.Equal(0, store.Alloc[r.Resolve(MftModel.Meta + @"\$BadClus")]);
            Assert.Equal(65536, store.Alloc[r.Resolve(MftModel.Meta + @"\$Extend\$UsnJrnl")]);
            Assert.Equal(NodeStore.None, r.Resolve(@"C:\$MFT"));

            // Metadata shown: the global minimum link is primary even inside the metadata tree.
            uint linkedMeta = r.Resolve(MftModel.Meta + @"\$Extend\$RmMetadata\linked.bin");
            Assert.False(store.GetFlags(linkedMeta).Has(NodeFlags.HardLinkSecondary));
            Assert.True(store.GetFlags(r.Resolve(@"C:\Alpha\linked.bin")).Has(NodeFlags.HardLinkSecondary));
            Assert.Equal(linkedMeta, store.Frn.Get(60));
        }
    }

    [Fact]
    public void Finalize_keeps_the_bulk_filled_frn_map()
    {
        // The tree builder fills FrnMap.NodePlusOne / Seq directly (not through Set/TryClaim); the end-of-scan trim
        // must not decommit those records (USN live updates resolve every change through this map).
        var model = Fixture(out _);
        var (store, _) = model.ToImage().Scan(MftTestImage.TestSettings(showMeta: true, countOnce: true));
        using (store)
        {
            var r = new PathResolver(store);
            uint one = r.Resolve(@"C:\Alpha\one.txt");
            uint big = r.Resolve(@"C:\Alpha\Beta\big.bin");
            uint linkedMeta = r.Resolve(MftModel.Meta + @"\$Extend\$RmMetadata\linked.bin");
            var frn = store.Frn!;

            StoreFinalizer.Finalize(store);

            Assert.Equal(StorePhase.Complete, store.Phase);
            Assert.Equal(0u, frn.Get(5));
            Assert.Equal(one, frn.Get(52));
            Assert.Equal(one, frn.GetExact(NtfsConst.MakeReference(52, 2)));
            Assert.Equal((ushort)2, frn.Seq[52]);
            Assert.Equal(big, frn.Get(51));
            Assert.Equal(linkedMeta, frn.Get(60));
            Assert.Equal(r.Resolve(@"C:\Alpha\Beta"), frn.Get(41));
            Assert.True(frn.RecordEnd > 60, $"RecordEnd {frn.RecordEnd}");
        }
    }

    [Fact]
    public void Metadata_is_dropped_when_hidden_and_index_allocation_is_optional()
    {
        var model = Fixture(out _);
        var img = model.ToImage();
        var (hidden, _) = img.Scan(MftTestImage.TestSettings(showMeta: false));
        using (hidden)
        {
            StoreAssert.MatchesModel(hidden, model, showMeta: false, countOnce: true);
            var r = new PathResolver(hidden);
            Assert.Equal(NodeStore.None, r.Resolve(MftModel.Meta));
            uint beta = r.Resolve(@"C:\Alpha\Beta");
            Assert.Equal(0, hidden.Alloc[beta]);
            // The minimum link of record 60 was dropped with the metadata tree: the visible link becomes primary, so the
            // file is still counted once and FrnMap finds it.
            uint linked = r.Resolve(@"C:\Alpha\linked.bin");
            Assert.False(hidden.GetFlags(linked).Has(NodeFlags.HardLinkSecondary));
            Assert.Equal(linked, hidden.Frn!.Get(60));
            Assert.Equal(2, (int)hidden.LinkCount[linked]);
            // Nothing named $... anywhere: metafile nodes were never created (linear passes cannot see them).
            for (uint i = 0; i < hidden.ReadableNodeCount; i++)
                if (hidden.IsLive(i) && i != 0) Assert.NotEqual('$', hidden.GetName(i)[0]);
        }

        model.Entries[41].Alloc = 16384; // index allocation becomes the directory's own allocation
        var (withIndex, _) = img.Scan(MftTestImage.TestSettings(showMeta: false, indexAlloc: true));
        using (withIndex)
        {
            StoreAssert.MatchesModel(withIndex, model, showMeta: false, countOnce: true);
            uint beta = new PathResolver(withIndex).Resolve(@"C:\Alpha\Beta");
            Assert.Equal(16384, withIndex.Alloc[beta]);
        }
    }

    [Fact]
    public void Every_link_counted_when_hard_links_are_not_deduplicated()
    {
        var model = Fixture(out _);
        var (store, _) = model.ToImage().Scan(MftTestImage.TestSettings(countOnce: false));
        using (store)
        {
            StoreAssert.MatchesModel(store, model, showMeta: false, countOnce: false);
            var r = new PathResolver(store);
            Assert.False(store.GetFlags(r.Resolve(@"C:\Alpha\one.txt")).Has(NodeFlags.HardLinkSecondary));
            Assert.True(store.HardLinks.TryGetLinks(52, out _));
        }
    }

    [Fact]
    public void Root_self_loop_and_parent_cycles_are_broken()
    {
        var m = new MftModel();
        m.AddSystemFiles();
        // X (60) and Y (61) are each other's parent (torn snapshot); Z is a file inside X.
        m.Add(new ModelEntry { Rec = 60, IsDir = true, Names = { new(61, 1, "X") } });
        m.Add(new ModelEntry { Rec = 61, IsDir = true, Names = { new(60, 1, "Y") } });
        m.Add(new ModelEntry { Rec = 62, Names = { new(60, 1, "z.bin") }, Size = 7000, Alloc = 8192 });
        // A directory whose parent is itself.
        m.Add(new ModelEntry { Rec = 63, IsDir = true, Names = { new(63, 1, "Self") } });
        var (store, stats) = m.ToImage().Scan(MftTestImage.TestSettings());
        using (store)
        {
            Assert.Equal(2, stats.Build!.CutCycles);
            StoreAssert.AssertStructure(store);
            var r = new PathResolver(store);
            uint orphans = r.Resolve(MftModel.Orphans);
            Assert.NotEqual(NodeStore.None, orphans);
            Assert.Equal(7000, store.GetTotalSize(orphans));
            Assert.Equal(7000, store.GetTotalSize(NodeStore.RootNode));
            Assert.Equal(3, store.GetDirCount(orphans));
            Assert.NotEqual(NodeStore.None, r.Resolve(MftModel.Orphans + @"\Self"));
            // Root has no child named "." (record 5 self loop).
            Assert.Equal(NodeStore.None, r.Resolve(@"C:\."));
            uint y = r.Resolve(MftModel.Orphans + @"\Y");
            uint x = r.Resolve(MftModel.Orphans + @"\X");
            Assert.True(y != NodeStore.None || x != NodeStore.None);
            Assert.NotEqual(NodeStore.None, r.Resolve(MftModel.Orphans + (y != NodeStore.None ? @"\Y\X\z.bin" : @"\X\z.bin")));
        }
    }
}
