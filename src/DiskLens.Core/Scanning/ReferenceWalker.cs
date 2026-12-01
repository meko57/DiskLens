using System.IO.Enumeration;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;

namespace DiskLens.Core.Scanning;

/// <summary>
/// Simple, single-threaded managed walker built on <see cref="FileSystemEnumerable{TResult}"/>.
/// It is the correctness oracle for tests and a last-resort engine. Logical sizes are exact; allocated
/// sizes are approximated (cluster rounding, or GetCompressedFileSize for compressed/sparse files);
/// every hard link is counted. Reparse-point directories are never followed.
/// </summary>
public sealed class ReferenceWalker : IScanEngine
{
    public string Name => "Reference";

    public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
    {
        reason = null;
        return Directory.Exists(request.RootPath);
    }

    public Task RunAsync(ScanSession session, CancellationToken ct)
    {
        var req = session.Request;
        var vol = session.Volume;
        var store = new NodeStore(req.RootPath, req.EffectiveNodeCapacity) { Volume = vol, CountHardLinksOnce = false, EngineName = Name };
        var rootInfo = new DirectoryInfo(req.RootPath);
        store.CreateRoot((uint)rootInfo.Attributes, rootInfo.LastWriteTimeUtc.ToFileTimeUtc());
        session.PublishStore(store);
        session.SetPhase(ScanPhase.Enumerating);

        long cluster = Math.Max(1, vol.ClusterSize);
        var names = new NameStore.Writer(store.Names);
        using var batch = new DirectoryBatch();
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };

        var stack = new Stack<(uint DirId, string Path)>();
        stack.Push((NodeStore.RootDir, req.RootPath));
        while (stack.Count > 0)
        {
            var (dirId, path) = stack.Pop();
            if (ct.IsCancellationRequested)
            {
                DirectoryPublisher.MarkSkipped(store, dirId);
                while (stack.Count > 0) DirectoryPublisher.MarkSkipped(store, stack.Pop().DirId);
                ct.ThrowIfCancellationRequested();
            }

            batch.Clear();
            try
            {
                var e = new FileSystemEnumerable<bool>(path, (ref FileSystemEntry entry) =>
                {
                    ref StagedEntry s = ref batch.Add(entry.FileName);
                    uint attr = (uint)entry.Attributes;
                    s.Attributes = attr;
                    s.MTime = entry.LastWriteTimeUtc.UtcDateTime.ToFileTimeUtc();
                    if (entry.IsDirectory)
                    {
                        s.Flags = NodeFlags.IsDir;
                        if ((attr & FileAttr.ReparsePoint) != 0) s.Flags |= NodeFlags.Reparse;
                    }
                    else
                    {
                        s.Size = entry.Length;
                        if ((attr & FileAttr.ReparsePoint) != 0) s.Flags |= NodeFlags.Reparse;
                        if ((attr & FileAttr.Compressed) != 0) s.Flags |= NodeFlags.Compressed;
                        if ((attr & FileAttr.SparseFile) != 0) s.Flags |= NodeFlags.Sparse;
                        if ((attr & (FileAttr.RecallOnDataAccess | FileAttr.Offline)) != 0)
                        {
                            s.Flags |= NodeFlags.CloudPlaceholder;
                            s.Alloc = 0;
                        }
                        else if ((attr & (FileAttr.Compressed | FileAttr.SparseFile)) != 0)
                        {
                            s.Alloc = -1; // resolved below (needs the full path)
                        }
                        else
                        {
                            s.Alloc = (s.Size + cluster - 1) / cluster * cluster;
                        }
                    }
                    return true;
                }, options);
                foreach (bool _ in e) { }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                if (dirId == NodeStore.RootDir) throw;
                session.ReportError(store.Dirs.Node[dirId], NtStatus.AccessDenied, ex.Message);
                DirectoryPublisher.MarkFailed(store, dirId, inaccessible: true);
                continue;
            }

            for (int i = 0; i < batch.Count; i++)
            {
                ref StagedEntry s = ref batch.Entries[i];
                if (s.Alloc == -1)
                {
                    string full = Path.Join(path, batch.NameOf(s));
                    uint lo = Kernel32.GetCompressedFileSize(PathNormalizer.ToExtended(full), out uint hi);
                    long comp = lo == 0xFFFFFFFF && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != 0 ? s.Size : ((long)hi << 32) | lo;
                    s.Alloc = (comp + cluster - 1) / cluster * cluster;
                }
            }

            var result = DirectoryPublisher.Publish(store, dirId, batch, names, dedupHardLinks: false);
            session.AddItems(batch.Count);
            if (result.SubdirCount == 0) continue;

            // Schedule sub-directories (in entry order) – reparse points are recorded but not followed.
            uint childDir = result.FirstChildDir;
            for (int i = 0; i < batch.Count; i++)
            {
                ref StagedEntry s = ref batch.Entries[i];
                if ((s.Flags & NodeFlags.IsDir) == 0) continue;
                uint cd = childDir++;
                if ((s.Flags & NodeFlags.Reparse) != 0)
                {
                    DirectoryPublisher.MarkSkipped(store, cd, NodeFlags.None);
                    continue;
                }
                stack.Push((cd, Path.Join(path, batch.NameOf(s))));
            }
        }
        return Task.CompletedTask;
    }
}
