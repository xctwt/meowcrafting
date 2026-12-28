#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Meowcrafting.Updates;

namespace Meowcrafting;

public static class PackUpdater
{
    private const int MaxRedirects = 5;
    private const int MaxHttpAttempts = 3;
    private const int ParallelDownloads = 4;
    private const long FreeSpaceMargin = 100L * 1024 * 1024;
    private const int StreamBufferSize = 81920;
    private const int UnixSymlinkFileType = 0xA000;
    private const int UnixFileTypeMask = 0xF000;

    private static readonly TimeSpan HttpConnectTimeout = TimeSpan.FromSeconds(15);
    // Idle timeout: an attempt is cancelled only after this long with no bytes received,
    // so large files on slow connections still finish.
    private static readonly TimeSpan HttpAttemptTimeout = TimeSpan.FromSeconds(60);
    private static readonly AsyncLocal<CancellationTokenSource?> CurrentAttempt = new();

    private static void KeepAlive() => CurrentAttempt.Value?.CancelAfter(HttpAttemptTimeout);

    internal static readonly HttpClient SharedHttpClient = CreateHttpClient();

    /// <param name="repair">Also restore configs the player or a mod changed (the changed copies are backed up).</param>
    /// <returns>How many files were installed.</returns>
    public static Task<int> ApplyAsync(
        string channel,
        string publicKeyPem,
        string gameDir,
        IProgress<LaunchProgress> progress,
        CancellationToken token,
        bool repair = false)
    {
        return ApplyWithClientAsync(channel, publicKeyPem, gameDir, progress, SharedHttpClient, token, repair);
    }

    internal static async Task<int> ApplyWithClientAsync(
        string channel,
        string publicKeyPem,
        string gameDir,
        IProgress<LaunchProgress> progress,
        HttpClient httpClient,
        CancellationToken token,
        bool repair = false)
    {
        if (string.IsNullOrWhiteSpace(channel))
        {
            throw new ArgumentException("Channel URL must not be empty.", nameof(channel));
        }

        if (string.IsNullOrWhiteSpace(publicKeyPem))
        {
            throw new ArgumentException("Public key PEM must not be empty.", nameof(publicKeyPem));
        }

        if (string.IsNullOrWhiteSpace(gameDir))
        {
            throw new ArgumentException("Game directory must not be empty.", nameof(gameDir));
        }

        if (httpClient == null)
        {
            throw new ArgumentNullException(nameof(httpClient));
        }

        token.ThrowIfCancellationRequested();

        if (!Uri.TryCreate(channel, UriKind.Absolute, out Uri? channelUri)
            || !SafePaths.IsValidUriScheme(channelUri, allowFile: true))
        {
            throw new ArgumentException("Channel must be an absolute HTTPS or file:// URL.", nameof(channel));
        }

        bool isLocalChannel = string.Equals(channelUri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase);
        string? localManifestRoot = null;
        if (isLocalChannel)
        {
            string manifestLocalPath = Path.GetFullPath(channelUri.LocalPath);
            localManifestRoot = Path.GetDirectoryName(manifestLocalPath)
                ?? throw new InvalidDataException($"Cannot determine directory of local manifest '{manifestLocalPath}'.");
        }

        string gameDirFull = Path.GetFullPath(gameDir);
        FileSystemSafety.EnsureDirectoryCreatedSafely(gameDirFull, string.Empty);

        string stateDir = Path.Combine(gameDirFull, SafePaths.StateDirectoryName);
        FileSystemSafety.EnsureDirectoryCreatedSafely(gameDirFull, SafePaths.StateDirectoryName);

        string lockPath = Path.Combine(stateDir, "update.lock");
        FileSystemSafety.EnsureFileNotSymlink(lockPath);

        FileStream lockStream;
        try
        {
            lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e) when (File.Exists(lockPath))
        {
            throw new PackLockedException(e);
        }
        using var lockHandle = lockStream;

        string runId = Guid.NewGuid().ToString("N");
        string stagingDir = Path.Combine(stateDir, "staging", runId);
        string stagingObjectsDir = Path.Combine(stagingDir, "objects");
        // Downloads are kept here, named by their SHA-256, until an update finishes. An interrupted
        // or cancelled download continues from here next time.
        string downloadsDir = Path.Combine(stateDir, "downloads");

        try
        {
            Report(progress, "Checking for modpack updates...", 0.02);

            (byte[] envelopeBytes, Uri assetBaseUri) = await FetchManifestAsync(
                httpClient,
                channelUri,
                allowFileUri: isLocalChannel,
                localFileRoot: localManifestRoot,
                maxBytes: ManifestCrypto.MaxEnvelopeBytes,
                token: token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            Report(progress, "Verifying update manifest signature...", 0.04);

            (PackManifest manifest, string payloadSha256, _) =
                ManifestCrypto.VerifyAndParseEnvelope(envelopeBytes, publicKeyPem);

            string statePath = Path.Combine(stateDir, "state.json");
            UpdaterState state = UpdaterState.Load(statePath);

            if (!string.IsNullOrEmpty(state.PackId)
                && !string.Equals(state.PackId, manifest.PackId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Pack ID mismatch (installed '{state.PackId}', manifest '{manifest.PackId}').");
            }

            if (!string.IsNullOrEmpty(state.Channel)
                && !string.Equals(state.Channel, manifest.Channel, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Channel mismatch (installed '{state.Channel}', manifest '{manifest.Channel}').");
            }

            if (state.LastSequence > 0 && manifest.Sequence < state.LastSequence)
            {
                throw new InvalidDataException(
                    $"Refusing to downgrade pack '{manifest.PackId}' from sequence {state.LastSequence} to {manifest.Sequence}.");
            }

            // Validate bundle metadata and resolve URLs before downloading anything.
            var bundlesById = new Dictionary<string, (ManifestBundle Bundle, Uri ResolvedUri)>(StringComparer.OrdinalIgnoreCase);
            if (manifest.Bundles != null)
            {
                foreach (ManifestBundle bundle in manifest.Bundles)
                {
                    Uri bundleUri = ResolveFileUri(assetBaseUri, bundle.Url, isLocalChannel, localManifestRoot);
                    bundlesById[bundle.Id] = (bundle, bundleUri);
                }
            }

            // Build plan and validate all target paths & URLs before downloading anything.
            var installPlan = new List<PlannedInstall>();
            var newManagedFiles = new Dictionary<string, InstalledFileRecord>(SafePaths.PathComparer);
            var manifestPathSet = new HashSet<string>(SafePaths.PathComparer);
            var uniqueDirectDownloads = new Dictionary<string, PlannedDownload>(StringComparer.Ordinal);
            var uniqueBundleDownloads = new Dictionary<string, PlannedBundleDownload>(StringComparer.OrdinalIgnoreCase);
            var knownObjectSizes = new Dictionary<string, long>(StringComparer.Ordinal);

            foreach (ManifestFile entry in manifest.Files)
            {
                token.ThrowIfCancellationRequested();

                string relPath = entry.Path;
                manifestPathSet.Add(relPath);

                // Always enforce seed-only for user options/keybinds/server list even if manifest says managed.
                bool isSeed = string.Equals(entry.Policy, ManifestPolicies.Seed, StringComparison.OrdinalIgnoreCase)
                    || SafePaths.IsSeedOnlyPath(relPath);

                Uri? resolvedDirectUrl = null;
                if (string.IsNullOrEmpty(entry.Bundle))
                {
                    resolvedDirectUrl = ResolveFileUri(assetBaseUri, entry.Url, isLocalChannel, localManifestRoot);
                }
                else if (!bundlesById.ContainsKey(entry.Bundle))
                {
                    throw new InvalidDataException($"Manifest entry '{relPath}' references unknown bundle '{entry.Bundle}'.");
                }

                FileSystemSafety.EnsureNoSymlinkInHierarchy(gameDirFull, relPath);
                string targetFullPath = SafePaths.ResolveContainedPath(gameDirFull, relPath);

                if (Directory.Exists(targetFullPath))
                {
                    throw new IOException($"Target file path is blocked by an existing directory: '{relPath}'.");
                }

                bool targetExists = File.Exists(targetFullPath);

                if (isSeed)
                {
                    if (targetExists)
                    {
                        // Preserve existing user options/keybinds/servers.dat.
                        continue;
                    }

                    RegisterRequiredObject(
                        entry,
                        resolvedDirectUrl,
                        bundlesById,
                        knownObjectSizes,
                        uniqueDirectDownloads,
                        uniqueBundleDownloads);
                    installPlan.Add(new PlannedInstall(relPath, targetFullPath, entry.Sha256, entry.Size, isSeed: true));
                    continue;
                }

                newManagedFiles[relPath] = new InstalledFileRecord
                {
                    Sha256 = entry.Sha256,
                    Size = entry.Size
                };

                // Mods and configs rewrite their own .cfg files on every start. If upstream did not
                // change a file since we installed it, keep the player's copy instead of reverting it
                // (and re-downloading its bundle) on every launch. Mod jars are always repaired.
                // Repair restores the original.
                if (!repair
                    && targetExists
                    && !relPath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)
                    && state.ManagedFiles.TryGetValue(relPath, out InstalledFileRecord? previous)
                    && string.Equals(previous.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (targetExists)
                {
                    var info = new FileInfo(targetFullPath);
                    if (info.Length == entry.Size)
                    {
                        (string existingHash, _) = await Hashing.ComputeFileSha256Async(targetFullPath, token).ConfigureAwait(false);
                        if (string.Equals(existingHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }
                }

                RegisterRequiredObject(
                    entry,
                    resolvedDirectUrl,
                    bundlesById,
                    knownObjectSizes,
                    uniqueDirectDownloads,
                    uniqueBundleDownloads);
                installPlan.Add(new PlannedInstall(relPath, targetFullPath, entry.Sha256, entry.Size, isSeed: false));
            }

            // Identify previously managed files that are no longer in the manifest.
            var obsoleteCandidates = new List<(string RelPath, string FullPath, InstalledFileRecord Record)>();
            foreach (var kvp in state.ManagedFiles)
            {
                if (manifestPathSet.Contains(kvp.Key))
                {
                    continue;
                }

                if (SafePaths.IsProtectedUserDataPath(kvp.Key) || SafePaths.IsSeedOnlyPath(kvp.Key))
                {
                    continue;
                }

                string fullPath = SafePaths.ResolveContainedPath(gameDirFull, kvp.Key);
                obsoleteCandidates.Add((kvp.Key, fullPath, kvp.Value));
            }

            // Download and verify everything BEFORE touching gameDir.
            var transfers = new List<(string Sha256, long Size, Uri Uri)>();
            foreach (PlannedBundleDownload bundleDl in uniqueBundleDownloads.Values)
            {
                transfers.Add((bundleDl.Bundle.Sha256, bundleDl.Bundle.Size, bundleDl.Uri));
            }

            foreach (PlannedDownload dl in uniqueDirectDownloads.Values)
            {
                transfers.Add((dl.Sha256, dl.Size, dl.Uri));
            }

            transfers = transfers.DistinctBy(t => t.Sha256).ToList();
            if (transfers.Count > 0)
            {
                FileSystemSafety.EnsureDirectoryCreatedSafely(gameDirFull, $"{SafePaths.StateDirectoryName}/downloads");
                FileSystemSafety.EnsureDirectoryCreatedSafely(gameDirFull, $"{SafePaths.StateDirectoryName}/staging/{runId}/objects");

                Dictionary<string, long> alreadyDownloaded = PrepareDownloadsDirectory(downloadsDir, transfers);
                long totalBytes = transfers.Sum(t => t.Size);
                EnsureFreeSpace(gameDirFull, totalBytes - alreadyDownloaded.Values.Sum() + installPlan.Sum(p => p.Size));

                var meter = new TransferMeter(totalBytes, alreadyDownloaded, t => progress?.Report(new LaunchProgress(
                    "Downloading modpack...",
                    0.05 + 0.80 * ((double)t.DoneBytes / Math.Max(1, t.TotalBytes)),
                    Transfer: t)));

                await Parallel.ForEachAsync(
                    transfers.OrderByDescending(t => t.Size),
                    new ParallelOptions { MaxDegreeOfParallelism = ParallelDownloads, CancellationToken = token },
                    async (t, ct) => await DownloadToCacheAsync(
                        httpClient, t.Uri, downloadsDir, t.Sha256, t.Size, isLocalChannel, localManifestRoot, meter, ct)
                        .ConfigureAwait(false)).ConfigureAwait(false);

                foreach (PlannedBundleDownload bundleDl in uniqueBundleDownloads.Values)
                {
                    Report(progress, "Unpacking modpack files...", 0.85);
                    await ExtractExpectedObjectsFromBundleAsync(
                        Path.Combine(downloadsDir, bundleDl.Bundle.Sha256),
                        bundleDl.Bundle.Id,
                        bundleDl.ExpectedObjects,
                        stagingObjectsDir,
                        token).ConfigureAwait(false);
                }
            }

            string repairBackupDir = $"{SafePaths.StateDirectoryName}/repair-backup/{DateTime.Now:yyyyMMdd-HHmmss}";

            // Install verified files atomically.
            if (installPlan.Count > 0)
            {
                // Record the files we are about to install before touching any of them, so an
                // interrupted run can still clean them up later if a future release drops them.
                var interim = new UpdaterState
                {
                    SchemaVersion = UpdaterState.CurrentSchemaVersion,
                    PackId = state.PackId ?? manifest.PackId,
                    Channel = state.Channel ?? manifest.Channel,
                    LastVersion = state.LastVersion,
                    LastSequence = state.LastSequence,
                    LastManifestSha256 = state.LastManifestSha256,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    ManagedFiles = new Dictionary<string, InstalledFileRecord>(state.ManagedFiles, StringComparer.OrdinalIgnoreCase)
                };
                foreach (var kvp in newManagedFiles)
                {
                    interim.ManagedFiles.TryAdd(kvp.Key, kvp.Value);
                }

                interim.SaveAtomic(statePath);

                for (int i = 0; i < installPlan.Count; i++)
                {
                    token.ThrowIfCancellationRequested();

                    PlannedInstall item = installPlan[i];
                    double frac = 0.85 + (0.10 * ((double)i / installPlan.Count));
                    Report(progress, $"Installing modpack files ({i + 1}/{installPlan.Count})...", frac);

                    FileSystemSafety.EnsureNoSymlinkInHierarchy(gameDirFull, item.RelativePath);

                    string? relDir = GetRelativeParent(item.RelativePath);
                    FileSystemSafety.EnsureDirectoryCreatedSafely(gameDirFull, relDir ?? string.Empty);

                    if (item.IsSeed && File.Exists(item.TargetFullPath))
                    {
                        continue;
                    }

                    string stagedObjectPath = Path.Combine(
                        uniqueDirectDownloads.ContainsKey(item.Sha256) ? downloadsDir : stagingObjectsDir,
                        item.Sha256);
                    string targetDir = Path.GetDirectoryName(item.TargetFullPath)!;
                    string tempSibling = Path.Combine(
                        targetDir,
                        $".{Path.GetFileName(item.TargetFullPath)}.{runId}.mc_tmp");

                    if (repair && File.Exists(item.TargetFullPath)
                        && !item.RelativePath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                    {
                        string backupRelative = $"{repairBackupDir}/{item.RelativePath}";
                        FileSystemSafety.EnsureDirectoryCreatedSafely(gameDirFull, GetRelativeParent(backupRelative)!);
                        File.Copy(item.TargetFullPath, Path.Combine(gameDirFull, backupRelative), overwrite: true);
                    }

                    try
                    {
                        await CopyFileFlushAsync(stagedObjectPath, tempSibling, token).ConfigureAwait(false);

                        if (item.IsSeed)
                        {
                            try
                            {
                                File.Move(tempSibling, item.TargetFullPath, overwrite: false);
                            }
                            catch (IOException) when (File.Exists(item.TargetFullPath))
                            {
                                // Preserve user file if it appeared concurrently.
                            }
                        }
                        else
                        {
                            File.Move(tempSibling, item.TargetFullPath, overwrite: true);
                        }
                    }
                    finally
                    {
                        FileSystemSafety.TryDeleteFile(tempSibling);
                    }
                }
            }

            // Remove only previously managed, unchanged, obsolete files.
            if (obsoleteCandidates.Count > 0)
            {
                Report(progress, "Cleaning up obsolete modpack files...", 0.96);

                foreach ((string relPath, string fullPath, InstalledFileRecord prevRecord) in obsoleteCandidates)
                {
                    token.ThrowIfCancellationRequested();

                    FileSystemSafety.EnsureNoSymlinkInHierarchy(gameDirFull, relPath);
                    if (!File.Exists(fullPath))
                    {
                        continue;
                    }

                    var info = new FileInfo(fullPath);
                    if (info.Length != prevRecord.Size)
                    {
                        // User modified the file; preserve it.
                        continue;
                    }

                    (string currentHash, _) = await Hashing.ComputeFileSha256Async(fullPath, token).ConfigureAwait(false);
                    if (!string.Equals(currentHash, prevRecord.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        // User modified the file; preserve it.
                        continue;
                    }

                    File.Delete(fullPath);
                    FileSystemSafety.PruneEmptyParentDirectories(gameDirFull, fullPath);
                }
            }

            // Persist new state atomically only after all installs and cleanups succeeded.
            var newState = new UpdaterState
            {
                SchemaVersion = UpdaterState.CurrentSchemaVersion,
                PackId = manifest.PackId,
                Channel = manifest.Channel,
                LastVersion = manifest.Version,
                LastSequence = manifest.Sequence,
                LastManifestSha256 = payloadSha256,
                UpdatedAt = DateTimeOffset.UtcNow,
                ManagedFiles = newManagedFiles
            };
            newState.SaveAtomic(statePath);
            FileSystemSafety.TryDeleteDirectoryRecursive(downloadsDir);

            string summary = installPlan.Count == 0 && obsoleteCandidates.Count == 0
                ? $"Up to date ({manifest.Version})."
                : $"Updated to {manifest.Version}.";
            Report(progress, summary, 1.0);
            return installPlan.Count;
        }
        finally
        {
            FileSystemSafety.TryDeleteDirectoryRecursive(stagingDir);
        }
    }

    /// <summary>Drops leftovers this update doesn't need and returns the bytes already present per object.</summary>
    private static Dictionary<string, long> PrepareDownloadsDirectory(
        string downloadsDir,
        List<(string Sha256, long Size, Uri Uri)> transfers)
    {
        var sizes = transfers.ToDictionary(t => t.Sha256, t => t.Size, StringComparer.Ordinal);
        var present = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (FileInfo file in new DirectoryInfo(downloadsDir).GetFiles())
        {
            bool partial = file.Name.EndsWith(PartialSuffix, StringComparison.Ordinal);
            string sha256 = partial ? file.Name[..^PartialSuffix.Length] : file.Name;
            if (!sizes.TryGetValue(sha256, out long size)
                || FileSystemSafety.IsReparsePointOrSymlink(file)
                || (partial ? file.Length > size : file.Length != size))
            {
                file.Delete();
                continue;
            }

            present[sha256] = Math.Max(file.Length, present.GetValueOrDefault(sha256));
        }

        return present;
    }

    private const string PartialSuffix = ".part";

    private static async Task DownloadToCacheAsync(
        HttpClient httpClient,
        Uri uri,
        string downloadsDir,
        string sha256,
        long size,
        bool isLocalChannel,
        string? localManifestRoot,
        TransferMeter meter,
        CancellationToken token)
    {
        string finalPath = Path.Combine(downloadsDir, sha256);
        string partialPath = finalPath + PartialSuffix;
        FileSystemSafety.EnsureFileNotSymlink(finalPath);
        FileSystemSafety.EnsureFileNotSymlink(partialPath);

        if (File.Exists(finalPath))
        {
            (string hash, _) = await Hashing.ComputeFileSha256Async(finalPath, token).ConfigureAwait(false);
            if (string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase))
            {
                meter.Report(sha256, size);
                return;
            }

            File.Delete(finalPath);
        }

        await DownloadAndVerifyObjectAsync(
            httpClient,
            uri,
            partialPath,
            sha256,
            size,
            allowFileUri: isLocalChannel,
            localFileRoot: localManifestRoot,
            onBytesRead: bytes => meter.Report(sha256, bytes),
            token: token).ConfigureAwait(false);
        File.Move(partialPath, finalPath, overwrite: true);
    }

    private static void EnsureFreeSpace(string gameDir, long bytes)
    {
        long free;
        try
        {
            free = InstallLocation.FreeBytes(gameDir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return; // Unknown: let the download try.
        }

        if (free < bytes + FreeSpaceMargin)
        {
            throw new NotEnoughSpaceException(bytes + FreeSpaceMargin, free);
        }
    }

    private static void RegisterRequiredObject(
        ManifestFile entry,
        Uri? resolvedDirectUrl,
        Dictionary<string, (ManifestBundle Bundle, Uri ResolvedUri)> bundlesById,
        Dictionary<string, long> knownObjectSizes,
        Dictionary<string, PlannedDownload> uniqueDirectDownloads,
        Dictionary<string, PlannedBundleDownload> uniqueBundleDownloads)
    {
        if (knownObjectSizes.TryGetValue(entry.Sha256, out long existingSize))
        {
            if (existingSize != entry.Size)
            {
                throw new InvalidDataException(
                    $"Conflicting sizes for content hash {entry.Sha256}: {existingSize} vs {entry.Size}.");
            }

            // Already scheduled via either a direct download or a bundle download.
            return;
        }

        knownObjectSizes[entry.Sha256] = entry.Size;

        if (!string.IsNullOrEmpty(entry.Bundle))
        {
            (ManifestBundle bundle, Uri bundleUri) = bundlesById[entry.Bundle];
            if (!uniqueBundleDownloads.TryGetValue(bundle.Id, out PlannedBundleDownload? plannedBundle))
            {
                plannedBundle = new PlannedBundleDownload(bundle, bundleUri);
                uniqueBundleDownloads[bundle.Id] = plannedBundle;
            }

            plannedBundle.ExpectedObjects[entry.Sha256] = entry.Size;
            return;
        }

        if (resolvedDirectUrl == null)
        {
            throw new InvalidDataException($"Manifest entry '{entry.Path}' has neither a bundle nor a direct url.");
        }

        uniqueDirectDownloads[entry.Sha256] = new PlannedDownload(entry.Sha256, entry.Size, resolvedDirectUrl, entry.Path);
    }

    private static async Task ExtractExpectedObjectsFromBundleAsync(
        string stagedBundlePath,
        string bundleId,
        Dictionary<string, long> expectedObjects,
        string stagingObjectsDir,
        CancellationToken token)
    {
        var extracted = new HashSet<string>(StringComparer.Ordinal);

        using ZipArchive archive = ZipFile.OpenRead(stagedBundlePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();

            // Skip directories and any entry not explicitly requested by the verified manifest.
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            if (!expectedObjects.TryGetValue(entry.FullName, out long expectedSize))
            {
                continue;
            }

            int unixMode = (entry.ExternalAttributes >> 16) & UnixFileTypeMask;
            if (unixMode == UnixSymlinkFileType)
            {
                throw new InvalidDataException($"Bundle '{bundleId}' contains symlink entry for '{entry.FullName}'.");
            }

            if (!extracted.Add(entry.FullName))
            {
                throw new InvalidDataException($"Bundle '{bundleId}' contains duplicate entry for '{entry.FullName}'.");
            }

            string stagedObjectPath = Path.Combine(stagingObjectsDir, entry.FullName);
            await using Stream entryStream = entry.Open();
            await WriteAndVerifyStreamAsync(
                entryStream,
                stagedObjectPath,
                entry.FullName,
                expectedSize,
                static _ => { },
                token).ConfigureAwait(false);
        }

        if (extracted.Count != expectedObjects.Count)
        {
            foreach (string expectedHash in expectedObjects.Keys)
            {
                if (!extracted.Contains(expectedHash))
                {
                    throw new InvalidDataException($"Bundle '{bundleId}' is missing expected object '{expectedHash}'.");
                }
            }
        }
    }

    internal static Uri ResolveFileUri(
        Uri channelUri,
        string rawFileUrl,
        bool isLocalChannel,
        string? localManifestRoot)
    {
        if (Uri.TryCreate(rawFileUrl, UriKind.Absolute, out Uri? absoluteUri))
        {
            if (!SafePaths.IsValidUriScheme(absoluteUri, allowFile: isLocalChannel))
            {
                throw new InvalidDataException(
                    $"Disallowed file URL scheme '{absoluteUri.Scheme}' for channel '{channelUri.Scheme}'.");
            }

            if (string.Equals(absoluteUri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
            {
                FileSystemSafety.EnsureLocalFileSafe(absoluteUri.LocalPath, localManifestRoot);
            }

            return absoluteUri;
        }

        if (rawFileUrl.Contains('\\', StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Manifest file URL contains backslash: '{rawFileUrl}'.");
        }

        if (!Uri.TryCreate(channelUri, rawFileUrl, out Uri? combined)
            || !SafePaths.IsValidUriScheme(combined, allowFile: isLocalChannel))
        {
            throw new InvalidDataException($"Invalid relative file URL '{rawFileUrl}'.");
        }

        if (string.Equals(combined.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            FileSystemSafety.EnsureLocalFileSafe(combined.LocalPath, localManifestRoot);
        }

        return combined;
    }

    internal static async Task<(byte[] Bytes, Uri EffectiveBaseUri)> FetchManifestAsync(
        HttpClient httpClient,
        Uri uri,
        bool allowFileUri,
        string? localFileRoot,
        int maxBytes,
        CancellationToken token)
    {
        if (string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            if (!allowFileUri)
            {
                throw new InvalidDataException("file:// URI is not permitted in this context.");
            }

            string localPath = Path.GetFullPath(uri.LocalPath);
            FileSystemSafety.EnsureLocalFileSafe(localPath, localFileRoot);

            var info = new FileInfo(localPath);
            if (!info.Exists)
            {
                throw new FileNotFoundException($"Manifest file not found: '{localPath}'.", localPath);
            }

            if (info.Length > maxBytes)
            {
                throw new InvalidDataException($"File '{localPath}' exceeds maximum allowed size ({maxBytes} bytes).");
            }

            byte[] bytes = await File.ReadAllBytesAsync(localPath, token).ConfigureAwait(false);
            return (bytes, uri);
        }

        return await ExecuteWithRetryAsync(async attemptToken =>
        {
            (HttpResponseMessage response, Uri effectiveBaseUri) =
                await SendGetWithSafeRedirectsAsync(httpClient, uri, pinSameHostReleaseBase: true, attemptToken).ConfigureAwait(false);
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpStatusException(response.StatusCode, $"Failed to fetch '{uri}': HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
                }

                await using Stream stream = await response.Content.ReadAsStreamAsync(attemptToken).ConfigureAwait(false);
                using var ms = new MemoryStream();
                var buffer = new byte[StreamBufferSize];
                long total = 0;

                while (true)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), attemptToken).ConfigureAwait(false);
                    KeepAlive();
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > maxBytes)
                    {
                        throw new InvalidDataException($"Downloaded response from '{uri}' exceeds maximum allowed size ({maxBytes} bytes).");
                    }

                    ms.Write(buffer, 0, read);
                }

                return (ms.ToArray(), effectiveBaseUri);
            }
        }, token).ConfigureAwait(false);
    }

    internal static async Task DownloadAndVerifyObjectAsync(
        HttpClient httpClient,
        Uri uri,
        string stagedPath,
        string expectedSha256,
        long expectedSize,
        bool allowFileUri,
        string? localFileRoot,
        Action<long> onBytesRead,
        CancellationToken token)
    {
        if (string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            if (!allowFileUri)
            {
                throw new InvalidDataException("file:// URI is not permitted for an HTTPS channel.");
            }

            string localPath = Path.GetFullPath(uri.LocalPath);
            FileSystemSafety.EnsureLocalFileSafe(localPath, localFileRoot);

            await using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize, useAsync: true);
            await WriteAndVerifyStreamAsync(source, stagedPath, expectedSha256, expectedSize, onBytesRead, token).ConfigureAwait(false);
            return;
        }

        long highestLength = 0;
        await ExecuteWithRetryAsync(async attemptToken =>
        {
            await DownloadResumableAsync(httpClient, uri, stagedPath, expectedSha256, expectedSize, total =>
            {
                highestLength = Math.Max(highestLength, total);
                onBytesRead(total);
            }, attemptToken).ConfigureAwait(false);
            return true;
        }, token, () => highestLength).ConfigureAwait(false);
    }

    /// <summary>
    /// One download attempt. Continues a partial <paramref name="partialPath"/> with an HTTP range request
    /// and leaves it in place on network errors or cancellation; a file that fails verification is deleted.
    /// </summary>
    private static async Task DownloadResumableAsync(
        HttpClient httpClient,
        Uri uri,
        string partialPath,
        string expectedSha256,
        long expectedSize,
        Action<long> onBytesRead,
        CancellationToken token)
    {
        var buffer = new byte[StreamBufferSize];
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var dest = new FileStream(partialPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, StreamBufferSize, useAsync: true);
        if (dest.Length > expectedSize)
        {
            dest.SetLength(0);
        }

        int read;
        while ((read = await dest.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            KeepAlive();
        }

        long total = dest.Position;
        bool resumed = total > 0;

        if (total < expectedSize)
        {
            (HttpResponseMessage response, _) = await SendGetWithSafeRedirectsAsync(
                httpClient, uri, pinSameHostReleaseBase: false, token, resumed ? total : null).ConfigureAwait(false);
            using (response)
            {
                bool continues = resumed
                    && response.StatusCode == HttpStatusCode.PartialContent
                    && response.Content.Headers.ContentRange?.From == total;
                if (resumed && !continues)
                {
                    // The server sent the whole file or refused the range: start this file over.
                    dest.SetLength(0);
                    dest.Position = 0;
                    hasher.GetHashAndReset();
                    total = 0;
                    resumed = false;
                    if (response.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        throw new IOException($"The server did not continue the download of '{uri}'.");
                    }
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpStatusException(response.StatusCode, $"Failed to download '{uri}': HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
                }

                await using Stream source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    KeepAlive();
                    total += read;
                    if (total > expectedSize)
                    {
                        dest.SetLength(0);
                        throw new InvalidDataException($"Object exceeded expected size of {expectedSize} bytes.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    await dest.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    onBytesRead(total);
                }
            }

            await dest.FlushAsync(token).ConfigureAwait(false);
        }

        if (total != expectedSize)
        {
            throw new IOException($"The download of '{uri}' ended early ({total} of {expectedSize} bytes).");
        }

        string actualHash = Convert.ToHexStringLower(hasher.GetHashAndReset());
        if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            dest.SetLength(0);
            string message = $"Object SHA-256 mismatch (expected {expectedSha256}, got {actualHash}).";
            // A damaged partial file is worth one clean retry; a bad complete download is not.
            throw resumed ? new IOException(message) : new InvalidDataException(message);
        }
    }

    private static async Task WriteAndVerifyStreamAsync(
        Stream source,
        string stagedPath,
        string expectedSha256,
        long expectedSize,
        Action<long> onBytesRead,
        CancellationToken token)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[StreamBufferSize];
        long total = 0;

        try
        {
            await using (var dest = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true))
            {
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
                    KeepAlive();
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > expectedSize)
                    {
                        throw new InvalidDataException($"Object exceeded expected size of {expectedSize} bytes.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    await dest.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    onBytesRead(total);
                }

                await dest.FlushAsync(token).ConfigureAwait(false);
            }

            if (total != expectedSize)
            {
                throw new InvalidDataException($"Object size mismatch (expected {expectedSize} bytes, got {total}).");
            }

            string actualHash = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Object SHA-256 mismatch (expected {expectedSha256}, got {actualHash}).");
            }
        }
        catch
        {
            FileSystemSafety.TryDeleteFile(stagedPath);
            throw;
        }
    }

    private static async Task<(HttpResponseMessage Response, Uri EffectiveBaseUri)> SendGetWithSafeRedirectsAsync(
        HttpClient httpClient,
        Uri initialUri,
        bool pinSameHostReleaseBase,
        CancellationToken token,
        long? rangeFrom = null)
    {
        Uri current = initialUri;
        Uri effectiveBaseUri = initialUri;
        string initialFileName = GetLastPathSegment(initialUri);

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!string.Equals(current.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Refusing non-HTTPS request or redirect to '{current.Scheme}'.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (rangeFrom is { } from)
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, null);
            }

            HttpResponseMessage response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);

            if (!IsRedirectStatus(response.StatusCode))
            {
                return (response, effectiveBaseUri);
            }

            Uri? location = response.Headers.Location;
            response.Dispose();

            if (location == null)
            {
                throw new HttpRequestException($"Redirect response from '{current}' had no Location header.");
            }

            Uri nextUri = location.IsAbsoluteUri ? location : new Uri(current, location);
            if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Refusing insecure redirect from HTTPS to '{nextUri.Scheme}'.");
            }

            // Pin /releases/latest/download/<manifest> redirects to the concrete same-host tag URL
            // (e.g. /releases/download/v7.12.1/<manifest>) without using cross-host CDN URLs as base.
            if (pinSameHostReleaseBase
                && string.Equals(nextUri.Host, initialUri.Host, StringComparison.OrdinalIgnoreCase)
                && nextUri.Port == initialUri.Port
                && !string.IsNullOrEmpty(initialFileName)
                && string.Equals(GetLastPathSegment(nextUri), initialFileName, StringComparison.Ordinal))
            {
                effectiveBaseUri = new UriBuilder(nextUri) { Query = string.Empty, Fragment = string.Empty }.Uri;
            }

            current = nextUri;
        }

        throw new HttpRequestException($"Too many redirects while fetching '{initialUri}'.");
    }

    private static string GetLastPathSegment(Uri uri)
    {
        string path = uri.AbsolutePath;
        int slash = path.LastIndexOf('/');
        return slash >= 0 ? path.Substring(slash + 1) : path;
    }

    private static bool IsRedirectStatus(HttpStatusCode status)
    {
        return status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
    }

    private static bool IsTransientStatus(HttpStatusCode status)
    {
        return status is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;
    }

    private static async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken callerToken,
        Func<long>? bytesReceived = null)
    {
        Exception? lastError = null;
        long lastBytes = 0;

        for (int attempt = 1; attempt <= MaxHttpAttempts; attempt++)
        {
            callerToken.ThrowIfCancellationRequested();

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            attemptCts.CancelAfter(HttpAttemptTimeout);
            CurrentAttempt.Value = attemptCts;

            try
            {
                return await operation(attemptCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpStatusException ex) when (!IsTransientStatus(ex.StatusCode))
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or HttpStatusException or TaskCanceledException or OperationCanceledException or IOException)
            {
                lastError = ex;
                // A connection that keeps dropping but still moves forward gets its attempts back.
                if (bytesReceived?.Invoke() is { } bytes && bytes > lastBytes)
                {
                    lastBytes = bytes;
                    attempt = 1;
                }

                if (attempt == MaxHttpAttempts)
                {
                    break;
                }

                int baseMs = 400 * (1 << (attempt - 1));
                int jitterMs = Random.Shared.Next(0, 250);
                await Task.Delay(TimeSpan.FromMilliseconds(baseMs + jitterMs), callerToken).ConfigureAwait(false);
            }
        }

        throw lastError ?? new HttpRequestException("Download failed after retries.");
    }

    private static async Task CopyFileFlushAsync(string sourcePath, string destPath, CancellationToken token)
    {
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize, useAsync: true);
        await using var dest = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true);
        await source.CopyToAsync(dest, StreamBufferSize, token).ConfigureAwait(false);
        await dest.FlushAsync(token).ConfigureAwait(false);
    }

    private static string? GetRelativeParent(string relativePath)
    {
        int lastSlash = relativePath.LastIndexOf('/');
        return lastSlash <= 0 ? null : relativePath.Substring(0, lastSlash);
    }

    private static void Report(IProgress<LaunchProgress>? progress, string message, double? fraction)
    {
        if (progress == null)
        {
            return;
        }

        double? clamped = fraction.HasValue ? Math.Clamp(fraction.Value, 0.0, 1.0) : null;
        progress.Report(new LaunchProgress(message, clamped));
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = HttpConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MeowcraftingLauncher/1.0");
        return client;
    }

    private sealed class PlannedBundleDownload
    {
        public PlannedBundleDownload(ManifestBundle bundle, Uri uri)
        {
            Bundle = bundle;
            Uri = uri;
        }

        public ManifestBundle Bundle { get; }
        public Uri Uri { get; }
        public Dictionary<string, long> ExpectedObjects { get; } = new(StringComparer.Ordinal);
    }

    private sealed class PlannedDownload
    {
        public PlannedDownload(string sha256, long size, Uri uri, string sampleRelativePath)
        {
            Sha256 = sha256;
            Size = size;
            Uri = uri;
            SampleRelativePath = sampleRelativePath;
        }

        public string Sha256 { get; }
        public long Size { get; }
        public Uri Uri { get; }
        public string SampleRelativePath { get; }
    }

    private sealed class PlannedInstall
    {
        public PlannedInstall(string relativePath, string targetFullPath, string sha256, long size, bool isSeed)
        {
            RelativePath = relativePath;
            TargetFullPath = targetFullPath;
            Sha256 = sha256;
            Size = size;
            IsSeed = isSeed;
        }

        public string RelativePath { get; }
        public string TargetFullPath { get; }
        public string Sha256 { get; }
        public long Size { get; }
        public bool IsSeed { get; }
    }

    private sealed class HttpStatusException : HttpRequestException
    {
        public HttpStatusException(HttpStatusCode statusCode, string message)
            : base(message, null, statusCode)
        {
            StatusCode = statusCode;
        }

        public new HttpStatusCode StatusCode { get; }
    }
}

/// <summary>Another launcher process is installing or updating the same game folder.</summary>
public sealed class PackLockedException(Exception inner)
    : IOException("Another Meowcrafting window is already installing or updating the game.", inner);
