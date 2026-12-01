using System.Formats.Tar;
using System.Security.Cryptography;

namespace DiskLens.Setup.Core.Payload;

/// <summary>
/// Writes the payload: a Brotli-compressed tar whose first entry is <c>manifest.json</c>, followed by the files in
/// manifest order (regular-file entries only).
/// The tar uses the GNU format with fixed metadata, so packing the same folder twice gives the same bytes (and the
/// same installer SHA-256). Not PAX: .NET names every PAX extended header "PaxHeaders.&lt;process id&gt;".
/// </summary>
public static class PayloadWriter
{
    /// <summary>Fixed entry time (modification, access and change time) of every tar entry.</summary>
    public static readonly DateTimeOffset EntryTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public const TarEntryFormat Format = TarEntryFormat.Gnu;

    /// <summary>Builds the manifest of <paramref name="sourceDir"/> (recursive, ordinal order, '/' separators).</summary>
    public static PayloadManifest CreateManifest(string sourceDir, string version)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDir));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var files = new List<string>();
        Collect(root, root, files);
        files.Sort(StringComparer.Ordinal);
        var manifest = new PayloadManifest { Product = SetupConstants.ProductName, Version = version };
        foreach (string rel in files)
        {
            string full = Path.Combine(root, rel.Replace('/', '\\'));
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            byte[] hash = SHA256.HashData(fs);
            manifest.Files.Add(new PayloadFile { Path = rel, Size = fs.Length, Sha256 = Convert.ToHexStringLower(hash) });
            manifest.TotalSize += fs.Length;
        }
        manifest.Validate(); // the packer must never produce a payload the installer rejects
        return manifest;
    }

    private static void Collect(string root, string dir, List<string> files)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Reparse points are not allowed in the payload: " + entry.FullName);
            if (entry is DirectoryInfo d) Collect(root, d.FullName, files);
            else files.Add(Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'));
        }
    }

    /// <summary>Writes the compressed payload for <paramref name="manifest"/> into <paramref name="output"/> (left open).</summary>
    public static void Write(Stream output, PayloadManifest manifest, string sourceDir, int quality, int window, Action<long, long>? progress = null)
    {
        string root = Path.GetFullPath(sourceDir);
        using var brotli = new BrotliEncoderStream(output, quality, window);
        using (var tar = new TarWriter(brotli, Format, leaveOpen: true))
        {
            using (var ms = new MemoryStream(manifest.ToJsonBytes(), writable: false))
                tar.WriteEntry(NewEntry(SetupConstants.PayloadManifestName, ms));
            long done = 0;
            foreach (var f in manifest.Files)
            {
                using var fs = new FileStream(Path.Combine(root, f.Path.Replace('/', '\\')), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                if (fs.Length != f.Size) throw new IOException("File changed while packing: " + f.Path);
                tar.WriteEntry(NewEntry(f.Path, fs));
                done += f.Size;
                progress?.Invoke(done, manifest.TotalSize);
            }
        }
        brotli.Finish();
    }

    /// <summary>A regular-file GNU entry with fixed metadata (names longer than 100 characters use a GNU long-name entry).</summary>
    public static GnuTarEntry NewEntry(string name, Stream data) => new(TarEntryType.RegularFile, name)
    {
        DataStream = data,
        ModificationTime = EntryTime,
        AccessTime = EntryTime,
        ChangeTime = EntryTime,
        Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
    };
}

/// <summary>Assembles <c>[stub exe][payload][trailer]</c> files.</summary>
public static class PackageBuilder
{
    public sealed record PackageInfo(long StubLength, long PayloadLength, byte[] Sha256, long FileLength);

    /// <summary>
    /// Writes <paramref name="outFile"/> = stub bytes + whatever <paramref name="writePayload"/> writes + trailer.
    /// The file is written to a temp name first and moved into place.
    /// </summary>
    public static PackageInfo Assemble(string outFile, Stream stub, Action<Stream> writePayload)
    {
        string tmp = outFile + ".tmp";
        PackageInfo info;
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                stub.CopyTo(fs);
                long offset = fs.Position;
                if (offset == 0) throw new InvalidDataException("The setup stub is empty.");
                using (var hs = new HashingWriteStream(fs))
                {
                    writePayload(hs);
                    hs.Flush();
                    long length = hs.BytesWritten;
                    if (length == 0) throw new InvalidDataException("The payload is empty.");
                    byte[] hash = hs.GetHash();
                    fs.Write(new PayloadTrailer(offset, length, hash, PayloadTrailer.CurrentVersion).ToArray());
                    info = new PackageInfo(offset, length, hash, fs.Position);
                }
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, outFile, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return info;
    }

    /// <summary>Packs <paramref name="appDir"/> behind <paramref name="stubFile"/>.</summary>
    public static (PayloadManifest Manifest, PackageInfo Info) Build(string stubFile, string appDir, string outFile, string version,
        int quality, int window, Action<long, long>? progress = null)
    {
        var manifest = PayloadWriter.CreateManifest(appDir, version);
        using var stub = new FileStream(stubFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        var info = Assemble(outFile, stub, s => PayloadWriter.Write(s, manifest, appDir, quality, window, progress));
        return (manifest, info);
    }
}
