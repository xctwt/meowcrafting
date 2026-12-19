#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meowcrafting.Updates;

internal static class ManifestPolicies
{
    public const string Managed = "managed";
    public const string Seed = "seed";

    public static bool IsValid(string? policy)
    {
        return string.Equals(policy, Managed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(policy, Seed, StringComparison.OrdinalIgnoreCase);
    }

    public static string Normalize(string? policy)
    {
        if (string.IsNullOrEmpty(policy))
        {
            return Managed;
        }

        if (string.Equals(policy, Managed, StringComparison.OrdinalIgnoreCase))
        {
            return Managed;
        }

        if (string.Equals(policy, Seed, StringComparison.OrdinalIgnoreCase))
        {
            return Seed;
        }

        throw new System.IO.InvalidDataException($"Unknown file policy '{policy}'.");
    }
}

internal static class ManifestJson
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false
    };

    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false
    };
}

internal sealed class ManifestEnvelope
{
    public const int CurrentSchemaVersion = 1;
    public const string ExpectedAlgorithm = "ECDSA-P256-SHA256";

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("algorithm")]
    public string Algorithm { get; set; } = string.Empty;

    [JsonPropertyName("keyId")]
    public string? KeyId { get; set; }

    /// <summary>
    /// Base64-encoded exact UTF-8 JSON bytes of <see cref="PackManifest"/>.
    /// Signing covers the exact decoded bytes with domain separation, eliminating JSON canonicalization bugs.
    /// </summary>
    [JsonPropertyName("payload")]
    public string Payload { get; set; } = string.Empty;

    /// <summary>
    /// Base64-encoded IEEE P1363 ECDSA P-256 SHA-256 signature (64 bytes).
    /// </summary>
    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

internal sealed class PackManifest
{
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("packId")]
    public string PackId { get; set; } = string.Empty;

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("sequence")]
    public long Sequence { get; set; }

    [JsonPropertyName("publishedAt")]
    public DateTimeOffset PublishedAt { get; set; }

    [JsonPropertyName("bundles")]
    public List<ManifestBundle>? Bundles { get; set; }

    [JsonPropertyName("files")]
    public List<ManifestFile> Files { get; set; } = new();

    /// <summary>
    /// Optional launcher self-update info. Covered by the manifest signature, so a launcher only
    /// replaces itself with a binary whose SHA-256 was signed with the pack key.
    /// </summary>
    [JsonPropertyName("launcher")]
    public LauncherRelease? Launcher { get; set; }
}

internal sealed class LauncherRelease
{
    /// <summary>Launcher version as MAJOR.MINOR.PATCH, compared with the running assembly's version.</summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("builds")]
    public List<LauncherBuild> Builds { get; set; } = new();
}

internal sealed class LauncherBuild
{
    /// <summary>.NET runtime identifier: win-x64, linux-x64 or osx-x64.</summary>
    [JsonPropertyName("rid")]
    public string Rid { get; set; } = string.Empty;

    /// <summary>Raw single-file launcher binary, relative to the manifest (e.g. "launcher-win-x64.exe").</summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

internal sealed class ManifestBundle
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}

internal sealed class ManifestFile
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("policy")]
    public string Policy { get; set; } = ManifestPolicies.Managed;

    [JsonPropertyName("bundle")]
    public string? Bundle { get; set; }
}
