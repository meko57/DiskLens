using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using DiskLens.Setup.Core;
using DiskLens.Setup.Core.Payload;

namespace DiskLens.Setup.Tests;

/// <summary>Reproducible packs (packaging-ux-4) and Authenticode-signed installers (packaging-ux-9).</summary>
public sealed class PackagingTests
{
    private static string RealStub => Path.Combine(AppContext.BaseDirectory, "DiskLensSetup.exe");

    [Fact]
    public void Payload_is_gnu_tar_with_fixed_metadata_and_no_pid_named_headers()
    {
        using var bed = new TestBed();
        string longName = "sub/" + new string('x', 120) + ".dll";
        string pkgPath = bed.Package("1.0.0", ("a.dll", "A"), (longName, "long"));
        byte[] tar = DecompressPayload(pkgPath);
        // .NET names every PAX extended header "PaxHeaders.<pid>": the bytes then differ from pack to pack.
        Assert.DoesNotContain("PaxHeaders", Encoding.ASCII.GetString(tar), StringComparison.Ordinal);
        using var reader = new TarReader(new MemoryStream(tar));
        int n = 0;
        TarEntry? e;
        while ((e = reader.GetNextEntry()) != null)
        {
            n++;
            Assert.IsType<GnuTarEntry>(e);
            Assert.Equal(TarEntryFormat.Gnu, e.Format);
            Assert.Equal(TarEntryType.RegularFile, e.EntryType);
            Assert.Equal(PayloadWriter.EntryTime, e.ModificationTime);
        }
        Assert.Equal(4, n); // manifest.json, DiskLens.exe, a.dll, the long name
        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        Assert.Contains(@"sub\" + new string('x', 120) + ".dll", pkg.ReadManifest().ByPath.Keys);
        string staging = bed.Temp.Sub("staging");
        pkg.Extract(staging);
        Assert.Equal("long", File.ReadAllText(Path.Combine(staging, "sub", new string('x', 120) + ".dll")));
    }

    [Fact]
    public void Packing_twice_in_separate_processes_gives_identical_bytes()
    {
        // The PID-dependence only shows across processes, so the real packer runs twice.
        string pack = Path.Combine(AppContext.BaseDirectory, "DiskLens.Pack.exe");
        Assert.True(File.Exists(pack), "DiskLens.Pack.exe should be next to the tests");
        using var t = new TempDir();
        string app = t.Sub("app");
        File.WriteAllText(Path.Combine(app, "DiskLens.exe"), "fake app");
        Directory.CreateDirectory(Path.Combine(app, "sub"));
        File.WriteAllText(Path.Combine(app, "sub", new string('y', 110) + ".dll"), new string('z', 5000));
        string[] outs = [Path.Combine(t.Path, "one", "DiskLensSetup.exe"), Path.Combine(t.Path, "two", "DiskLensSetup.exe")];
        foreach (string o in outs)
        {
            var psi = new ProcessStartInfo(pack) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in new[] { "--app", app, "--setup", RealStub, "--out", o, "--version", "1.0.0", "--quality", "5", "--window", "20" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            string stdout = p.StandardOutput.ReadToEnd(), stderr = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(120_000));
            Assert.True(p.ExitCode == 0, stdout + stderr);
        }
        Assert.Equal(File.ReadAllBytes(outs[0]), File.ReadAllBytes(outs[1]));
        Assert.Equal(File.ReadAllText(outs[0] + ".sha256"), File.ReadAllText(outs[1] + ".sha256"));
    }

    [Fact]
    public void Signed_installer_is_still_recognized_and_installs()
    {
        // signtool appends the certificate table (8-byte aligned) after our trailer; the trailer was only looked for
        // in the last 64 bytes, so every signed copy turned into "no setup data" (exit 4).
        byte[] stub = File.ReadAllBytes(RealStub);
        bool sawPadding = false, sawAligned = false;
        for (int attempt = 0; attempt < 40 && !(sawPadding && sawAligned); attempt++)
        {
            using var bed = new TestBed();
            string app = bed.Temp.Sub("app");
            File.WriteAllText(Path.Combine(app, "DiskLens.exe"), "exe" + new string('!', attempt));
            File.WriteAllText(Path.Combine(app, "a.dll"), "library");
            string pkgPath = Path.Combine(bed.Temp.Path, "DiskLensSetup.exe");
            var manifest = PayloadWriter.CreateManifest(app, "1.0.0");
            using (var s = new MemoryStream(stub)) PackageBuilder.Assemble(pkgPath, s, o => PayloadWriter.Write(o, manifest, app, 5, 20));
            int pad = FakeSign(pkgPath);
            if (pad == 0) { if (sawAligned) continue; sawAligned = true; }
            else { if (sawPadding) continue; sawPadding = true; }

            Assert.True(SetupPackage.HasOverlay(pkgPath));
            Assert.True(SetupPackage.HasSignature(pkgPath));
            using (var pkg = SetupPackage.TryOpen(pkgPath, out string? corrupt))
            {
                Assert.Null(corrupt);
                Assert.NotNull(pkg);
                Assert.True(pkg.IsSigned);
                Assert.Equal(stub.Length, pkg.StubLength);
                pkg.VerifyHash();
                // Uninstall.exe = the stub with the security directory and checksum signing set cleared again.
                using var ms = new MemoryStream();
                pkg.CopyStubTo(ms);
                Assert.Equal(ClearSigningFields(stub), ms.ToArray());
            }
            bed.Install(pkgPath);
            Assert.Equal(ClearSigningFields(stub), File.ReadAllBytes(Path.Combine(bed.InstallDir, SetupConstants.UninstallExeName)));
            Assert.False(SetupPackage.HasSignature(Path.Combine(bed.InstallDir, SetupConstants.UninstallExeName)));
        }
        Assert.True(sawPadding && sawAligned, "both padded and aligned signatures were exercised");
    }

    [Fact]
    public void Packer_refuses_a_signed_stub()
    {
        using var t = new TempDir();
        string stub = Path.Combine(t.Path, "DiskLensSetup.exe");
        File.Copy(RealStub, stub);
        FakeSign(stub);
        string app = t.Sub("app");
        File.WriteAllText(Path.Combine(app, "DiskLens.exe"), "fake app");
        var ex = Assert.Throws<InvalidDataException>(() =>
            Pack.Program.Run(Pack.PackOptions.Parse(["--app", app, "--setup", stub, "--out", Path.Combine(t.Path, "out.exe"), "--version", "1.0.0", "--quality", "1", "--window", "16"]), TextWriter.Null));
        Assert.Contains("code-signed", ex.Message, StringComparison.Ordinal);
    }

    private static byte[] DecompressPayload(string pkgPath)
    {
        byte[] file = File.ReadAllBytes(pkgPath);
        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        using var brotli = new BrotliStream(new MemoryStream(file, (int)pkg.Trailer.PayloadOffset, (int)pkg.Trailer.PayloadLength), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        brotli.CopyTo(ms);
        return ms.ToArray();
    }

    private static (int Security, int CheckSum) HeaderOffsets(byte[] pe)
    {
        int peOffset = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(0x3C));
        int opt = peOffset + 24;
        Assert.Equal(0x20B, BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(opt))); // PE32+
        return (opt + 112 + 4 * 8, opt + 64);
    }

    private static byte[] ClearSigningFields(byte[] stub)
    {
        byte[] copy = (byte[])stub.Clone();
        var (sec, sum) = HeaderOffsets(copy);
        copy.AsSpan(sec, 8).Clear();
        copy.AsSpan(sum, 4).Clear();
        return copy;
    }

    /// <summary>What signtool does to the file layout: zero padding to 8 bytes, a WIN_CERTIFICATE, header patched. Returns the padding.</summary>
    private static int FakeSign(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        int pad = (8 - file.Length % 8) % 8;
        byte[] cert = new byte[8 + 1200];
        BinaryPrimitives.WriteUInt32LittleEndian(cert, (uint)cert.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(cert.AsSpan(4), 0x0200); // WIN_CERT_REVISION_2_0
        BinaryPrimitives.WriteUInt16LittleEndian(cert.AsSpan(6), 0x0002); // WIN_CERT_TYPE_PKCS_SIGNED_DATA
        new Random(7).NextBytes(cert.AsSpan(8));
        var (sec, sum) = HeaderOffsets(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(sec), (uint)(file.Length + pad));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(sec + 4), (uint)cert.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(sum), 0x00ABCDEF);
        File.WriteAllBytes(path, [.. file, .. new byte[pad], .. cert]);
        return pad;
    }
}
