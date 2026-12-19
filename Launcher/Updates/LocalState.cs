#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meowcrafting.Updates;

internal sealed class UpdaterState
{
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [JsonPropertyName("packId")]
    public string? PackId { get; set; }

    [JsonPropertyName("channel")]
    public string? Channel { get; set; }

    [JsonPropertyName("lastVersion")]
    public string? LastVersion { get; set; }

    [JsonPropertyName("lastSequence")]
    public long LastSequence { get; set; }

    [JsonPropertyName("lastManifestSha256")]
    public string? LastManifestSha256 { get; set; }

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("managedFiles")]
    public Dictionary<string, InstalledFileRecord> ManagedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static UpdaterState Load(string stateFilePath)
    {
        if (!File.Exists(stateFilePath))
        {
            return new UpdaterState();
        }

        FileSystemSafety.EnsureFileNotSymlink(stateFilePath);

        try
        {
            byte[] bytes = File.ReadAllBytes(stateFilePath);
            UpdaterState? loaded = JsonSerializer.Deserialize<UpdaterState>(bytes, ManifestJson.SerializerOptions);
            if (loaded == null || loaded.SchemaVersion != CurrentSchemaVersion)
            {
                return new UpdaterState();
            }

            // Re-wrap dictionary with case-insensitive comparer after deserialization.
            var normalized = new Dictionary<string, InstalledFileRecord>(SafePaths.PathComparer);
            if (loaded.ManagedFiles != null)
            {
                foreach (var kvp in loaded.ManagedFiles)
                {
                    if (kvp.Value == null)
                    {
                        continue;
                    }

                    try
                    {
                        string path = SafePaths.ValidateManifestRelativePath(kvp.Key);
                        string hash = Hashing.NormalizeSha256Hex(kvp.Value.Sha256);
                        normalized[path] = new InstalledFileRecord
                        {
                            Sha256 = hash,
                            Size = kvp.Value.Size
                        };
                    }
                    catch (InvalidDataException)
                    {
                        // Ignore invalid entries from corrupted/edited state so we never delete unsafe paths.
                    }
                }
            }

            loaded.ManagedFiles = normalized;
            return loaded;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Starting with an empty state is safe: nothing will be deleted as obsolete.
            return new UpdaterState();
        }
    }

    public void SaveAtomic(string stateFilePath)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(this, ManifestJson.SerializerOptions);
        FileSystemSafety.AtomicWriteAllBytes(stateFilePath, json);
    }
}

internal sealed class InstalledFileRecord
{
    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}
