using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Memory;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.Engines.Dir;

/// <summary>
/// One run of the directory engine: N dedicated worker threads with work-stealing deques of DirIds.
/// A work item opens its directory relative to the parent's handle, enumerates it into a
/// <see cref="DirectoryBatch"/>, publishes it with <see cref="DirectoryPublisher"/> and schedules the
/// sub-directories that should be descended.
/// </summary>
internal sealed unsafe class DirScan : IDisposable
{
    private const int QueryBufferSize = 64 * 1024;
    private const int SpinRounds = 40;

    // Internal enumeration results (never valid NTSTATUS values).
    private const int ResultCancelled = 1;
    private const int ResultSwitchToFind = 2;

    private const int StopNone = 0;
    private const int StopCancelled = 1;
    private const int StopOutOfMemory = 2;
    private const int StopFault = 3;

    private readonly ScanSession _session;
    private readonly NodeStore _store;
    private readonly DirTable _dirs;
    private readonly ScanOptions _options;
    private readonly CancellationToken _ct;
    private readonly DirHandleTable _handles;
    private readonly Worker[] _workers;
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly bool _hasQueryEx = DirInterop.HasQueryDirectoryFileEx;
    private readonly bool _isNtfs;
    private readonly long _cluster;
    private readonly bool _dedup;
    private readonly FrnMap? _frn;
    private readonly CompressedSizeQuery _compressedQuery;
    private readonly bool _volCompression;
    private readonly bool _volSparse;
    private readonly Lock _ioLock = new();

    private nint _rootHandle;
    private int _mode;
    private int _queryFlags;
    private int _outstanding;
    private int _sleepers;
    private int _stop;
    private Exception? _fault;
    private Timer? _cancelTimer;
    private bool _finished;

    private long _entries;
    private long _directories;
    private long _openFailures;
    private long _compressedQueries;
    private long _mountReads;
    private int _leaked;

    public DirScan(ScanSession session, NodeStore store, DirEngineSettings settings, int threads, nint rootHandle,
        DirEnumMode startMode, bool onDiskFlag, CancellationToken ct)
    {
        _session = session;
        _store = store;
        _dirs = store.Dirs;
        _options = session.Request.Options;
        _ct = ct;
        var vol = session.Volume;
        _isNtfs = vol.IsNtfs;
        _cluster = Math.Max(1, vol.ClusterSize);
        _volCompression = vol.SupportsCompression;
        _volSparse = vol.SupportsSparse;
        _compressedQuery = settings.CompressedSize;
        _frn = store.Frn;
        _dedup = _frn != null && _options.CountHardLinksOnce;
        _mode = (int)startMode;
        _queryFlags = onDiskFlag ? (int)QueryFlags.ReturnOnDiskEntriesOnly : 0;
        _rootHandle = rootHandle;
        _handles = new DirHandleTable();
        _handles.OnOpened(); // the root handle

        _workers = new Worker[Math.Clamp(threads, 1, 64)];
        for (int i = 0; i < _workers.Length; i++) _workers[i] = new Worker(store.Names, (uint)(i * 0x9E3779B9u + 1));
    }

    public int ThreadCount => _workers.Length;
    public DirEnumMode FinalMode => (DirEnumMode)Volatile.Read(ref _mode);
    public bool OnDiskFlag => Volatile.Read(ref _queryFlags) != 0;
    public Exception? Fault => Volatile.Read(ref _fault);
    public bool OutOfMemory => Volatile.Read(ref _stop) == StopOutOfMemory;
    public long Entries => Volatile.Read(ref _entries);
    public long Directories => Volatile.Read(ref _directories);
    public long OpenFailures => Volatile.Read(ref _openFailures);
    public long CompressedQueries => Volatile.Read(ref _compressedQueries);
    public long MountPointReads => Volatile.Read(ref _mountReads);
    public long HandlesOpened => _handles.TotalOpened;
    public int PeakOpenHandles => _handles.PeakOpenCount;
    public long PeakHandleTickets => _handles.PeakTickets;
    public int HandlesLeaked => _leaked;

    private bool IsStopping => Volatile.Read(ref _stop) != StopNone || _ct.IsCancellationRequested;

    // ---- orchestration -----------------------------------------------------------------------------

    /// <summary>Runs the workers to completion (or until cancelled / stopped) on dedicated threads.</summary>
    public void Run()
    {
        _outstanding = 1;
        _workers[0].Deque.Push(Item(NodeStore.RootDir, DirHandleTable.NoTicket));

        using var reg = _ct.Register(static s => ((DirScan)s!).OnCancel(), this);
        var threads = new Thread[_workers.Length];
        int started = 0;
        try
        {
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(WorkerMain, 256 * 1024)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                    Name = "DL-Scan-" + i.ToString(CultureInfo.InvariantCulture),
                };
            }
            for (; started < threads.Length; started++) threads[started].Start(_workers[started]);
        }
        catch (Exception ex)
        {
            // Never return (and let Dispose free the worker buffers) while started workers still run:
            // they drain the remaining work as skipped once the fault is recorded.
            RecordFault(ex);
        }
        for (int i = 0; i < started; i++) threads[i].Join();

        lock (_ioLock)
        {
            _finished = true;
            _cancelTimer?.Dispose();
            _cancelTimer = null;
            foreach (var w in _workers)
            {
                nint th = w.ThreadHandle;
                w.ThreadHandle = 0;
                if (th != 0) Kernel32.CloseHandle(th);
            }
        }

        // Safety net: nothing should be left, but never leak handles.
        nint root = Interlocked.Exchange(ref _rootHandle, 0);
        if (root != 0)
        {
            _handles.Close(root);
            _leaked++;
        }
        _leaked += _handles.CloseAll();
    }

    private void OnCancel()
    {
        Interlocked.CompareExchange(ref _stop, StopCancelled, StopNone);
        lock (_ioLock)
        {
            if (_finished) return;
            CancelWorkerIo();
            // A worker may start a new synchronous call right after this one: keep cancelling until done.
            _cancelTimer ??= new Timer(static s => ((DirScan)s!).CancelTick(), this, 50, 50);
        }
    }

    private void CancelTick()
    {
        lock (_ioLock)
        {
            if (!_finished) CancelWorkerIo();
        }
    }

    private void CancelWorkerIo()
    {
        foreach (var w in _workers)
        {
            nint th = w.ThreadHandle;
            if (th != 0) Kernel32.CancelSynchronousIo(th);
        }
    }

    private void RequestStop(int reason) => Interlocked.CompareExchange(ref _stop, reason, StopNone);

    private void RecordFault(Exception ex)
    {
        Interlocked.CompareExchange(ref _fault, ex, null);
        RequestStop(StopFault);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void WorkerMain(object? state)
    {
        var w = (Worker)state!;
        nint th = Kernel32.DuplicateCurrentThreadHandle();
        lock (_ioLock)
        {
            if (_finished) { if (th != 0) Kernel32.CloseHandle(th); }
            else w.ThreadHandle = th;
        }
        try
        {
            while (true)
            {
                if (w.Deque.TryPop(out ulong item) || TrySteal(w, out item))
                {
                    Execute(w, item);
                    continue;
                }
                if (Volatile.Read(ref _outstanding) == 0) break;
                if (SpinForWork(w, out item))
                {
                    Execute(w, item);
                    continue;
                }
                if (Volatile.Read(ref _outstanding) == 0) break;

                Interlocked.Increment(ref _sleepers);
                if (AnyWorkVisible() || Volatile.Read(ref _outstanding) == 0)
                {
                    Interlocked.Decrement(ref _sleepers);
                    continue;
                }
                _signal.Wait();
                Interlocked.Decrement(ref _sleepers);
            }
        }
        catch (Exception ex)
        {
            RecordFault(ex);
        }
    }

    private bool SpinForWork(Worker w, out ulong item)
    {
        for (int i = 0; i < SpinRounds; i++)
        {
            if (i < SpinRounds / 2) Thread.SpinWait(30);
            else Thread.Yield();
            if (TrySteal(w, out item)) return true;
            if (Volatile.Read(ref _outstanding) == 0) break;
        }
        item = 0;
        return false;
    }

    /// <summary>A work item: the directory to enumerate and the ticket of its parent's handle.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Item(uint dirId, uint parentTicket) => dirId | ((ulong)parentTicket << 32);

    private bool TrySteal(Worker self, out ulong item)
    {
        int n = _workers.Length;
        if (n > 1)
        {
            uint r = self.NextRandom();
            int start = (int)(r % (uint)n);
            for (int round = 0; round < 2; round++)
            {
                for (int i = 0; i < n; i++)
                {
                    var victim = _workers[(start + i) % n];
                    if (victim == self || victim.Deque.IsEmpty) continue;
                    if (victim.Deque.TrySteal(out item)) return true;
                }
            }
        }
        item = 0;
        return false;
    }

    private bool AnyWorkVisible()
    {
        foreach (var w in _workers)
            if (!w.Deque.IsEmpty) return true;
        return false;
    }

    private void Wake(int count)
    {
        if (count <= 0) return;
        Interlocked.MemoryBarrier();
        int sleepers = Volatile.Read(ref _sleepers);
        if (sleepers > 0) _signal.Release(Math.Min(sleepers, count));
    }

    private void Execute(Worker w, ulong item)
    {
        uint dirId = (uint)item;
        w.DirCompleted = false;
        try
        {
            ProcessDirectory(w, dirId, (uint)(item >> 32));
        }
        catch (Exception ex)
        {
            if (ex is InsufficientMemoryException or OutOfMemoryException) RequestStop(StopOutOfMemory);
            else RecordFault(ex);
            if (!w.DirCompleted)
            {
                try { DirectoryPublisher.MarkSkipped(_store, dirId, NodeFlags.Partial); }
                catch (Exception) { /* store is out of memory too; totals stay pending */ }
            }
        }
        finally
        {
            Interlocked.Increment(ref _directories);
            if (Interlocked.Decrement(ref _outstanding) == 0) _signal.Release(_workers.Length);
        }
    }

    // ---- one directory -----------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ProcessDirectory(Worker w, uint dirId, uint parentTicket)
    {
        uint node = _dirs.Node[dirId];
        bool isRoot = dirId == NodeStore.RootDir;
        bool released = isRoot;
        nint h = 0;
        try
        {
            if (isRoot) h = Interlocked.Exchange(ref _rootHandle, 0);

            if (IsStopping)
            {
                if (!released) { _handles.Release(parentTicket); released = true; }
                DirectoryPublisher.MarkSkipped(_store, dirId, NodeFlags.Partial);
                w.DirCompleted = true;
                return;
            }

            int status = 0;
            if (!isRoot && (DirEnumMode)Volatile.Read(ref _mode) != DirEnumMode.FindFirst)
                status = OpenChild(parentTicket, node, out h);
            if (!released) { _handles.Release(parentTicket); released = true; }
            if (status < 0)
            {
                FailDirectory(w, dirId, node, status);
                return;
            }

            var batch = w.Batch;
            batch.Clear();
            w.MountIndices.Clear();
            w.MountTargets.Clear();

            string? dirPath = null;
            int enumStatus;
            if (h == 0 || (DirEnumMode)Volatile.Read(ref _mode) == DirEnumMode.FindFirst)
            {
                enumStatus = EnumerateByPath(w, node, out dirPath);
            }
            else
            {
                enumStatus = EnumerateNt(w, h);
                if (enumStatus == ResultSwitchToFind)
                {
                    batch.Clear();
                    w.MountIndices.Clear();
                    enumStatus = EnumerateByPath(w, node, out dirPath);
                }
            }

            bool cancelled = enumStatus == ResultCancelled || (enumStatus == NtStatus.Cancelled && IsStopping);
            uint ticket = DirHandleTable.NoTicket;
            bool failed = !cancelled && enumStatus < 0;
            if (failed && batch.Count == 0)
            {
                FailDirectory(w, dirId, node, enumStatus);
                return;
            }

            if (w.MountIndices.Count > 0) ReadMountTargets(w, h, dirPath, node);

            var res = DirectoryPublisher.Publish(_store, dirId, batch, w.Names, _dedup);
            w.DirCompleted = true;
            int count = batch.Count;
            Interlocked.Add(ref _entries, count);
            _session.AddItems(count);

            if (cancelled)
            {
                _store.SetFlags(node, NodeFlags.Partial);
            }
            else if (failed)
            {
                _store.SetFlags(node, NodeFlags.Inaccessible);
                Aggregator.PropagateUp(_dirs, dirId, 0, 0, 0, 0, 1);
            }

            // Everything that can run out of memory happens before the scheduling loop: from here on the
            // sub-directories' pending tokens are live, and each one must be completed exactly once (scheduled or
            // skipped), or the tree never reports completion.
            try
            {
                if (failed) _session.ReportError(node, enumStatus);
                if (count > 0)
                {
                    if (_frn != null) ClaimIds(batch, res.FirstNode);
                    foreach (var (index, target) in w.MountTargets) _store.MountTargets[res.FirstNode + (uint)index] = target;
                }
                if (res.SubdirCount > 0)
                {
                    if (w.Children.Length < res.SubdirCount) w.Children = new uint[Math.Max(res.SubdirCount, w.Children.Length * 2)];
                    ticket = _handles.Reserve();
                }
            }
            catch (Exception ex) when (ex is InsufficientMemoryException or OutOfMemoryException)
            {
                RequestStop(StopOutOfMemory); // IsStopping below: every sub-directory is completed as Partial
            }

            if (res.SubdirCount == 0) return;

            // Schedule the sub-directories that are descended; complete the others right away.
            bool stop = cancelled || IsStopping;
            uint[] kids = w.Children;
            int k = 0;
            uint cd = res.FirstChildDir;
            var entries = batch.Entries;
            for (int i = 0; i < count; i++)
            {
                ref StagedEntry e = ref entries[i];
                if ((e.Flags & NodeFlags.IsDir) == 0) continue;
                uint d = cd++;
                if (stop)
                {
                    DirectoryPublisher.MarkSkipped(_store, d, NodeFlags.Partial);
                    continue;
                }
                if (!ShouldDescend(in e, out NodeFlags skipFlag))
                {
                    DirectoryPublisher.MarkSkipped(_store, d, skipFlag);
                    continue;
                }
                kids[k++] = d;
            }
            if (k == 0)
            {
                _handles.Unreserve(ticket);
                return;
            }

            _handles.Register(ticket, h, k);
            h = 0; // owned by the handle table now; the last child closes it
            Interlocked.Add(ref _outstanding, k);
            for (int j = k - 1; j >= 0; j--) w.Deque.Push(Item(kids[j], ticket)); // first entry is popped first
            Wake(k - 1);
        }
        finally
        {
            if (h != 0) _handles.Close(h);
            if (!released) _handles.Release(parentTicket);
        }
    }

    private void FailDirectory(Worker w, uint dirId, uint node, int status)
    {
        if (IsStopping && (status == NtStatus.Cancelled || status == ResultCancelled))
        {
            DirectoryPublisher.MarkSkipped(_store, dirId, NodeFlags.Partial);
            w.DirCompleted = true;
            return;
        }
        Interlocked.Increment(ref _openFailures);
        _session.ReportError(node, status);
        DirectoryPublisher.MarkFailed(_store, dirId, inaccessible: true);
        w.DirCompleted = true;
    }

    private bool ShouldDescend(in StagedEntry e, out NodeFlags skipFlag)
    {
        skipFlag = NodeFlags.None;
        if ((e.Flags & NodeFlags.Reparse) != 0 && (e.ReparseTag == 0 || ReparseTag.IsNameSurrogate(e.ReparseTag)))
            return false; // junction, symlink, mount point (or unknown tag): never followed
        if ((e.Attributes & FileAttr.RecallOnOpen) != 0 && _options.SkipUnpopulatedCloudDirs)
        {
            skipFlag = NodeFlags.Partial; // listing is not local; populating it would hit the network
            return false;
        }
        return true;
    }

    /// <summary>Fills the FRN map with directories (and, without de-duplication, files plus their link groups).</summary>
    private void ClaimIds(DirectoryBatch batch, uint firstNode)
    {
        var frn = _frn!;
        var entries = batch.Entries;
        for (int i = 0; i < batch.Count; i++)
        {
            ref StagedEntry e = ref entries[i];
            if (e.FileId == 0) continue;
            uint node = firstNode + (uint)i;
            if ((e.Flags & NodeFlags.IsDir) != 0)
            {
                frn.TryClaim(e.FileId, node, out _);
            }
            else if (!_dedup && !frn.TryClaim(e.FileId, node, out uint owner))
            {
                _store.HardLinks.Add(e.FileId & FrnMap.RecordMask, owner, node);
            }
        }
    }

    private int OpenChild(uint parentTicket, uint node, out nint h)
    {
        nint parent = _handles.Get(parentTicket);
        ReadOnlySpan<char> name = _store.GetName(node);
        if (parent != 0)
        {
            int st;
            fixed (char* p = name)
            {
                var us = UNICODE_STRING.FromSpan(p, name.Length);
                var oa = OBJECT_ATTRIBUTES.Create(parent, &us);
                IO_STATUS_BLOCK iosb;
                st = NtDll.NtOpenFile(out h, NtAccess.ListDirectory | NtAccess.Synchronize, &oa, &iosb, NtAccess.ShareAll,
                    NtAccess.OptDirectoryFile | NtAccess.OptSynchronousIoNonAlert | NtAccess.OptOpenForBackupIntent | NtAccess.OptOpenReparsePoint);
            }
            if (st >= 0)
            {
                _handles.OnOpened();
                return st;
            }
            h = 0;
            if (!DirLayout.IsFallbackTrigger(st)) return st;
        }

        // Path-based open: parent enumerated without a handle, or an odd redirector rejected the relative open.
        string path = PathNormalizer.ToExtended(PathBuilder.GetFullPath(_store, node));
        h = DirInterop.CreateFile(path, NtAccess.ListDirectory | NtAccess.Synchronize, NtAccess.ShareAll, NtAccess.OpenExisting,
            NtAccess.FlagBackupSemantics | NtAccess.FlagOpenReparsePoint);
        if (h == -1)
        {
            h = 0;
            return DirInterop.Win32ToNtStatus(Marshal.GetLastPInvokeError());
        }
        _handles.OnOpened();
        return 0;
    }

    // ---- enumeration -------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int EnumerateNt(Worker w, nint h)
    {
        byte* buf = w.Buffer.Pointer;
        bool first = true;
        bool noFlagRetry = false;
        while (true)
        {
            if (_ct.IsCancellationRequested) return ResultCancelled;
            var mode = (DirEnumMode)Volatile.Read(ref _mode);
            if (mode == DirEnumMode.FindFirst) return ResultSwitchToFind;
            int infoClass = DirLayout.InfoClass(mode);
            uint flags = noFlagRetry ? 0 : (uint)Volatile.Read(ref _queryFlags);

            IO_STATUS_BLOCK iosb = default;
            int st = _hasQueryEx
                ? NtDll.NtQueryDirectoryFileEx(h, 0, 0, 0, &iosb, buf, QueryBufferSize, infoClass, flags, null)
                : NtDll.NtQueryDirectoryFile(h, 0, 0, 0, &iosb, buf, QueryBufferSize, infoClass, 0, null, 0);

            if (st == NtStatus.NoMoreFiles || st == NtStatus.NoSuchFile) return 0;
            if (st >= 0)
            {
                if (iosb.Information == 0) return 0;
                if (first && noFlagRetry) Volatile.Write(ref _queryFlags, 0); // the flag was the problem
                first = false;
                switch (mode)
                {
                    case DirEnumMode.IdExtd: ParseIdExtd(w, h, buf); break;
                    case DirEnumMode.IdBoth: ParseIdBoth(w, h, buf); break;
                    default: ParseFull(w, h, buf); break;
                }
                continue;
            }

            if (first && DirLayout.IsFallbackTrigger(st))
            {
                if (flags != 0 && !noFlagRetry)
                {
                    noFlagRetry = true; // retry the same class without SL_RETURN_ON_DISK_ENTRIES_ONLY
                    continue;
                }
                noFlagRetry = false;
                Interlocked.CompareExchange(ref _mode, (int)mode + 1, (int)mode); // next class in the chain
                continue;
            }
            if (st == NtStatus.Cancelled && IsStopping) return ResultCancelled;
            return st;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ParseIdExtd(Worker w, nint h, byte* p)
    {
        while (true)
        {
            uint next = *(uint*)(p + DirLayout.NextEntryOffset);
            int nameLen = (int)(*(uint*)(p + DirLayout.FileNameLength) >> 1);
            char* name = (char*)(p + DirLayout.ExtdFileName);
            if (!DirInterop.IsDotOrDotDot(name, nameLen))
            {
                uint attr = *(uint*)(p + DirLayout.FileAttributes);
                uint tag = (attr & FileAttr.ReparsePoint) != 0 ? *(uint*)(p + DirLayout.ExtdReparsePointTag) : 0;
                ulong idLow = *(ulong*)(p + DirLayout.ExtdFileId);
                ulong idHigh = *(ulong*)(p + DirLayout.ExtdFileId + 8);
                AddEntry(w, h, null, name, nameLen, attr, tag, idHigh == 0 ? idLow : 0,
                    *(long*)(p + DirLayout.LastWriteTime), *(long*)(p + DirLayout.EndOfFile), *(long*)(p + DirLayout.AllocationSize), true);
            }
            if (next == 0) return;
            p += next;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ParseIdBoth(Worker w, nint h, byte* p)
    {
        while (true)
        {
            uint next = *(uint*)(p + DirLayout.NextEntryOffset);
            int nameLen = (int)(*(uint*)(p + DirLayout.FileNameLength) >> 1);
            char* name = (char*)(p + DirLayout.BothFileName);
            if (!DirInterop.IsDotOrDotDot(name, nameLen))
            {
                uint attr = *(uint*)(p + DirLayout.FileAttributes);
                uint tag = (attr & FileAttr.ReparsePoint) != 0 ? *(uint*)(p + DirLayout.EaSize) : 0;
                AddEntry(w, h, null, name, nameLen, attr, tag, *(ulong*)(p + DirLayout.BothFileId),
                    *(long*)(p + DirLayout.LastWriteTime), *(long*)(p + DirLayout.EndOfFile), *(long*)(p + DirLayout.AllocationSize), true);
            }
            if (next == 0) return;
            p += next;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ParseFull(Worker w, nint h, byte* p)
    {
        while (true)
        {
            uint next = *(uint*)(p + DirLayout.NextEntryOffset);
            int nameLen = (int)(*(uint*)(p + DirLayout.FileNameLength) >> 1);
            char* name = (char*)(p + DirLayout.FullFileName);
            if (!DirInterop.IsDotOrDotDot(name, nameLen))
            {
                uint attr = *(uint*)(p + DirLayout.FileAttributes);
                uint tag = (attr & FileAttr.ReparsePoint) != 0 ? *(uint*)(p + DirLayout.EaSize) : 0;
                AddEntry(w, h, null, name, nameLen, attr, tag, 0,
                    *(long*)(p + DirLayout.LastWriteTime), *(long*)(p + DirLayout.EndOfFile), *(long*)(p + DirLayout.AllocationSize), true);
            }
            if (next == 0) return;
            p += next;
        }
    }

    /// <summary>Path-based enumeration with FindFirstFileExW (last resort; allocated sizes are cluster-rounded).</summary>
    private int EnumerateByPath(Worker w, uint node, out string dirPath)
    {
        dirPath = PathNormalizer.ToExtended(PathBuilder.GetFullPath(_store, node));
        string pattern = dirPath.EndsWith('\\') ? dirPath + "*" : dirPath + "\\*";
        byte* fd = w.FindData.Pointer;
        nint fh;
        fixed (char* p = pattern)
            fh = DirInterop.FindFirstFileEx(p, DirInterop.FindExInfoBasic, fd, DirInterop.FindExSearchNameMatch, null, DirInterop.FindFirstExLargeFetch);
        if (fh == -1)
        {
            int err = Marshal.GetLastPInvokeError();
            return err == Win32Error.FileNotFound ? 0 : DirInterop.Win32ToNtStatus(err);
        }
        try
        {
            do
            {
                if (_ct.IsCancellationRequested) return ResultCancelled;
                char* name = (char*)(fd + DirInterop.FdFileName);
                int nameLen = new ReadOnlySpan<char>(name, 260).IndexOf('\0');
                if (nameLen < 0) nameLen = 260;
                if (DirInterop.IsDotOrDotDot(name, nameLen)) continue;
                uint attr = *(uint*)(fd + DirInterop.FdAttributes);
                uint tag = (attr & FileAttr.ReparsePoint) != 0 ? *(uint*)(fd + DirInterop.FdReserved0) : 0;
                long size = ((long)*(uint*)(fd + DirInterop.FdSizeHigh) << 32) | *(uint*)(fd + DirInterop.FdSizeLow);
                long mtime = Unsafe.ReadUnaligned<long>(fd + DirInterop.FdLastWriteTime);
                long alloc = (size + _cluster - 1) / _cluster * _cluster;
                AddEntry(w, 0, dirPath, name, nameLen, attr, tag, 0, mtime, size, alloc, false);
            } while (DirInterop.FindNextFile(fh, fd) != 0);
            int last = Marshal.GetLastPInvokeError();
            return last == DirInterop.ErrorNoMoreFiles ? 0 : DirInterop.Win32ToNtStatus(last);
        }
        finally
        {
            DirInterop.FindClose(fh);
        }
    }

    // ---- per-entry rules ---------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddEntry(Worker w, nint dirHandle, string? dirPath, char* name, int nameLen, uint attr, uint tag, ulong fileId,
        long mtime, long eof, long alloc, bool allocExact)
    {
        ref StagedEntry e = ref w.Batch.Add(new ReadOnlySpan<char>(name, nameLen));
        e.Attributes = attr;
        e.MTime = mtime;
        e.FileId = fileId;
        e.ReparseTag = tag;

        NodeFlags f = NodeFlags.None;
        if ((attr & FileAttr.ReparsePoint) != 0) f |= NodeFlags.Reparse;
        if ((attr & FileAttr.Compressed) != 0) f |= NodeFlags.Compressed;
        if ((attr & FileAttr.SparseFile) != 0) f |= NodeFlags.Sparse;
        if ((attr & FileAttr.Offline) != 0) f |= NodeFlags.Offline;
        if ((attr & (FileAttr.RecallOnDataAccess | FileAttr.RecallOnOpen)) != 0 || (tag != 0 && ReparseTag.IsCloud(tag)))
            f |= NodeFlags.CloudPlaceholder;
        if (tag == ReparseTag.Wof) f |= NodeFlags.Wof;

        if ((attr & FileAttr.Directory) != 0)
        {
            f |= NodeFlags.IsDir;
            if (tag == ReparseTag.MountPoint) w.MountIndices.Add(w.Batch.Count - 1);
        }
        else
        {
            e.Size = eof;
            e.Alloc = FixAllocation(dirHandle, dirPath, name, nameLen, eof, alloc, allocExact, ref f);
        }
        e.Flags = f;
    }

    private long FixAllocation(nint dirHandle, string? dirPath, char* name, int nameLen, long eof, long alloc, bool allocExact, ref NodeFlags f)
    {
        // NTFS stores small files inside the MFT record: the directory entry reports the 8-byte aligned value length.
        if (allocExact && _isNtfs && alloc > 0 && alloc < _cluster)
        {
            f |= NodeFlags.Resident;
            return 0;
        }
        // WOF (CompactOS) hides its reparse attribute and tag from directory listings (even with
        // SL_RETURN_ON_DISK_ENTRIES_ONLY) and the entry reports the empty sparse unnamed stream (AllocationSize 0).
        // On NTFS a plain file never has AllocationSize < EndOfFile, so such a file is a WOF suspect (or a stale entry).
        // A file that still shows a reparse attribute is not hidden WOF (dedup, ProjFS, HSM, file symlink, ...):
        // the suspect open below goes without FILE_OPEN_REPARSE_POINT, which would follow or invoke that reparse point.
        bool wofSuspect = allocExact && _isNtfs && alloc < eof &&
                          (f & (NodeFlags.Compressed | NodeFlags.Sparse | NodeFlags.Wof | NodeFlags.Reparse)) == 0;
        if (eof == 0 || !(NeedsCompressedSize(f, allocExact) || (wofSuspect && _compressedQuery != CompressedSizeQuery.Never))) return alloc;
        // Never open dehydrated cloud files / offline files: opening can recall data.
        if ((f & (NodeFlags.CloudPlaceholder | NodeFlags.Offline)) != 0) return alloc;

        Interlocked.Increment(ref _compressedQueries);
        bool wof = wofSuspect || (f & NodeFlags.Wof) != 0;
        long size;
        if (dirHandle != 0)
        {
            nint fh;
            int st;
            var us = UNICODE_STRING.FromSpan(name, nameLen);
            var oa = OBJECT_ATTRIBUTES.Create(dirHandle, &us);
            IO_STATUS_BLOCK iosb;
            // WOF: open without FILE_OPEN_REPARSE_POINT so the WOF filter attaches and answers with the compressed size.
            uint options = NtAccess.OptNonDirectoryFile | NtAccess.OptSynchronousIoNonAlert | NtAccess.OptOpenForBackupIntent |
                           (wof ? 0u : NtAccess.OptOpenReparsePoint);
            st = NtDll.NtOpenFile(out fh, NtAccess.ReadAttributes | NtAccess.Synchronize, &oa, &iosb, NtAccess.ShareAll, options);
            if (st < 0) return alloc;
            bool ok = FileQueries.TryGetCompressedSize(fh, out size);
            NtDll.NtClose(fh);
            if (!ok) return alloc;
        }
        else if (dirPath != null)
        {
            string full = string.Concat(dirPath.AsSpan().TrimEnd('\\'), "\\", new ReadOnlySpan<char>(name, nameLen));
            size = DirInterop.GetCompressedFileSize(full, -1);
            if (size < 0) return alloc;
        }
        else
        {
            return alloc;
        }
        if (wofSuspect && size < eof) f |= NodeFlags.Wof; // the filter answered with a compressed size
        return (size + _cluster - 1) / _cluster * _cluster;
    }

    /// <summary>
    /// Whether the real on-disk size must be queried. <see cref="CompressedSizeQuery.Auto"/> relies on the measured
    /// NTFS behavior (directory-entry AllocationSize already equals CompressedFileSize for LZNT1/sparse) only where
    /// it holds: NTFS entries with an AllocationSize. Other file systems and the path-based fallback (FindFirstFileExW
    /// reports no allocation at all) keep the full gate.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool NeedsCompressedSize(NodeFlags f, bool allocExact)
    {
        bool wof = (f & NodeFlags.Wof) != 0;
        bool gated = ((f & NodeFlags.Compressed) != 0 && _volCompression) || ((f & NodeFlags.Sparse) != 0 && _volSparse);
        return _compressedQuery switch
        {
            CompressedSizeQuery.Never => false,
            CompressedSizeQuery.WofOnly => wof,
            CompressedSizeQuery.Auto => wof || (gated && !(allocExact && _isNtfs)),
            _ => wof || gated,
        };
    }

    private void ReadMountTargets(Worker w, nint h, string? dirPath, uint node)
    {
        var batch = w.Batch;
        byte* rb = w.ReparseBuffer.Pointer;
        foreach (int index in w.MountIndices)
        {
            ref StagedEntry e = ref batch.Entries[index];
            ReadOnlySpan<char> name = batch.NameOf(e);
            string? target;
            bool isVolume;
            Interlocked.Increment(ref _mountReads);
            if (h != 0)
            {
                target = ReparseReader.ReadMountTargetRelative(h, name, rb, out isVolume);
            }
            else
            {
                dirPath ??= PathNormalizer.ToExtended(PathBuilder.GetFullPath(_store, node));
                target = ReparseReader.ReadMountTargetByPath(string.Concat(dirPath.AsSpan().TrimEnd('\\'), "\\", name), rb, out isVolume);
            }
            if (target == null) continue;
            if (isVolume) e.Flags |= NodeFlags.MountPoint;
            w.MountTargets.Add((index, target));
        }
    }

    public void Dispose()
    {
        nint root = Interlocked.Exchange(ref _rootHandle, 0);
        if (root != 0) _handles.Close(root);
        foreach (var w in _workers) w.Dispose();
        _handles.Dispose();
        _signal.Dispose();
    }

    /// <summary>Per-thread state: deque, query buffer, staging batch and name writer.</summary>
    private sealed class Worker : IDisposable
    {
        public readonly WorkStealingDeque Deque = new();
        public readonly AlignedBuffer Buffer = new(QueryBufferSize);
        public readonly AlignedBuffer FindData = new(DirInterop.Win32FindDataSize + 64, 64);
        public readonly DirectoryBatch Batch = new();
        public readonly NameStore.Writer Names;
        public readonly List<int> MountIndices = new();
        public readonly List<(int Index, string Target)> MountTargets = new();
        public uint[] Children = new uint[64];
        public nint ThreadHandle;
        public bool DirCompleted;
        private AlignedBuffer? _reparse;
        private uint _rng;

        public Worker(NameStore names, uint seed)
        {
            Names = new NameStore.Writer(names);
            _rng = seed == 0 ? 1u : seed;
        }

        public AlignedBuffer ReparseBuffer => _reparse ??= new AlignedBuffer(ReparseReader.MaxReparseBuffer);

        public uint NextRandom()
        {
            uint x = _rng;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _rng = x;
            return x;
        }

        public void Dispose()
        {
            Names.FlushStatistics();
            Buffer.Dispose();
            FindData.Dispose();
            Batch.Dispose();
            _reparse?.Dispose();
        }
    }
}
