using System.Formats.Tar;
using System.Text;
using DiskLens.Setup.Core;
using DiskLens.Setup.Core.Payload;

namespace DiskLens.Setup.Tests;

public sealed class PayloadTests
{
    private static readonly byte[] Exe = Encoding.UTF8.GetBytes("fake DiskLens.exe");
    private static readonly byte[] Dll = Encoding.UTF8.GetBytes("fake library");

    [Fact]
    public void Round_trip_extracts_every_file_and_the_stub()
    {
        using var bed = new TestBed();
        string pkgPath = bed.Package("1.2.3", ("a.dll", "AAA"), ("sub/dir/b.dat", "BBBB"), ("Ünicode ç.txt", "türkçe"));
        using var pkg = SetupPackage.TryOpen(pkgPath, out string? corrupt);
        Assert.Null(corrupt);
        Assert.NotNull(pkg);
        Assert.Equal(Packages.Stub.Length, pkg.StubLength);
        pkg.VerifyHash();
        var manifest = pkg.ReadManifest();
        Assert.Equal("1.2.3", manifest.Version);
        Assert.Equal(4, manifest.FileCount);

        string staging = bed.Temp.Sub("staging");
        var extracted = pkg.Extract(staging);
        Assert.Equal(4, extracted.FileCount);
        Assert.Equal("AAA", File.ReadAllText(Path.Combine(staging, "a.dll")));
        Assert.Equal("BBBB", File.ReadAllText(Path.Combine(staging, "sub", "dir", "b.dat")));
        Assert.Equal("türkçe", File.ReadAllText(Path.Combine(staging, "Ünicode ç.txt")));

        using var ms = new MemoryStream();
        pkg.CopyStubTo(ms);
        Assert.Equal(Packages.Stub, ms.ToArray());
    }

    [Fact]
    public void File_without_overlay_is_not_a_package()
    {
        using var t = new TempDir();
        string f = Path.Combine(t.Path, "plain.exe");
        File.WriteAllBytes(f, Packages.Stub);
        Assert.Null(SetupPackage.TryOpen(f, out string? corrupt));
        Assert.Null(corrupt);
        Assert.False(SetupPackage.HasOverlay(f));
    }

    [Fact]
    public void Flipped_payload_byte_is_rejected_before_extraction()
    {
        using var bed = new TestBed();
        string pkgPath = bed.Package("1.0.0", ("a.dll", new string('x', 5000)));
        byte[] bytes = File.ReadAllBytes(pkgPath);
        int middle = Packages.Stub.Length + (bytes.Length - Packages.Stub.Length - PayloadTrailer.Size) / 2;
        bytes[middle] ^= 0x5A;
        File.WriteAllBytes(pkgPath, bytes);

        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        string staging = bed.Temp.Sub("staging");
        var ex = Assert.Throws<SetupException>(() => pkg.Extract(staging));
        Assert.Equal(SetupExitCode.CorruptPayload, ex.Code);
        Assert.Contains("SHA-256 mismatch", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging)); // nothing was written
        Assert.Throws<SetupException>(() => pkg.VerifyHash());
    }

    [Fact]
    public void Truncated_file_loses_its_trailer_and_is_not_treated_as_a_package()
    {
        using var bed = new TestBed();
        string pkgPath = bed.Package("1.0.0");
        byte[] bytes = File.ReadAllBytes(pkgPath);
        File.WriteAllBytes(pkgPath, bytes[..^100]);
        Assert.Null(SetupPackage.TryOpen(pkgPath, out string? corrupt));
        Assert.Null(corrupt); // → the program reports "no setup data" (exit 4), see SetupApp
    }

    [Fact]
    public void Bytes_removed_in_the_middle_make_the_trailer_inconsistent()
    {
        using var bed = new TestBed();
        string pkgPath = bed.Package("1.0.0", ("a.dll", "AAAA"));
        byte[] bytes = File.ReadAllBytes(pkgPath);
        int cut = Packages.Stub.Length + 10;
        File.WriteAllBytes(pkgPath, [.. bytes[..cut], .. bytes[(cut + 7)..]]);
        Assert.Null(SetupPackage.TryOpen(pkgPath, out string? corrupt));
        Assert.Contains("offsets", corrupt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(56, "version")]   // format version
    [InlineData(60, "reserved")]  // reserved field
    [InlineData(8, "offsets")]    // payload offset
    [InlineData(16, "offsets")]   // payload length
    public void Bad_trailer_fields_are_rejected(int fieldOffset, string expected)
    {
        using var bed = new TestBed();
        string pkgPath = bed.Package("1.0.0");
        byte[] bytes = File.ReadAllBytes(pkgPath);
        bytes[bytes.Length - PayloadTrailer.Size + fieldOffset] ^= 0x01;
        File.WriteAllBytes(pkgPath, bytes);
        Assert.Null(SetupPackage.TryOpen(pkgPath, out string? corrupt));
        Assert.Contains(expected, corrupt, StringComparison.Ordinal);
    }

    [Fact]
    public void Corrupted_stored_hash_is_rejected()
    {
        using var bed = new TestBed();
        string pkgPath = bed.Package("1.0.0");
        byte[] bytes = File.ReadAllBytes(pkgPath);
        bytes[bytes.Length - PayloadTrailer.Size + 24] ^= 0xFF; // first SHA-256 byte
        File.WriteAllBytes(pkgPath, bytes);
        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        Assert.Equal(SetupExitCode.CorruptPayload, Assert.Throws<SetupException>(() => pkg.VerifyHash()).Code);
    }

    public static TheoryData<string, string> MaliciousNames => new()
    {
        { "../evil.txt", "relative segment" },
        { "a/../../evil.txt", "relative segment" },
        { "/evil.txt", "rooted" },
        { "\\evil.txt", "rooted" },
        { "C:/evil.txt", "':'" },
        { "C:evil.txt", "':'" },
        { "\\\\server\\share\\evil.txt", "rooted" },
        { "//server/share/evil.txt", "rooted" },
        { "DiskLens.exe:evil", "':'" },
        { "CON", "device" },
        { "nul.txt", "device" },
        { "sub/COM1.dll", "device" },
        { "LPT\u00B9", "device" },
        { "evil.", "trailing dot or space" },
        { "evil ", "trailing dot or space" },
        { "a//b", "empty path segment" },
        { "a/./b", "relative segment" },
        { "a?b", "invalid character" },
    };

    [Theory]
    [MemberData(nameof(MaliciousNames))]
    public void Malicious_tar_entry_names_are_rejected(string name, string reason)
    {
        using var t = new TempDir();
        string pkgPath = Packages.Raw(Path.Combine(t.Path, "bad.exe"), tar =>
        {
            Packages.AddManifest(tar, Packages.Manifest(Packages.Entry("DiskLens.exe", Exe)));
            Packages.Add(tar, "DiskLens.exe", Exe);
            Packages.Add(tar, name, Dll);
        });
        string staging = Path.Combine(t.Path, "s", "staging");
        Directory.CreateDirectory(staging);
        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        var ex = Assert.Throws<SetupException>(() => pkg.Extract(staging));
        Assert.Equal(SetupExitCode.CorruptPayload, ex.Code);
        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(t.Path, "s", "evil.txt")));
        Assert.False(File.Exists(Path.Combine(t.Path, "evil.txt")));
        Assert.Equal(["bad.exe", "s"], Directory.EnumerateFileSystemEntries(t.Path).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [MemberData(nameof(MaliciousNames))]
    public void Malicious_manifest_paths_are_rejected(string name, string reason)
    {
        using var t = new TempDir();
        string pkgPath = Packages.Raw(Path.Combine(t.Path, "bad.exe"), tar =>
        {
            Packages.AddManifest(tar, Packages.Manifest(Packages.Entry("DiskLens.exe", Exe), Packages.Entry(name, Dll)));
            Packages.Add(tar, "DiskLens.exe", Exe);
        });
        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        var ex = Assert.Throws<SetupException>(() => pkg.ReadManifest());
        Assert.Equal(SetupExitCode.CorruptPayload, ex.Code);
        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> BadEntryKinds => new() { "symlink", "hardlink", "directory", "fifo", "global" };

    [Theory]
    [MemberData(nameof(BadEntryKinds))]
    public void Non_regular_tar_entries_are_rejected(string kind)
    {
        using var t = new TempDir();
        string pkgPath = Packages.Raw(Path.Combine(t.Path, "bad.exe"), tar =>
        {
            Packages.AddManifest(tar, Packages.Manifest(Packages.Entry("DiskLens.exe", Exe)));
            TarEntry entry = kind switch
            {
                "symlink" => new PaxTarEntry(TarEntryType.SymbolicLink, "DiskLens.exe") { LinkName = @"C:\Windows\System32\cmd.exe" },
                "hardlink" => new PaxTarEntry(TarEntryType.HardLink, "DiskLens.exe") { LinkName = "other" },
                "directory" => new PaxTarEntry(TarEntryType.Directory, "sub"),
                "fifo" => new PaxTarEntry(TarEntryType.Fifo, "pipe"),
                _ => new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["path"] = "../evil" }),
            };
            tar.WriteEntry(entry);
            Packages.Add(tar, "DiskLens.exe", Exe);
        });
        string staging = Path.Combine(t.Path, "staging");
        Directory.CreateDirectory(staging);
        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        var ex = Assert.Throws<SetupException>(() => pkg.Extract(staging));
        Assert.Equal(SetupExitCode.CorruptPayload, ex.Code);
        Assert.Contains("only regular files", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
    }

    [Fact]
    public void Unlisted_entry_is_rejected()
    {
        var ex = ExtractRaw(Packages.Manifest(Packages.Entry("DiskLens.exe", Exe)), tar =>
        {
            Packages.Add(tar, "DiskLens.exe", Exe);
            Packages.Add(tar, "extra.dll", Dll);
        });
        Assert.Contains("not listed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Size_mismatch_is_rejected()
    {
        var m = Packages.Manifest(Packages.Entry("DiskLens.exe", Exe));
        m.Files[0].Size += 1;
        m.TotalSize += 1;
        var ex = ExtractRaw(m, tar => Packages.Add(tar, "DiskLens.exe", Exe));
        Assert.Contains("does not match the manifest", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Hash_mismatch_is_rejected_and_the_partial_file_removed()
    {
        byte[] other = (byte[])Exe.Clone();
        other[0] ^= 1;
        using var t = new TempDir();
        string staging = t.Sub("staging");
        var ex = ExtractRaw(Packages.Manifest(Packages.Entry("DiskLens.exe", Exe)), tar => Packages.Add(tar, "DiskLens.exe", other), t, staging);
        Assert.Contains("SHA-256 or size mismatch", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(staging, "DiskLens.exe")));
    }

    [Theory]
    [InlineData("DiskLens.exe")]
    [InlineData("diskLENS.EXE")]
    [InlineData("DiskLens.exe/")]
    public void Duplicate_entry_is_rejected(string second)
    {
        var ex = ExtractRaw(Packages.Manifest(Packages.Entry("DiskLens.exe", Exe)), tar =>
        {
            Packages.Add(tar, "DiskLens.exe", Exe);
            Packages.Add(tar, second, Exe);
        });
        Assert.Equal(SetupExitCode.CorruptPayload, ex.Code);
    }

    [Fact]
    public void Missing_manifest_file_is_rejected()
    {
        var ex = ExtractRaw(Packages.Manifest(Packages.Entry("DiskLens.exe", Exe), Packages.Entry("a.dll", Dll)), tar => Packages.Add(tar, "DiskLens.exe", Exe));
        Assert.Contains("missing from the payload", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void First_entry_must_be_the_manifest()
    {
        var ex = ExtractRaw(null, tar => Packages.Add(tar, "DiskLens.exe", Exe));
        Assert.Contains("first entry", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("install-manifest.json")]
    [InlineData("Uninstall.exe")]
    [InlineData("manifest.json")]
    public void Reserved_names_cannot_be_shipped(string name)
    {
        var m = Packages.Manifest(Packages.Entry("DiskLens.exe", Exe), Packages.Entry(name, Dll));
        Assert.Contains("reserved", Assert.Throws<InvalidDataException>(() => m.Validate()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_rules()
    {
        Assert.Throws<InvalidDataException>(() => Packages.Manifest(Packages.Entry("a.dll", Dll)).Validate()); // no DiskLens.exe
        var fileAndDir = Packages.Manifest(Packages.Entry("DiskLens.exe", Exe), Packages.Entry("a", Dll), Packages.Entry("a/b", Dll));
        Assert.Contains("both a file and a directory", Assert.Throws<InvalidDataException>(() => fileAndDir.Validate()).Message, StringComparison.Ordinal);
        var wrongTotal = Packages.Manifest(Packages.Entry("DiskLens.exe", Exe));
        wrongTotal.TotalSize++;
        Assert.Throws<InvalidDataException>(() => wrongTotal.Validate());
        var badHash = Packages.Manifest(Packages.Entry("DiskLens.exe", Exe));
        badHash.Files[0].Sha256 = badHash.Files[0].Sha256.ToUpperInvariant();
        Assert.Throws<InvalidDataException>(() => badHash.Validate());
        var wrongProduct = Packages.Manifest(Packages.Entry("DiskLens.exe", Exe));
        wrongProduct.Product = "Other";
        Assert.Throws<InvalidDataException>(() => wrongProduct.Validate());
        Assert.Throws<InvalidDataException>(() => PayloadManifest.Parse("{ not json"u8));
    }

    private static SetupException ExtractRaw(PayloadManifest? manifest, Action<TarWriter> entries, TempDir? t = null, string? staging = null)
    {
        using var own = t == null ? new TempDir() : null;
        var dir = t ?? own!;
        string pkgPath = Packages.Raw(Path.Combine(dir.Path, "raw-" + Guid.NewGuid().ToString("N")[..6] + ".exe"), tar =>
        {
            if (manifest != null) Packages.AddManifest(tar, manifest);
            entries(tar);
        });
        staging ??= dir.Sub("staging-" + Guid.NewGuid().ToString("N")[..6]);
        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        var ex = Assert.Throws<SetupException>(() => pkg.Extract(staging));
        Assert.Equal(SetupExitCode.CorruptPayload, ex.Code);
        return ex;
    }
}

public sealed class PathRulesTests
{
    [Theory]
    [InlineData("DiskLens.exe", "DiskLens.exe")]
    [InlineData("sub/a.dll", "sub\\a.dll")]
    [InlineData("sub\\deeper/a.dll", "sub\\deeper\\a.dll")]
    [InlineData("conx.d/x", "conx.d\\x")] // "conx" is no device name ("con.d" is: CON plus an extension)
    [InlineData("CONSOLE.dll", "CONSOLE.dll")]
    [InlineData("a.b.c", "a.b.c")]
    public void Valid_paths_normalize(string raw, string expected)
    {
        Assert.True(PathRules.TryNormalize(raw, out string n, out string? err), err);
        Assert.Equal(expected, n);
    }

    [Theory]
    [MemberData(nameof(PayloadTests.MaliciousNames), MemberType = typeof(PayloadTests))]
    public void Invalid_paths_are_refused(string raw, string reason)
    {
        Assert.False(PathRules.TryNormalize(raw, out _, out string? err));
        Assert.Contains(reason, err, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\u0001b")]
    [InlineData("a|b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a/")]
    [InlineData("CONIN$")]
    [InlineData("aux .txt")]
    public void More_invalid_paths(string raw) => Assert.False(PathRules.TryNormalize(raw, out _, out _));

    [Fact]
    public void ResolveInside_refuses_escapes()
    {
        using var t = new TempDir();
        Assert.StartsWith(t.Path, PathRules.ResolveInside(t.Path, "a\\b"), StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidDataException>(() => PathRules.ResolveInside(t.Path, "..\\x"));
        Assert.Throws<InvalidDataException>(() => PathRules.ResolveInside(t.Path, @"C:\x"));
        Assert.Throws<InvalidDataException>(() => PathRules.ResolveInside(t.Path, "."));
    }
}
