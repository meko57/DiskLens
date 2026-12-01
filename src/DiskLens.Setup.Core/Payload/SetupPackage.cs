using System.Buffers;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Setup.Core.Payload;

/// <summary>
/// A setup executable opened for reading its payload overlay. The file stays open (write sharing denied) for the
/// lifetime of the object, so it cannot change between the hash check and the extraction.
/// </summary>
public sealed class SetupPackage : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly PeSignature? _signature;

    private SetupPackage(string path, SafeFileHandle handle, PayloadTrailer trailer, PeSignature? signature)
    {
        FilePath = path;
        _handle = handle;
        Trailer = trailer;
        _signature = signature;
    }

    public string FilePath { get; }
    public PayloadTrailer Trailer { get; }

    /// <summary>Length of the setup exe in front of the payload (= the size of Uninstall.exe).</summary>
    public long StubLength => Trailer.PayloadOffset;

    /// <summary>True when the file carries an Authenticode signature after the trailer.</summary>
    public bool IsSigned => _signature != null;

    /// <summary>
    /// Opens <paramref name="path"/>. Returns null with <paramref name="corruptReason"/> == null when the file has no
    /// overlay at all (the uninstaller, or a truncated copy); returns null with a reason when a trailer is present
    /// but inconsistent. An Authenticode-signed installer is accepted: signing appends the certificate table after
    /// the trailer (see <see cref="LocateTrailer"/>).
    /// </summary>
    public static SetupPackage? TryOpen(string path, out string? corruptReason)
    {
        corruptReason = null;
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Span<byte> t = stackalloc byte[PayloadTrailer.Size];
            if (!LocateTrailer(handle, t, out long end, out PeSignature? signature)) { handle.Dispose(); return null; }
            var trailer = PayloadTrailer.Parse(t, end, out string? error);
            if (trailer == null)
            {
                corruptReason = error;
                handle.Dispose();
                return null;
            }
            return new SetupPackage(path, handle, trailer.Value, signature);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>True when the file carries a trailer magic (cheap check used by the packer).</summary>
    public static bool HasOverlay(string path)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> t = stackalloc byte[PayloadTrailer.Size];
        return LocateTrailer(h, t, out _, out _);
    }

    /// <summary>True when <paramref name="path"/> is a PE file with an Authenticode certificate table.</summary>
    public static bool HasSignature(string path)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return PeSignature.TryRead(h, RandomAccess.GetLength(h)) != null;
    }

    /// <summary>
    /// Finds the trailer: at the end of the file, or, in a signed file, right in front of the certificate table that
    /// <c>signtool</c> appends at the end (8-byte aligned, after up to 7 zero padding bytes). The 8-byte magic plus
    /// the offset/length consistency check in <see cref="PayloadTrailer.Parse"/> pick the right padding.
    /// </summary>
    private static bool LocateTrailer(SafeFileHandle h, Span<byte> trailer, out long end, out PeSignature? signature)
    {
        long length = RandomAccess.GetLength(h);
        signature = null;
        end = length;
        if (ReadTrailerAt(h, length, trailer)) return true;
        if (PeSignature.TryRead(h, length) is not PeSignature sig || sig.CertOffset + sig.CertSize != length) return false;
        long? firstMagic = null;
        for (int pad = 0; pad < 8; pad++)
        {
            long e = sig.CertOffset - pad;
            if (!ReadTrailerAt(h, e, trailer)) continue;
            firstMagic ??= e;
            if (PayloadTrailer.Parse(trailer, e, out _) == null) continue;
            end = e;
            signature = sig;
            return true;
        }
        if (firstMagic is not long m) return false;
        ReadTrailerAt(h, m, trailer); // a trailer that is there but inconsistent: the caller reports it as corrupt
        end = m;
        signature = sig;
        return true;
    }

    private static bool ReadTrailerAt(SafeFileHandle h, long end, Span<byte> trailer) =>
        end >= PayloadTrailer.Size && RandomAccess.Read(h, trailer, end - PayloadTrailer.Size) == PayloadTrailer.Size && PayloadTrailer.HasMagic(trailer);

    /// <summary>Hashes the whole payload and compares it with the trailer. Throws CorruptPayload on mismatch.</summary>
    public void VerifyHash(CancellationToken ct = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long pos = Trailer.PayloadOffset, end = Trailer.PayloadOffset + Trailer.PayloadLength;
            while (pos < end)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(buf.Length, end - pos);
                int n = RandomAccess.Read(_handle, buf.AsSpan(0, want), pos);
                if (n <= 0) throw SetupException.Corrupt("payload truncated while hashing");
                hash.AppendData(buf, 0, n);
                pos += n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
        byte[] actual = hash.GetHashAndReset();
        if (!CryptographicOperations.FixedTimeEquals(actual, Trailer.Sha256))
            throw SetupException.Corrupt("payload SHA-256 mismatch (expected " + Convert.ToHexStringLower(Trailer.Sha256) + ", got " + Convert.ToHexStringLower(actual) + ")");
    }

    /// <summary>Reads and validates only the manifest (first tar entry).</summary>
    public ValidatedManifest ReadManifest()
    {
        try
        {
            using var brotli = new BrotliStream(OpenPayload(), CompressionMode.Decompress);
            using var tar = new TarReader(brotli);
            return ReadManifestEntry(tar);
        }
        catch (Exception ex) when (IsFormatError(ex))
        {
            throw SetupException.Corrupt("cannot read the payload manifest: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Copies the setup exe without its overlay (the uninstaller) to <paramref name="destination"/>. For a signed
    /// installer the PE header's security directory entry and checksum (which signtool set for the whole file and
    /// which point past the end of the stub) are cleared, so Uninstall.exe is a well-formed unsigned image.
    /// </summary>
    public void CopyStubTo(Stream destination)
    {
        long headerBytes = 0;
        if (_signature is PeSignature sig)
        {
            headerBytes = Math.Min(StubLength, 4096);
            var header = new byte[headerBytes];
            RandomAccess.Read(_handle, header, 0);
            foreach (var (offset, size) in new[] { (sig.SecurityEntryOffset, 8), (sig.CheckSumOffset, 4) })
                if (offset >= 0 && offset + size <= headerBytes) header.AsSpan((int)offset, size).Clear();
            destination.Write(header);
        }
        using var stub = new RegionStream(_handle, headerBytes, Trailer.PayloadOffset - headerBytes);
        stub.CopyTo(destination, 1 << 20);
    }

    /// <summary>
    /// Verifies the payload hash, then extracts every file into <paramref name="stagingDir"/> (which must exist and be
    /// empty apart from the staging marker), validating every entry against the manifest. With
    /// <paramref name="stagingDir"/> == null the data is only decompressed and hashed (packer self-check).
    /// </summary>
    public ValidatedManifest Extract(string? stagingDir, Action<long, long>? progress = null, Action<string>? afterFile = null, CancellationToken ct = default)
    {
        VerifyHash(ct);
        string? root = stagingDir == null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDir));
        try
        {
            using var brotli = new BrotliStream(OpenPayload(), CompressionMode.Decompress);
            using var tar = new TarReader(brotli);
            var manifest = ReadManifestEntry(tar);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            byte[] buf = ArrayPool<byte>.Shared.Rent(1 << 16);
            try
            {
                long done = 0;
                TarEntry? entry;
                while ((entry = tar.GetNextEntry(copyData: false)) != null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                        throw SetupException.Corrupt("entry '" + entry.Name + "' has type " + entry.EntryType + "; only regular files are allowed");
                    if (!PathRules.TryNormalize(entry.Name, out string rel, out string? err))
                        throw SetupException.Corrupt("entry '" + entry.Name + "': " + err);
                    if (!manifest.ByPath.TryGetValue(rel, out PayloadFile? expected))
                        throw SetupException.Corrupt("entry '" + rel + "' is not listed in the manifest");
                    if (!seen.Add(rel))
                        throw SetupException.Corrupt("duplicate entry '" + rel + "'");
                    if (entry.Length != expected.Size)
                        throw SetupException.Corrupt("entry '" + rel + "' size " + entry.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " does not match the manifest");

                    Stream? data = entry.DataStream;
                    string? dest = null;
                    Stream output = Stream.Null;
                    if (root != null)
                    {
                        dest = PathRules.ResolveInside(root, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                    }
                    byte[] hash;
                    long copied = 0;
                    using (output)
                    using (var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        if (data != null)
                        {
                            int n;
                            while ((n = data.Read(buf, 0, buf.Length)) > 0)
                            {
                                copied += n;
                                if (copied > expected.Size) throw SetupException.Corrupt("entry '" + rel + "' is longer than declared");
                                h.AppendData(buf, 0, n);
                                output.Write(buf, 0, n);
                                if ((copied & ((1 << 22) - 1)) < n) ct.ThrowIfCancellationRequested();
                            }
                        }
                        hash = h.GetHashAndReset();
                    }
                    if (copied != expected.Size || !string.Equals(Convert.ToHexStringLower(hash), expected.Sha256, StringComparison.Ordinal))
                    {
                        if (dest != null) TryDelete(dest);
                        throw SetupException.Corrupt("SHA-256 or size mismatch for '" + rel + "'");
                    }
                    afterFile?.Invoke(rel);
                    done += copied;
                    progress?.Invoke(done, manifest.TotalSize);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
            if (seen.Count != manifest.FileCount)
                throw SetupException.Corrupt((manifest.FileCount - seen.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) + " manifest file(s) missing from the payload");
            return manifest;
        }
        catch (Exception ex) when (IsFormatError(ex))
        {
            throw SetupException.Corrupt("invalid payload data: " + ex.Message, ex);
        }
    }

    private static ValidatedManifest ReadManifestEntry(TarReader tar)
    {
        var first = tar.GetNextEntry(copyData: false) ?? throw SetupException.Corrupt("payload is empty");
        if (first.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
            !string.Equals(first.Name, SetupConstants.PayloadManifestName, StringComparison.Ordinal))
            throw SetupException.Corrupt("first entry is not " + SetupConstants.PayloadManifestName);
        if (first.Length is <= 0 or > PayloadManifest.MaxManifestBytes) throw SetupException.Corrupt("manifest has an invalid size");
        var json = new byte[first.Length];
        first.DataStream!.ReadExactly(json);
        try { return PayloadManifest.Parse(json); }
        catch (InvalidDataException ex) { throw SetupException.Corrupt("manifest rejected: " + ex.Message, ex); }
    }

    private RegionStream OpenPayload() => new(_handle, Trailer.PayloadOffset, Trailer.PayloadLength);

    private static bool IsFormatError(Exception ex) =>
        ex is InvalidDataException or FormatException or EndOfStreamException or InvalidOperationException or ArgumentException or OverflowException;

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => _handle.Dispose();
}
