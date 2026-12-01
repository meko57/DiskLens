using System.Text.Json.Serialization;
using DiskLens.Setup.Core.Engine;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Registry;

namespace DiskLens.Setup.Core;

/// <summary>Source-generated JSON metadata (reflection-free: required for the trimmed setup).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, ReadCommentHandling = System.Text.Json.JsonCommentHandling.Disallow)]
[JsonSerializable(typeof(PayloadManifest))]
[JsonSerializable(typeof(InstallManifest))]
[JsonSerializable(typeof(FileRegistryDocument))]
internal sealed partial class SetupJsonContext : JsonSerializerContext
{
}

/// <summary>JSON input helpers.</summary>
internal static class JsonInput
{
    /// <summary>Drops a leading UTF-8 BOM (Notepad and Windows PowerShell write one; System.Text.Json rejects it).</summary>
    public static ReadOnlySpan<byte> SkipBom(ReadOnlySpan<byte> json) =>
        json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? json[3..] : json;
}
