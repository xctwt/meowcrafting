#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meowcrafting.Updates;

namespace Meowcrafting.ReleaseTool;

internal sealed class PublishOptions
{
    public const long DefaultGitHubSmallFileThresholdBytes = 512L * 1024;
    public const long DefaultGitHubMaxBundleBytes = 128L * 1024 * 1024;

    public required string ZipPath { get; init; }
    public required string OutputDir { get; init; }
    public required string Version { get; init; }
    public required string KeyPath { get; init; }
    public string? OverlayDir { get; init; }
    public string? LauncherDir { get; init; }
    public string? LauncherVersion { get; init; }
    public string PackId { get; init; } = "meowcrafting-7";
    public string Channel { get; init; } = "stable";
    public long? Sequence { get; init; }
    public string? BaseUrl { get; init; }
    public string ManifestName { get; init; } = "manifest.json";
    public bool GitHub { get; init; }
    public long SmallFileThresholdBytes { get; init; } = DefaultGitHubSmallFileThresholdBytes;
    public long MaxBundleBytes { get; init; } = DefaultGitHubMaxBundleBytes;
    public bool StripTopLevel { get; init; }
    public bool DryRun { get; init; }
    public long MaxFileBytes { get; init; } = 512L * 1024 * 1024;
    public long MaxTotalBytes { get; init; } = 8L * 1024 * 1024 * 1024;
    public List<string> SeedPaths { get; init; } = new();
    public List<string> ExcludeRules { get; init; } = new();
}

internal sealed class VerifyOptions
{
    public required string ManifestPath { get; init; }
    public required string PublicKeyPath { get; init; }
    public bool CheckObjects { get; init; }
}

internal sealed class PublishResult
{
    public required string PackId { get; init; }
    public required string Channel { get; init; }
    public required string Version { get; init; }
    public required long Sequence { get; init; }
    public required string KeyId { get; init; }
    public required string ManifestPath { get; init; }
    public required int TotalFiles { get; init; }
    public required int ManagedFiles { get; init; }
    public required int SeedFiles { get; init; }
    public required int OverlayFilesApplied { get; init; }
    public required int SkippedProtectedFiles { get; init; }
    public required int SkippedExcludedFiles { get; init; }
    public required int ObjectsWritten { get; init; }
    public required int ObjectsReused { get; init; }
    public required long TotalContentBytes { get; init; }
    public required bool DryRun { get; init; }
    public bool GitHubMode { get; init; }
    public int BundlesCreated { get; init; }
    public int BundledUniqueObjects { get; init; }
    public int LargeAssets { get; init; }
    public string? LauncherVersion { get; init; }
    public int LauncherBuilds { get; init; }
    public IReadOnlyList<string> LauncherRids { get; init; } = Array.Empty<string>();
}

internal static class Publisher
{
    private static readonly (string Rid, string RelativeBinaryPath, string AssetName)[] LauncherTargets = new[]
    {
        ("win-x64", "win-x64/Meowcrafting.exe", "launcher-win-x64.exe"),
        ("linux-x64", "linux-x64/Meowcrafting", "launcher-linux-x64"),
        ("osx-x64", "osx-x64/Meowcrafting", "launcher-osx-x64")
    };

    private const int UnixSymlinkFileType = 0xA000;
    private const int UnixFileTypeMask = 0xF000;
    private const int CopyBufferSize = 81920;
    private static readonly DateTimeOffset DeterministicZipTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static PublishResult Publish(PublishOptions options, TextWriter stderr)
    {
        string zipFull = Path.GetFullPath(options.ZipPath);
        string outputFull = Path.GetFullPath(options.OutputDir);
        string keyFull = Path.GetFullPath(options.KeyPath);

        if (!File.Exists(zipFull))
        {
            throw new FileNotFoundException($"Modpack ZIP not found: '{zipFull}'.", zipFull);
        }

        if (!File.Exists(keyFull))
        {
            throw new FileNotFoundException($"Private key PEM not found: '{keyFull}'.", keyFull);
        }

        if (string.IsNullOrWhiteSpace(options.Version))
        {
            throw new ArgumentException("Version must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(options.PackId))
        {
            throw new ArgumentException("Pack ID must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(options.Channel))
        {
            throw new ArgumentException("Channel must not be empty.");
        }

        if (options.MaxFileBytes <= 0 || options.MaxTotalBytes <= 0)
        {
            throw new ArgumentException("Size limits must be positive.");
        }

        if (options.SmallFileThresholdBytes < 0)
        {
            throw new ArgumentException("Small file threshold must be non-negative.");
        }

        if (options.MaxBundleBytes <= 0 || options.MaxBundleBytes > ManifestCrypto.MaxBundleBytes)
        {
            throw new ArgumentException($"Max bundle size must be between 1 and {ManifestCrypto.MaxBundleBytes} bytes.");
        }

        ValidateManifestName(options.ManifestName);

        // Enforce private key stays outside public output directory.
        if (SafePaths.IsPathInsideDirectory(keyFull, outputFull))
        {
            throw new InvalidOperationException(
                $"Refusing to publish: private key '{keyFull}' is inside the public output directory '{outputFull}'. Keep private keys outside public output.");
        }

        FileSystemSafety.EnsureFileNotSymlink(keyFull);
        FileSystemSafety.EnsureFileNotSymlink(zipFull);

        string privateKeyPem = File.ReadAllText(keyFull, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(privateKeyPem))
        {
            throw new InvalidDataException($"Private key file '{keyFull}' is empty.");
        }

        if (!privateKeyPem.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Key file '{keyFull}' does not appear to contain a private key PEM.");
        }

        // Validate key is a valid ECDSA P-256 private key before processing the ZIP.
        string keyId;
        using (var ecdsa = ECDsa.Create())
        {
            ecdsa.ImportFromPem(privateKeyPem);
            ManifestCrypto.EnsureP256Curve(ecdsa);
            keyId = ManifestCrypto.ComputeKeyId(ecdsa);
        }

        byte[] privateKeyUtf8 = Encoding.UTF8.GetBytes(privateKeyPem.Trim());

        Uri? baseUri = null;
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            string normalizedBase = options.BaseUrl.EndsWith('/') ? options.BaseUrl : options.BaseUrl + "/";
            if (!Uri.TryCreate(normalizedBase, UriKind.Absolute, out baseUri)
                || !SafePaths.IsValidUriScheme(baseUri, allowFile: true))
            {
                throw new ArgumentException($"--base-url must be an absolute HTTPS or file:// URL (got '{options.BaseUrl}').");
            }
        }

        string? overlayFull = null;
        if (!string.IsNullOrWhiteSpace(options.OverlayDir))
        {
            overlayFull = Path.GetFullPath(options.OverlayDir);
            if (!Directory.Exists(overlayFull))
            {
                throw new DirectoryNotFoundException($"Overlay directory not found: '{overlayFull}'.");
            }

            FileSystemSafety.EnsureDirectoryNotSymlink(overlayFull);
        }

        bool hasLauncherDir = !string.IsNullOrWhiteSpace(options.LauncherDir);
        bool hasLauncherVersion = !string.IsNullOrWhiteSpace(options.LauncherVersion);
        if (hasLauncherDir != hasLauncherVersion)
        {
            throw new ArgumentException("--launcher-dir and --launcher-version must be provided together.");
        }

        string? launcherDirFull = null;
        string? launcherVersion = null;
        if (hasLauncherDir)
        {
            launcherVersion = options.LauncherVersion!.Trim();
            if (!ManifestCrypto.IsValidLauncherVersion(launcherVersion))
            {
                throw new ArgumentException($"--launcher-version must be MAJOR.MINOR.PATCH digits (got '{options.LauncherVersion}').");
            }

            launcherDirFull = Path.GetFullPath(options.LauncherDir!);
            if (!Directory.Exists(launcherDirFull))
            {
                throw new DirectoryNotFoundException($"Launcher directory not found: '{launcherDirFull}'.");
            }

            FileSystemSafety.EnsureDirectoryNotSymlink(launcherDirFull);
        }

        var extraSeedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawSeed in options.SeedPaths)
        {
            extraSeedPaths.Add(SafePaths.NormalizeAndValidateSourcePath(rawSeed));
        }

        List<string> excludeRules = NormalizeExcludeRules(options.ExcludeRules);

        if (!options.DryRun)
        {
            FileSystemSafety.EnsureDirectoryCreatedSafely(outputFull, string.Empty);
            if (!options.GitHub)
            {
                FileSystemSafety.EnsureDirectoryCreatedSafely(outputFull, "objects");
            }
        }

        string manifestPath = Path.Combine(outputFull, options.ManifestName);
        long sequence = options.Sequence ?? ComputeNextSequence(manifestPath);

        string stagingDir = Path.Combine(Path.GetTempPath(), $"meowcrafting-publish-{Guid.NewGuid():N}");
        if (!options.DryRun)
        {
            Directory.CreateDirectory(stagingDir);
        }

        try
        {
            var entriesByPath = new Dictionary<string, StagedEntry>(StringComparer.OrdinalIgnoreCase);
            var uniqueObjects = new Dictionary<string, StagedObject>(StringComparer.Ordinal);
            long totalReadBytes = 0;
            int skippedProtected = 0;
            int skippedExcluded = 0;
            int overlayApplied = 0;

            using (ZipArchive archive = ZipFile.OpenRead(zipFull))
            {
                string? stripPrefix = options.StripTopLevel ? DetectSingleTopLevelPrefix(archive) : null;
                if (options.StripTopLevel && stripPrefix == null)
                {
                    stderr.WriteLine("Warning: --strip-top-level was specified, but ZIP entries do not share a single top-level directory.");
                }

                var zipSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (IsZipDirectoryEntry(entry))
                    {
                        continue;
                    }

                    if (IsZipSymlink(entry))
                    {
                        throw new InvalidDataException($"Refusing ZIP symlink entry: '{entry.FullName}'.");
                    }

                    string rawName = entry.FullName.Replace('\\', '/');
                    while (rawName.StartsWith("./", StringComparison.Ordinal))
                    {
                        rawName = rawName.Substring(2);
                    }

                    if (stripPrefix != null && rawName.StartsWith(stripPrefix, StringComparison.Ordinal))
                    {
                        rawName = rawName.Substring(stripPrefix.Length);
                    }

                    if (rawName.Length == 0)
                    {
                        continue;
                    }

                    string relPath = SafePaths.NormalizeAndValidateSourcePath(rawName);

                    if (!zipSeen.Add(relPath))
                    {
                        throw new InvalidDataException($"Duplicate or case-colliding ZIP entry: '{relPath}'.");
                    }

                    if (SafePaths.IsProtectedUserDataPath(relPath))
                    {
                        stderr.WriteLine($"Skipping protected user-data path from ZIP: {relPath}");
                        skippedProtected++;
                        continue;
                    }

                    if (MatchesExclude(relPath, excludeRules))
                    {
                        skippedExcluded++;
                        continue;
                    }

                    if (IsLikelyPrivateKeyFileName(relPath))
                    {
                        stderr.WriteLine($"Warning: inspecting key-like filename from ZIP: {relPath}");
                    }

                    using Stream entryStream = entry.Open();
                    StagedObject obj = StageAndHashStream(
                        entryStream,
                        relPath,
                        options.MaxFileBytes,
                        options.MaxTotalBytes,
                        ref totalReadBytes,
                        privateKeyUtf8,
                        stagingDir,
                        options.DryRun,
                        uniqueObjects);

                    entriesByPath[relPath] = new StagedEntry(relPath, obj, fromOverlay: false);
                }
            }

            if (overlayFull != null)
            {
                List<(string FullPath, string RelPath)> overlayFiles = EnumerateOverlayFilesSafe(overlayFull);
                foreach ((string fileFull, string relPath) in overlayFiles)
                {
                    if (string.Equals(fileFull, keyFull, SafePaths.PathComparison))
                    {
                        throw new InvalidOperationException($"Refusing to include private key file '{keyFull}' from overlay.");
                    }

                    if (SafePaths.IsProtectedUserDataPath(relPath))
                    {
                        throw new InvalidDataException($"Overlay directory must not contain protected user-data path: '{relPath}'.");
                    }

                    if (MatchesExclude(relPath, excludeRules))
                    {
                        skippedExcluded++;
                        continue;
                    }

                    using var fs = new FileStream(fileFull, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize);
                    StagedObject obj = StageAndHashStream(
                        fs,
                        relPath,
                        options.MaxFileBytes,
                        options.MaxTotalBytes,
                        ref totalReadBytes,
                        privateKeyUtf8,
                        stagingDir,
                        options.DryRun,
                        uniqueObjects);

                    entriesByPath[relPath] = new StagedEntry(relPath, obj, fromOverlay: true);
                    overlayApplied++;
                }
            }

            // Build sorted manifest entries.
            var sortedEntries = entriesByPath.Values
                .OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            SafePaths.ValidateNoPathCollisions(sortedEntries.Select(e => e.RelativePath).ToList());

            List<ManifestBundle>? manifestBundles = null;
            var bundleIdBySha = new Dictionary<string, string>(StringComparer.Ordinal);
            var urlBySha = new Dictionary<string, string>(StringComparer.Ordinal);
            var stagedBundles = new List<StagedBundle>();
            var flatLargeObjects = new List<StagedObject>();
            int bundledUniqueObjects = 0;

            if (options.GitHub)
            {
                var orderedObjects = uniqueObjects.Values
                    .OrderBy(o => o.Sha256, StringComparer.Ordinal)
                    .ToList();

                var smallObjects = new List<StagedObject>();
                foreach (StagedObject obj in orderedObjects)
                {
                    if (obj.Size < options.SmallFileThresholdBytes && obj.Size <= options.MaxBundleBytes)
                    {
                        smallObjects.Add(obj);
                    }
                    else
                    {
                        flatLargeObjects.Add(obj);
                    }
                }

                List<List<StagedObject>> initialGroups = GroupSmallObjects(smallObjects, options.MaxBundleBytes);

                if (options.DryRun)
                {
                    int groupCount = initialGroups.Count;
                    for (int i = 0; i < groupCount; i++)
                    {
                        string bundleId = groupCount == 1 ? "small-files" : $"small-files-{i + 1:D3}";
                        string assetName = $"{bundleId}.zip";
                        EnsureNotManifestCollision(assetName, options.ManifestName);
                        string bundleUrl = baseUri != null ? new Uri(baseUri, assetName).AbsoluteUri : assetName;

                        manifestBundles ??= new List<ManifestBundle>();
                        manifestBundles.Add(new ManifestBundle
                        {
                            Id = bundleId,
                            // Placeholder hash/size for dry-run validation only; never written to disk.
                            Sha256 = new string('0', Hashing.Sha256HexLength),
                            Size = Math.Max(1, initialGroups[i].Sum(o => o.Size)),
                            Url = bundleUrl
                        });

                        foreach (StagedObject obj in initialGroups[i])
                        {
                            bundleIdBySha[obj.Sha256] = bundleId;
                            urlBySha[obj.Sha256] = bundleUrl;
                            bundledUniqueObjects++;
                        }
                    }
                }
                else
                {
                    var builtBundles = new List<(string TempPath, string Sha256, long Size, List<StagedObject> Objects)>();
                    foreach (List<StagedObject> group in initialGroups)
                    {
                        BuildCappedBundles(
                            group,
                            options.MaxBundleBytes,
                            stagingDir,
                            builtBundles,
                            flatLargeObjects);
                    }

                    int bundleCount = builtBundles.Count;
                    for (int i = 0; i < bundleCount; i++)
                    {
                        (string tempPath, string sha256, long size, List<StagedObject> objects) = builtBundles[i];
                        string bundleId = bundleCount == 1 ? "small-files" : $"small-files-{i + 1:D3}";
                        string assetName = $"{bundleId}.zip";
                        EnsureNotManifestCollision(assetName, options.ManifestName);
                        string bundleUrl = baseUri != null ? new Uri(baseUri, assetName).AbsoluteUri : assetName;

                        stagedBundles.Add(new StagedBundle(bundleId, assetName, sha256, size, tempPath));

                        manifestBundles ??= new List<ManifestBundle>();
                        manifestBundles.Add(new ManifestBundle
                        {
                            Id = bundleId,
                            Sha256 = sha256,
                            Size = size,
                            Url = bundleUrl
                        });

                        foreach (StagedObject obj in objects)
                        {
                            bundleIdBySha[obj.Sha256] = bundleId;
                            urlBySha[obj.Sha256] = bundleUrl;
                            bundledUniqueObjects++;
                        }
                    }
                }

                flatLargeObjects.Sort((a, b) => string.CompareOrdinal(a.Sha256, b.Sha256));
                foreach (StagedObject obj in flatLargeObjects)
                {
                    string assetName = GetGitHubLargeAssetName(obj.Sha256);
                    EnsureNotManifestCollision(assetName, options.ManifestName);
                    urlBySha[obj.Sha256] = baseUri != null ? new Uri(baseUri, assetName).AbsoluteUri : assetName;
                }
            }

            int managedCount = 0;
            int seedCount = 0;
            long totalContentBytes = 0;
            var manifestFiles = new List<ManifestFile>(sortedEntries.Count);

            foreach (StagedEntry item in sortedEntries)
            {
                bool isSeed = SafePaths.IsSeedOnlyPath(item.RelativePath) || extraSeedPaths.Contains(item.RelativePath);
                string policy = isSeed ? ManifestPolicies.Seed : ManifestPolicies.Managed;
                if (isSeed)
                {
                    seedCount++;
                }
                else
                {
                    managedCount++;
                }

                string finalUrl;
                string? bundleId = null;
                if (options.GitHub)
                {
                    finalUrl = urlBySha[item.Object.Sha256];
                    bundleIdBySha.TryGetValue(item.Object.Sha256, out bundleId);
                }
                else
                {
                    string objectRelUrl = $"objects/{item.Object.Sha256.Substring(0, 2)}/{item.Object.Sha256}";
                    finalUrl = baseUri != null ? new Uri(baseUri, objectRelUrl).AbsoluteUri : objectRelUrl;
                }

                manifestFiles.Add(new ManifestFile
                {
                    Path = item.RelativePath,
                    Sha256 = item.Object.Sha256,
                    Size = item.Object.Size,
                    Url = finalUrl,
                    Policy = policy,
                    Bundle = bundleId
                });

                totalContentBytes += item.Object.Size;
            }

            var stagedLauncherBuilds = new List<StagedLauncherBuild>();
            LauncherRelease? manifestLauncher = null;
            if (launcherDirFull != null)
            {
                foreach ((string rid, string relBinary, string assetName) in LauncherTargets)
                {
                    string ridDir = Path.Combine(launcherDirFull, rid);
                    if (!Directory.Exists(ridDir))
                    {
                        stderr.WriteLine($"Skipping missing launcher RID '{rid}' (directory not found: '{ridDir}').");
                        continue;
                    }

                    FileSystemSafety.EnsureDirectoryNotSymlink(ridDir);

                    string binaryPath = Path.Combine(launcherDirFull, relBinary.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(binaryPath))
                    {
                        stderr.WriteLine($"Skipping missing launcher RID '{rid}' (binary not found: '{binaryPath}').");
                        continue;
                    }

                    FileSystemSafety.EnsureFileNotSymlink(binaryPath);
                    EnsureNotManifestCollision(assetName, options.ManifestName);

                    if (string.Equals(Path.GetFullPath(binaryPath), keyFull, SafePaths.PathComparison))
                    {
                        throw new InvalidOperationException($"Refusing to include private key file '{keyFull}' as a launcher binary.");
                    }

                    (string sha256, long size) = Hashing
                        .ComputeFileSha256Async(binaryPath, System.Threading.CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();

                    if (size <= 0 || size > ManifestCrypto.MaxLauncherBytes)
                    {
                        throw new InvalidDataException(
                            $"Launcher binary for '{rid}' ('{binaryPath}') size {size} is out of bounds (1..{ManifestCrypto.MaxLauncherBytes}).");
                    }

                    stagedLauncherBuilds.Add(new StagedLauncherBuild(rid, assetName, sha256, size, binaryPath));
                }

                if (stagedLauncherBuilds.Count == 0)
                {
                    throw new InvalidDataException(
                        $"No launcher binaries found in '{launcherDirFull}'. Expected one or more of: win-x64/Meowcrafting.exe, linux-x64/Meowcrafting, osx-x64/Meowcrafting.");
                }

                manifestLauncher = new LauncherRelease
                {
                    Version = launcherVersion!,
                    Builds = stagedLauncherBuilds
                        .Select(b => new LauncherBuild
                        {
                            Rid = b.Rid,
                            Url = b.AssetName,
                            Sha256 = b.Sha256,
                            Size = b.Size
                        })
                        .ToList()
                };
            }

            var manifest = new PackManifest
            {
                SchemaVersion = PackManifest.CurrentSchemaVersion,
                PackId = options.PackId,
                Channel = options.Channel,
                Version = options.Version,
                Sequence = sequence,
                PublishedAt = DateTimeOffset.UtcNow,
                Bundles = manifestBundles,
                Files = manifestFiles,
                Launcher = manifestLauncher
            };

            if (options.GitHub)
            {
                // GitHub Releases: at most 1000 assets per release, each under 2 GiB.
                const long GitHubMaxAssetBytes = 2L * 1024 * 1024 * 1024 - 1;
                int bundleCount = options.DryRun ? (manifestBundles?.Count ?? 0) : stagedBundles.Count;
                int assetCount = bundleCount + flatLargeObjects.Count + stagedLauncherBuilds.Count + 1;
                if (assetCount > 1000)
                {
                    throw new InvalidDataException($"GitHub releases allow 1000 assets; this release needs {assetCount}. Raise --small-file-threshold.");
                }

                foreach (StagedBundle b in stagedBundles)
                {
                    if (b.Size > GitHubMaxAssetBytes) throw new InvalidDataException($"Bundle '{b.AssetName}' exceeds GitHub's 2 GiB asset limit.");
                }

                foreach (var o in flatLargeObjects)
                {
                    if (o.Size > GitHubMaxAssetBytes) throw new InvalidDataException($"Object {o.Sha256} exceeds GitHub's 2 GiB asset limit.");
                }

                foreach (StagedLauncherBuild lb in stagedLauncherBuilds)
                {
                    if (lb.Size > GitHubMaxAssetBytes) throw new InvalidDataException($"Launcher asset '{lb.AssetName}' exceeds GitHub's 2 GiB asset limit.");
                }
            }

            ManifestCrypto.ValidateManifest(manifest);
            ManifestEnvelope envelope = ManifestCrypto.SignManifest(manifest, privateKeyPem);
            byte[] envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ManifestJson.SerializerOptions);

            int objectsWritten = 0;
            int objectsReused = 0;

            if (!options.DryRun)
            {
                if (options.GitHub)
                {
                    foreach (StagedBundle bundle in stagedBundles)
                    {
                        string targetPath = Path.Combine(outputFull, bundle.AssetName);
                        FileSystemSafety.EnsureFileNotSymlink(targetPath);

                        if (File.Exists(targetPath))
                        {
                            (string existingHash, long existingLen) = Hashing
                                .ComputeFileSha256Async(targetPath, System.Threading.CancellationToken.None)
                                .GetAwaiter()
                                .GetResult();

                            if (existingLen == bundle.Size && string.Equals(existingHash, bundle.Sha256, StringComparison.Ordinal))
                            {
                                objectsReused++;
                                continue;
                            }
                        }

                        string tempDest = Path.Combine(outputFull, $".{bundle.AssetName}.{Guid.NewGuid():N}.tmp");
                        try
                        {
                            File.Copy(bundle.TempPath, tempDest, overwrite: true);
                            File.Move(tempDest, targetPath, overwrite: true);
                            objectsWritten++;
                        }
                        finally
                        {
                            FileSystemSafety.TryDeleteFile(tempDest);
                        }
                    }

                    foreach (StagedObject obj in flatLargeObjects)
                    {
                        string assetName = GetGitHubLargeAssetName(obj.Sha256);
                        string targetPath = Path.Combine(outputFull, assetName);
                        FileSystemSafety.EnsureFileNotSymlink(targetPath);

                        if (File.Exists(targetPath))
                        {
                            (string existingHash, long existingLen) = Hashing
                                .ComputeFileSha256Async(targetPath, System.Threading.CancellationToken.None)
                                .GetAwaiter()
                                .GetResult();

                            if (existingLen != obj.Size || !string.Equals(existingHash, obj.Sha256, StringComparison.Ordinal))
                            {
                                throw new InvalidDataException(
                                    $"Existing content-addressed asset is corrupted: '{targetPath}' (expected {obj.Sha256}/{obj.Size}, found {existingHash}/{existingLen}).");
                            }

                            objectsReused++;
                            continue;
                        }

                        string tempDest = Path.Combine(outputFull, $".{assetName}.{Guid.NewGuid():N}.tmp");
                        try
                        {
                            File.Copy(obj.TempPath!, tempDest, overwrite: true);
                            File.Move(tempDest, targetPath, overwrite: false);
                            objectsWritten++;
                        }
                        finally
                        {
                            FileSystemSafety.TryDeleteFile(tempDest);
                        }
                    }
                }
                else
                {
                    foreach (StagedObject obj in uniqueObjects.Values)
                    {
                        string prefix = obj.Sha256.Substring(0, 2);
                        string targetRelDir = $"objects/{prefix}";
                        FileSystemSafety.EnsureDirectoryCreatedSafely(outputFull, targetRelDir);

                        string targetPath = Path.Combine(outputFull, "objects", prefix, obj.Sha256);
                        FileSystemSafety.EnsureFileNotSymlink(targetPath);

                        if (File.Exists(targetPath))
                        {
                            (string existingHash, long existingLen) = Hashing
                                .ComputeFileSha256Async(targetPath, System.Threading.CancellationToken.None)
                                .GetAwaiter()
                                .GetResult();

                            if (existingLen != obj.Size || !string.Equals(existingHash, obj.Sha256, StringComparison.Ordinal))
                            {
                                throw new InvalidDataException(
                                    $"Existing content-addressed object is corrupted: '{targetPath}' (expected {obj.Sha256}/{obj.Size}, found {existingHash}/{existingLen}).");
                            }

                            objectsReused++;
                            continue;
                        }

                        string tempDest = Path.Combine(outputFull, "objects", prefix, $".{obj.Sha256}.{Guid.NewGuid():N}.tmp");
                        try
                        {
                            File.Copy(obj.TempPath!, tempDest, overwrite: true);
                            File.Move(tempDest, targetPath, overwrite: false);
                            objectsWritten++;
                        }
                        finally
                        {
                            FileSystemSafety.TryDeleteFile(tempDest);
                        }
                    }
                }

                foreach (StagedLauncherBuild build in stagedLauncherBuilds)
                {
                    string targetPath = Path.Combine(outputFull, build.AssetName);
                    FileSystemSafety.EnsureFileNotSymlink(targetPath);

                    if (File.Exists(targetPath))
                    {
                        (string existingHash, long existingLen) = Hashing
                            .ComputeFileSha256Async(targetPath, System.Threading.CancellationToken.None)
                            .GetAwaiter()
                            .GetResult();

                        if (existingLen == build.Size && string.Equals(existingHash, build.Sha256, StringComparison.Ordinal))
                        {
                            objectsReused++;
                            continue;
                        }
                    }

                    string tempDest = Path.Combine(outputFull, $".{build.AssetName}.{Guid.NewGuid():N}.tmp");
                    try
                    {
                        File.Copy(build.SourcePath, tempDest, overwrite: true);
                        File.Move(tempDest, targetPath, overwrite: true);
                        objectsWritten++;
                    }
                    finally
                    {
                        FileSystemSafety.TryDeleteFile(tempDest);
                    }
                }

                FileSystemSafety.AtomicWriteAllBytes(manifestPath, envelopeBytes);

                // The output folder is reused between releases (for sequence numbers and reuse).
                // Remove assets from older releases so "upload everything in the folder" stays correct.
                var referencedLauncherAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (StagedLauncherBuild lb in stagedLauncherBuilds) referencedLauncherAssets.Add(lb.AssetName);

                var referencedGitHubAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (options.GitHub)
                {
                    foreach (StagedBundle sb in stagedBundles) referencedGitHubAssets.Add(sb.AssetName);
                    foreach (var o in flatLargeObjects) referencedGitHubAssets.Add(GetGitHubLargeAssetName(o.Sha256));
                }

                foreach (string file in Directory.EnumerateFiles(outputFull))
                {
                    string name = Path.GetFileName(file);
                    bool isLauncherAsset = name.StartsWith("launcher-", StringComparison.OrdinalIgnoreCase);
                    if (isLauncherAsset && !referencedLauncherAssets.Contains(name))
                    {
                        File.Delete(file);
                        continue;
                    }

                    if (options.GitHub)
                    {
                        bool isPackAsset = name.StartsWith("obj-", StringComparison.OrdinalIgnoreCase)
                            || (name.StartsWith("small-files", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                        if (isPackAsset && !referencedGitHubAssets.Contains(name))
                        {
                            File.Delete(file);
                        }
                    }
                }
            }

            return new PublishResult
            {
                PackId = options.PackId,
                Channel = options.Channel,
                Version = options.Version,
                Sequence = sequence,
                KeyId = keyId,
                ManifestPath = manifestPath,
                TotalFiles = manifestFiles.Count,
                ManagedFiles = managedCount,
                SeedFiles = seedCount,
                OverlayFilesApplied = overlayApplied,
                SkippedProtectedFiles = skippedProtected,
                SkippedExcludedFiles = skippedExcluded,
                ObjectsWritten = objectsWritten,
                ObjectsReused = objectsReused,
                TotalContentBytes = totalContentBytes,
                DryRun = options.DryRun,
                GitHubMode = options.GitHub,
                BundlesCreated = manifestBundles?.Count ?? 0,
                BundledUniqueObjects = bundledUniqueObjects,
                LargeAssets = options.GitHub ? flatLargeObjects.Count : 0,
                LauncherVersion = manifestLauncher?.Version,
                LauncherBuilds = stagedLauncherBuilds.Count,
                LauncherRids = stagedLauncherBuilds.Select(b => b.Rid).ToList()
            };
        }
        finally
        {
            if (!options.DryRun)
            {
                FileSystemSafety.TryDeleteDirectoryRecursive(stagingDir);
            }
        }
    }

    public static (PackManifest Manifest, string KeyId, int ObjectsChecked) Verify(VerifyOptions options)
    {
        string manifestFull = Path.GetFullPath(options.ManifestPath);
        string pubKeyFull = Path.GetFullPath(options.PublicKeyPath);

        if (!File.Exists(manifestFull))
        {
            throw new FileNotFoundException($"Manifest not found: '{manifestFull}'.", manifestFull);
        }

        if (!File.Exists(pubKeyFull))
        {
            throw new FileNotFoundException($"Public key PEM not found: '{pubKeyFull}'.", pubKeyFull);
        }

        FileSystemSafety.EnsureFileNotSymlink(manifestFull);
        FileSystemSafety.EnsureFileNotSymlink(pubKeyFull);

        byte[] envelopeBytes = File.ReadAllBytes(manifestFull);
        string publicKeyPem = File.ReadAllText(pubKeyFull, Encoding.UTF8);

        (PackManifest manifest, _, string keyId) = ManifestCrypto.VerifyAndParseEnvelope(envelopeBytes, publicKeyPem);

        int objectsChecked = 0;
        if (options.CheckObjects)
        {
            string manifestDir = Path.GetDirectoryName(manifestFull)
                ?? throw new InvalidDataException($"Cannot determine directory of '{manifestFull}'.");
            Uri manifestUri = new Uri(manifestFull);

            var bundlesById = new Dictionary<string, ManifestBundle>(StringComparer.OrdinalIgnoreCase);
            var expectedByBundle = new Dictionary<string, Dictionary<string, long>>(StringComparer.OrdinalIgnoreCase);

            if (manifest.Bundles != null)
            {
                foreach (ManifestBundle bundle in manifest.Bundles)
                {
                    bundlesById[bundle.Id] = bundle;
                }
            }

            var checkedHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (ManifestFile file in manifest.Files)
            {
                if (!string.IsNullOrEmpty(file.Bundle))
                {
                    if (!expectedByBundle.TryGetValue(file.Bundle, out Dictionary<string, long>? expected))
                    {
                        expected = new Dictionary<string, long>(StringComparer.Ordinal);
                        expectedByBundle[file.Bundle] = expected;
                    }

                    if (expected.TryGetValue(file.Sha256, out long existingSize) && existingSize != file.Size)
                    {
                        throw new InvalidDataException(
                            $"Conflicting sizes for hash '{file.Sha256}' in bundle '{file.Bundle}': {existingSize} vs {file.Size}.");
                    }

                    expected[file.Sha256] = file.Size;
                    continue;
                }

                string? localPath = TryResolveLocalAssetPath(manifestUri, manifestDir, file.Url);
                if (localPath == null)
                {
                    continue;
                }

                if (!File.Exists(localPath))
                {
                    throw new FileNotFoundException($"Missing object for '{file.Path}': '{localPath}'.", localPath);
                }

                if (checkedHashes.Add(file.Sha256))
                {
                    (string actualHash, long actualLen) = Hashing
                        .ComputeFileSha256Async(localPath, System.Threading.CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();

                    if (actualLen != file.Size || !string.Equals(actualHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"Object mismatch for '{file.Path}' ({localPath}): expected {file.Sha256}/{file.Size}, got {actualHash}/{actualLen}.");
                    }

                    objectsChecked++;
                }
            }

            foreach ((string bundleId, Dictionary<string, long> expectedObjects) in expectedByBundle)
            {
                ManifestBundle bundle = bundlesById[bundleId];
                string? localBundlePath = TryResolveLocalAssetPath(manifestUri, manifestDir, bundle.Url);
                if (localBundlePath == null)
                {
                    continue;
                }

                if (!File.Exists(localBundlePath))
                {
                    throw new FileNotFoundException($"Missing bundle '{bundleId}': '{localBundlePath}'.", localBundlePath);
                }

                (string actualHash, long actualLen) = Hashing
                    .ComputeFileSha256Async(localBundlePath, System.Threading.CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();

                if (actualLen != bundle.Size || !string.Equals(actualHash, bundle.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Bundle mismatch for '{bundleId}' ({localBundlePath}): expected {bundle.Sha256}/{bundle.Size}, got {actualHash}/{actualLen}.");
                }

                VerifyBundleEntries(localBundlePath, bundleId, expectedObjects);
                objectsChecked += expectedObjects.Count;
            }

            if (manifest.Launcher != null)
            {
                foreach (LauncherBuild build in manifest.Launcher.Builds)
                {
                    string? localPath = TryResolveLocalAssetPath(manifestUri, manifestDir, build.Url);
                    if (localPath == null)
                    {
                        continue;
                    }

                    if (!File.Exists(localPath))
                    {
                        throw new FileNotFoundException($"Missing launcher binary for '{build.Rid}': '{localPath}'.", localPath);
                    }

                    (string actualHash, long actualLen) = Hashing
                        .ComputeFileSha256Async(localPath, System.Threading.CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();

                    if (actualLen != build.Size || !string.Equals(actualHash, build.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"Launcher binary mismatch for '{build.Rid}' ({localPath}): expected {build.Sha256}/{build.Size}, got {actualHash}/{actualLen}.");
                    }

                    objectsChecked++;
                }
            }
        }

        return (manifest, keyId, objectsChecked);
    }

    private static StagedObject StageAndHashStream(
        Stream source,
        string relativePath,
        long maxFileBytes,
        long maxTotalBytes,
        ref long totalReadBytes,
        byte[] privateKeyUtf8,
        string stagingDir,
        bool dryRun,
        Dictionary<string, StagedObject> uniqueObjects)
    {
        string tempPath = Path.Combine(stagingDir, $"{Guid.NewGuid():N}.tmp");
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[CopyBufferSize];
        long fileBytes = 0;

        // Track small files for accidental private-key leak detection.
        MemoryStream? inspectBuffer = new MemoryStream();
        const int MaxInspectBytes = 32 * 1024;

        try
        {
            using (FileStream? dest = dryRun
                ? null
                : new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize))
            {
                while (true)
                {
                    int read = source.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                    {
                        break;
                    }

                    fileBytes += read;
                    totalReadBytes += read;

                    if (fileBytes > maxFileBytes)
                    {
                        throw new InvalidDataException($"Entry '{relativePath}' exceeds max file size ({maxFileBytes} bytes).");
                    }

                    if (totalReadBytes > maxTotalBytes)
                    {
                        throw new InvalidDataException($"Total uncompressed size exceeds limit ({maxTotalBytes} bytes).");
                    }

                    if (inspectBuffer != null)
                    {
                        if (fileBytes <= MaxInspectBytes)
                        {
                            inspectBuffer.Write(buffer, 0, read);
                        }
                        else
                        {
                            inspectBuffer.Dispose();
                            inspectBuffer = null;
                        }
                    }

                    hasher.AppendData(buffer, 0, read);
                    dest?.Write(buffer, 0, read);
                }
            }

            if (inspectBuffer != null)
            {
                byte[] sample = inspectBuffer.ToArray();
                if (ContainsBytes(sample, privateKeyUtf8) || ContainsPrivateKeyPemHeader(sample, relativePath))
                {
                    throw new InvalidOperationException(
                        $"Refusing to publish '{relativePath}': file appears to contain a private key.");
                }
            }

            string sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (uniqueObjects.TryGetValue(sha256, out StagedObject? existing))
            {
                if (!dryRun)
                {
                    FileSystemSafety.TryDeleteFile(tempPath);
                }

                return existing;
            }

            var created = new StagedObject(sha256, fileBytes, dryRun ? null : tempPath);
            uniqueObjects[sha256] = created;
            return created;
        }
        catch
        {
            if (!dryRun)
            {
                FileSystemSafety.TryDeleteFile(tempPath);
            }

            throw;
        }
        finally
        {
            inspectBuffer?.Dispose();
        }
    }

    private static bool ContainsPrivateKeyPemHeader(byte[] bytes, string relativePath)
    {
        string ext = Path.GetExtension(relativePath);
        if (!ext.Equals(".pem", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".key", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string text = Encoding.UTF8.GetString(bytes);
        return text.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLikelyPrivateKeyFileName(string relativePath)
    {
        string ext = Path.GetExtension(relativePath);
        return ext.Equals(".pem", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".key", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return false;
        }

        return haystack.AsSpan().IndexOf(needle) >= 0;
    }

    private static List<(string FullPath, string RelPath)> EnumerateOverlayFilesSafe(string overlayRoot)
    {
        var results = new List<(string FullPath, string RelPath)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(overlayRoot);

        while (stack.Count > 0)
        {
            string currentDir = stack.Pop();
            FileSystemSafety.EnsureDirectoryNotSymlink(currentDir);

            foreach (string subDir in Directory.EnumerateDirectories(currentDir))
            {
                var info = new DirectoryInfo(subDir);
                if (FileSystemSafety.IsReparsePointOrSymlink(info))
                {
                    throw new IOException($"Refusing symlink or reparse point directory in overlay: '{subDir}'.");
                }

                stack.Push(subDir);
            }

            foreach (string file in Directory.EnumerateFiles(currentDir))
            {
                var info = new FileInfo(file);
                if (FileSystemSafety.IsReparsePointOrSymlink(info))
                {
                    throw new IOException($"Refusing symlink or reparse point file in overlay: '{file}'.");
                }

                string rawRel = Path.GetRelativePath(overlayRoot, file);
                string relPath = SafePaths.NormalizeAndValidateSourcePath(rawRel);

                if (!seen.Add(relPath))
                {
                    throw new InvalidDataException($"Duplicate or case-colliding file in overlay: '{relPath}'.");
                }

                results.Add((Path.GetFullPath(file), relPath));
            }
        }

        return results;
    }

    private static string? DetectSingleTopLevelPrefix(ZipArchive archive)
    {
        string? candidate = null;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = entry.FullName.Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(2);
            }

            if (normalized.Length == 0)
            {
                continue;
            }

            int slash = normalized.IndexOf('/');
            if (slash <= 0)
            {
                // Entry sits directly at root; no shared wrapper directory.
                return null;
            }

            string top = normalized.Substring(0, slash + 1);
            if (candidate == null)
            {
                candidate = top;
            }
            else if (!string.Equals(candidate, top, StringComparison.Ordinal))
            {
                return null;
            }
        }

        return candidate;
    }

    private static bool IsZipDirectoryEntry(ZipArchiveEntry entry)
    {
        return entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
    }

    private static bool IsZipSymlink(ZipArchiveEntry entry)
    {
        int unixMode = (entry.ExternalAttributes >> 16) & UnixFileTypeMask;
        return unixMode == UnixSymlinkFileType;
    }

    private static void ValidateManifestName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name.Contains('/')
            || name.Contains('\\')
            || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"--manifest-name must be a plain filename (got '{name}').");
        }

        SafePaths.ValidateManifestRelativePath(name);
    }

    private static List<string> NormalizeExcludeRules(List<string> rawRules)
    {
        var rules = new List<string>(rawRules.Count);
        foreach (string raw in rawRules)
        {
            string normalized = raw.Replace('\\', '/').Trim();
            while (normalized.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(2);
            }

            bool isPrefix = normalized.EndsWith('/');
            string trimmed = normalized.TrimEnd('/');
            string valid = SafePaths.ValidateManifestRelativePath(trimmed);
            rules.Add(isPrefix ? valid + "/" : valid);
        }

        return rules;
    }

    private static bool MatchesExclude(string relPath, List<string> excludeRules)
    {
        foreach (string rule in excludeRules)
        {
            if (rule.EndsWith('/'))
            {
                if (relPath.StartsWith(rule, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(relPath, rule, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static long ComputeNextSequence(string existingManifestPath)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!File.Exists(existingManifestPath))
        {
            return now;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(existingManifestPath);
            ManifestEnvelope? envelope = JsonSerializer.Deserialize<ManifestEnvelope>(bytes, ManifestJson.SerializerOptions);
            if (envelope != null && !string.IsNullOrWhiteSpace(envelope.Payload))
            {
                byte[] payload = Convert.FromBase64String(envelope.Payload);
                PackManifest? prev = JsonSerializer.Deserialize<PackManifest>(payload, ManifestJson.SerializerOptions);
                if (prev != null && prev.Sequence >= now)
                {
                    return prev.Sequence + 1;
                }
            }
        }
        catch
        {
            // Ignore unreadable previous manifest; fall back to UTC unix seconds.
        }

        return now;
    }

    private static string GetGitHubLargeAssetName(string sha256)
    {
        return $"obj-{sha256}";
    }

    private static void EnsureNotManifestCollision(string assetName, string manifestName)
    {
        if (string.Equals(assetName, manifestName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Generated asset name '{assetName}' collides with --manifest-name '{manifestName}'.");
        }
    }

    private static List<List<StagedObject>> GroupSmallObjects(List<StagedObject> sortedObjects, long maxBundleBytes)
    {
        var groups = new List<List<StagedObject>>();
        if (sortedObjects.Count == 0)
        {
            return groups;
        }

        var current = new List<StagedObject>();
        long currentBytes = 0;

        foreach (StagedObject obj in sortedObjects)
        {
            if (current.Count > 0 && currentBytes + obj.Size > maxBundleBytes)
            {
                groups.Add(current);
                current = new List<StagedObject>();
                currentBytes = 0;
            }

            current.Add(obj);
            currentBytes += obj.Size;
        }

        if (current.Count > 0)
        {
            groups.Add(current);
        }

        return groups;
    }

    private static void BuildCappedBundles(
        List<StagedObject> group,
        long maxBundleBytes,
        string stagingDir,
        List<(string TempPath, string Sha256, long Size, List<StagedObject> Objects)> builtBundles,
        List<StagedObject> overflowLargeObjects)
    {
        string tempZipPath = Path.Combine(stagingDir, $"bundle-{Guid.NewGuid():N}.zip");
        try
        {
            using (var fs = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (StagedObject obj in group)
                {
                    ZipArchiveEntry entry = archive.CreateEntry(obj.Sha256, CompressionLevel.Optimal);
                    entry.LastWriteTime = DeterministicZipTimestamp;

                    using Stream entryStream = entry.Open();
                    using var source = new FileStream(obj.TempPath!, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize);
                    source.CopyTo(entryStream, CopyBufferSize);
                }
            }

            var info = new FileInfo(tempZipPath);
            if (info.Length > maxBundleBytes)
            {
                FileSystemSafety.TryDeleteFile(tempZipPath);
                if (group.Count == 1)
                {
                    overflowLargeObjects.Add(group[0]);
                    return;
                }

                int mid = group.Count / 2;
                BuildCappedBundles(group.GetRange(0, mid), maxBundleBytes, stagingDir, builtBundles, overflowLargeObjects);
                BuildCappedBundles(group.GetRange(mid, group.Count - mid), maxBundleBytes, stagingDir, builtBundles, overflowLargeObjects);
                return;
            }

            (string sha256, long size) = Hashing
                .ComputeFileSha256Async(tempZipPath, System.Threading.CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            builtBundles.Add((tempZipPath, sha256, size, group));
        }
        catch
        {
            FileSystemSafety.TryDeleteFile(tempZipPath);
            throw;
        }
    }

    private static string? TryResolveLocalAssetPath(Uri manifestUri, string manifestDir, string rawUrl)
    {
        Uri resolved;
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? abs))
        {
            if (!string.Equals(abs.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            resolved = abs;
        }
        else
        {
            resolved = new Uri(manifestUri, rawUrl);
        }

        string localPath = Path.GetFullPath(resolved.LocalPath);
        FileSystemSafety.EnsureLocalFileSafe(localPath, manifestDir);
        return localPath;
    }

    private static void VerifyBundleEntries(string localBundlePath, string bundleId, Dictionary<string, long> expectedObjects)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new byte[CopyBufferSize];

        using ZipArchive archive = ZipFile.OpenRead(localBundlePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (IsZipDirectoryEntry(entry))
            {
                continue;
            }

            if (!expectedObjects.TryGetValue(entry.FullName, out long expectedSize))
            {
                continue;
            }

            if (IsZipSymlink(entry))
            {
                throw new InvalidDataException($"Bundle '{bundleId}' contains symlink entry for '{entry.FullName}'.");
            }

            if (!found.Add(entry.FullName))
            {
                throw new InvalidDataException($"Bundle '{bundleId}' contains duplicate entry for '{entry.FullName}'.");
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using Stream stream = entry.Open();
            long total = 0;

            while (true)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > expectedSize)
                {
                    throw new InvalidDataException(
                        $"Bundle '{bundleId}' entry '{entry.FullName}' exceeds expected size {expectedSize}.");
                }

                hasher.AppendData(buffer, 0, read);
            }

            if (total != expectedSize)
            {
                throw new InvalidDataException(
                    $"Bundle '{bundleId}' entry '{entry.FullName}' size mismatch (expected {expectedSize}, got {total}).");
            }

            string actualHash = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (!string.Equals(actualHash, entry.FullName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Bundle '{bundleId}' entry '{entry.FullName}' hash mismatch (got {actualHash}).");
            }
        }

        if (found.Count != expectedObjects.Count)
        {
            foreach (string missing in expectedObjects.Keys)
            {
                if (!found.Contains(missing))
                {
                    throw new InvalidDataException($"Bundle '{bundleId}' is missing expected object '{missing}'.");
                }
            }
        }
    }

    private sealed class StagedLauncherBuild
    {
        public StagedLauncherBuild(string rid, string assetName, string sha256, long size, string sourcePath)
        {
            Rid = rid;
            AssetName = assetName;
            Sha256 = sha256;
            Size = size;
            SourcePath = sourcePath;
        }

        public string Rid { get; }
        public string AssetName { get; }
        public string Sha256 { get; }
        public long Size { get; }
        public string SourcePath { get; }
    }

    private sealed class StagedBundle
    {
        public StagedBundle(string id, string assetName, string sha256, long size, string tempPath)
        {
            Id = id;
            AssetName = assetName;
            Sha256 = sha256;
            Size = size;
            TempPath = tempPath;
        }

        public string Id { get; }
        public string AssetName { get; }
        public string Sha256 { get; }
        public long Size { get; }
        public string TempPath { get; }
    }

    private sealed class StagedObject
    {
        public StagedObject(string sha256, long size, string? tempPath)
        {
            Sha256 = sha256;
            Size = size;
            TempPath = tempPath;
        }

        public string Sha256 { get; }
        public long Size { get; }
        public string? TempPath { get; }
    }

    private sealed class StagedEntry
    {
        public StagedEntry(string relativePath, StagedObject obj, bool fromOverlay)
        {
            RelativePath = relativePath;
            Object = obj;
            FromOverlay = fromOverlay;
        }

        public string RelativePath { get; }
        public StagedObject Object { get; }
        public bool FromOverlay { get; }
    }
}
