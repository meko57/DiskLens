using DiskLens.Core.Interop;
using DiskLens.Core.Memory;
using DiskLens.Engines.Dir;

namespace DiskLens.Dir.Tests;

/// <summary>Struct layouts and the work-stealing deque.</summary>
public sealed unsafe class LowLevelTests
{
    /// <summary>
    /// Verifies the FILE_ID_EXTD_DIR_INFORMATION / FILE_ID_BOTH_DIR_INFORMATION / FILE_FULL_DIR_INFORMATION
    /// offsets in <see cref="DirLayout"/> against independent APIs on a live directory.
    /// </summary>
    [Fact]
    public void DirectoryInformationLayouts_MatchIndependentApis()
    {
        string dir = Path.Combine(Path.GetTempPath(), "DiskLens.Layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "probe.bin");
            File.WriteAllBytes(file, new byte[12_345]);
            var mtime = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(file, mtime);
            File.SetAttributes(file, FileAttributes.Archive | FileAttributes.Hidden);
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            var (idLow, idHigh) = TestNative.GetFileId(file);

            foreach (var (infoClass, nameOffset, idOffset) in new[]
            {
                (FileInfoClass.IdExtdDirectory, DirLayout.ExtdFileName, DirLayout.ExtdFileId),
                (FileInfoClass.IdBothDirectory, DirLayout.BothFileName, DirLayout.BothFileId),
                (FileInfoClass.FullDirectory, DirLayout.FullFileName, -1),
            })
            {
                using var h = TestNative.OpenDirectory(dir, NtAccess.ListDirectory | NtAccess.Synchronize);
                using var buffer = new AlignedBuffer(64 * 1024);
                IO_STATUS_BLOCK iosb;
                int st = NtDll.NtQueryDirectoryFileEx(h.DangerousGetHandle(), 0, 0, 0, &iosb, buffer.Pointer, 64 * 1024, infoClass, 0, null);
                Assert.Equal(NtStatus.Success, st);
                bool found = false, foundSub = false;
                byte* p = buffer.Pointer;
                while (true)
                {
                    int nameLen = (int)(*(uint*)(p + DirLayout.FileNameLength) / 2);
                    var name = new ReadOnlySpan<char>(p + nameOffset, nameLen);
                    uint attr = *(uint*)(p + DirLayout.FileAttributes);
                    if (name.SequenceEqual("probe.bin"))
                    {
                        found = true;
                        Assert.Equal(12_345, *(long*)(p + DirLayout.EndOfFile));
                        Assert.True(*(long*)(p + DirLayout.AllocationSize) >= 12_345);
                        Assert.Equal(mtime.ToFileTimeUtc(), *(long*)(p + DirLayout.LastWriteTime));
                        Assert.Equal((uint)File.GetAttributes(file), attr);
                        if (infoClass == FileInfoClass.IdExtdDirectory)
                        {
                            Assert.Equal(idLow, *(ulong*)(p + idOffset));
                            Assert.Equal(idHigh, *(ulong*)(p + idOffset + 8));
                            Assert.Equal(0u, *(uint*)(p + DirLayout.ExtdReparsePointTag));
                        }
                        else if (idOffset >= 0)
                        {
                            Assert.Equal(idLow, *(ulong*)(p + idOffset));
                        }
                    }
                    else if (name.SequenceEqual("sub"))
                    {
                        foundSub = true;
                        Assert.NotEqual(0u, attr & FileAttr.Directory);
                    }
                    uint next = *(uint*)p;
                    if (next == 0) break;
                    p += next;
                }
                Assert.True(found && foundSub, $"class {infoClass}: entries not found");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"\??\Volume{12345678-1234-1234-1234-123456789abc}\", @"\\?\Volume{12345678-1234-1234-1234-123456789abc}\", true)]
    [InlineData(@"\??\C:\Users\x\target", @"C:\Users\x\target", false)]
    [InlineData(@"\??\UNC\server\share\dir", @"\\server\share\dir", false)]
    public void MountPointReparseBuffer_IsParsed(string substitute, string expected, bool isVolume)
    {
        // Volume mount points need admin to create, so the parser is checked on a synthetic REPARSE_DATA_BUFFER.
        string print = "print";
        byte[] buf = new byte[16 + (substitute.Length + 1 + print.Length + 1) * 2];
        fixed (byte* p = buf)
        {
            *(uint*)p = ReparseTag.MountPoint;
            *(ushort*)(p + 4) = (ushort)(buf.Length - 8);
            *(ushort*)(p + 8) = 0;
            *(ushort*)(p + 10) = (ushort)(substitute.Length * 2);
            *(ushort*)(p + 12) = (ushort)((substitute.Length + 1) * 2);
            *(ushort*)(p + 14) = (ushort)(print.Length * 2);
            substitute.AsSpan().CopyTo(new Span<char>(p + 16, substitute.Length));
            print.AsSpan().CopyTo(new Span<char>(p + 16 + (substitute.Length + 1) * 2, print.Length));
            string? target = ReparseReader.Parse(p, buf.Length, out bool volume);
            Assert.Equal(expected, target);
            Assert.Equal(isVolume, volume);
        }
    }

    [Fact]
    public void DirHandleTable_TicketsAreRecycledByTheLastChild()
    {
        using var t = new DirHandleTable();
        Assert.Equal(0, t.Get(DirHandleTable.NoTicket));
        t.Release(DirHandleTable.NoTicket); // the scan root has no parent ticket: no-op
        for (int round = 0; round < 1000; round++)
        {
            uint a = t.Reserve();
            uint b = t.Reserve();
            t.Register(a, 0, 2); // enumerated by path: no handle, two children
            t.Register(b, 0, 1);
            t.Release(a);
            t.Release(b);        // b's only child: recycled
            t.Release(a);        // a's last child: recycled
        }
        t.Unreserve(t.Reserve()); // reserved but never registered (no child scheduled)
        Assert.Equal(2u, t.PeakTickets);

        // Concurrent parents: the table never holds more tickets than parents registered at the same time.
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            for (int i = 0; i < 20_000; i++)
            {
                uint p = t.Reserve();
                t.Register(p, 0, 3);
                for (int c = 0; c < 3; c++) t.Release(p);
            }
        });
        Assert.InRange(t.PeakTickets, 2u, 10u);
        Assert.Equal(0, t.CloseAll());
        Assert.Equal(0, t.OpenCount);
    }

    [Fact]
    public void WorkStealingDeque_EveryItemTakenExactlyOnce()
    {
        const int N = 300_000;
        var dq = new WorkStealingDeque(16);
        var seen = new int[N];
        bool done = false;
        var thieves = new Thread[4];
        for (int t = 0; t < thieves.Length; t++)
        {
            thieves[t] = new Thread(() =>
            {
                while (!Volatile.Read(ref done))
                {
                    if (dq.TrySteal(out ulong x)) Interlocked.Increment(ref seen[x]);
                }
            });
            thieves[t].Start();
        }
        for (uint i = 0; i < N; i++)
        {
            dq.Push(i);
            if (i % 3 == 0 && dq.TryPop(out ulong x)) Interlocked.Increment(ref seen[x]);
            if (i % 1000 == 0) { while (dq.TryPop(out x)) Interlocked.Increment(ref seen[x]); }
        }
        while (dq.TryPop(out ulong x)) Interlocked.Increment(ref seen[x]);
        // Wait until thieves drained anything in flight, then stop them.
        SpinWait.SpinUntil(() => dq.IsEmpty, 5000);
        Volatile.Write(ref done, true);
        foreach (var t in thieves) t.Join();
        while (dq.TrySteal(out ulong x)) Interlocked.Increment(ref seen[x]);

        for (int i = 0; i < N; i++) Assert.True(seen[i] == 1, $"item {i} taken {seen[i]} times");
    }
}
