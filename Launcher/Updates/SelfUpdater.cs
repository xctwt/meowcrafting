#nullable enable

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Meowcrafting.Updates;

namespace Meowcrafting;

/// <summary>Outcome of checking for and staging a launcher self-update.</summary>
public enum SelfUpdateStatus
{
    /// <summary>No newer launcher update is advertised for this version.</summary>
    NotNeeded,

    /// <summary>A newer launcher binary is downloaded, verified, and staged as <c>&lt;exe&gt;.new</c>.</summary>
    Ready,

    /// <summary>Self-update was skipped (dev build, opt-out env var, unsupported platform, read-only directory, or cancelled).</summary>
    Skipped,

    /// <summary>Checking, verifying, or downloading the update failed.</summary>
    Failed,
}

/// <summary>
/// Result returned by <see cref="SelfUpdater.DownloadAsync(CancellationToken)"/>.
/// When <see cref="Status"/> is <see cref="SelfUpdateStatus.Ready"/>, <see cref="Version"/> contains the staged version.
/// </summary>
public sealed record SelfUpdateCheck(SelfUpdateStatus Status, string? Version = null, string? Error = null);

/// <summary>
/// Background two-phase self-updater for published single-file launcher binaries.
/// <para>
/// Contract for callers (e.g. <c>MainWindow</c>):
/// <list type="number">
///   <item>Call <see cref="CleanupOldBinary"/> once early during startup (already called in <c>Program.Main</c>).</item>
///   <item>After the main window opens, call <see cref="DownloadAsync(CancellationToken)"/> in the background.
///         It never touches the running executable and never throws; it stages a verified <c>&lt;exe&gt;.new</c>.</item>
///   <item>When <see cref="SelfUpdateCheck.Status"/> is <see cref="SelfUpdateStatus.Ready"/>, offer a Restart button.
///         Only when the user clicks Restart (and the launcher is idle) call <see cref="ApplyStagedAndRestart"/>.
///         If it returns <see langword="true"/>, the new binary has been started and the caller must shut the app down.
///         If it returns <see langword="false"/>, the current binary was left intact and the app should keep running.</item>
/// </list>
/// </para>
/// </summary>
public static class SelfUpdater
{
    private const long MaxLauncherBytes = 512L * 1024 * 1024;
    private const string DisableEnvVar = "MEOWCRAFTING_NO_SELF_UPDATE";
    private const string OldSuffix = ".old";
    private const string NewSuffix = ".new";

    private static readonly object StateLock = new();
    private static StagedUpdate? _staged;

    /// <summary>
    /// Deletes a leftover <c>&lt;exe&gt;.old</c> binary next to the running executable.
    /// Any existing <c>&lt;exe&gt;.new</c> is intentionally left in place to be reused or replaced by <see cref="DownloadAsync(CancellationToken)"/>.
    /// Ignores all errors.
    /// </summary>
    public static void CleanupOldBinary()
    {
        try
        {
            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(processPath))
            {
                return;
            }

            string oldPath = Path.GetFullPath(processPath) + OldSuffix;
            if (!File.Exists(oldPath))
            {
                return;
            }

            var info = new FileInfo(oldPath);
            if (FileSystemSafety.IsReparsePointOrSymlink(info))
            {
                return;
            }

            File.Delete(oldPath);
            GameLog.Info($"Removed old launcher binary '{Path.GetFileName(oldPath)}'.");
        }
        catch
        {
            // Expected if the previous process is still exiting or the folder is read-only.
        }
    }

    /// <summary>
    /// Fetches and verifies the signed release manifest using the embedded public key, compares versions,
    /// and stages a newer launcher binary next to the running executable as <c>&lt;exe&gt;.new</c>.
    /// Reuses an already staged <c>&lt;exe&gt;.new</c> if its size and SHA-256 match the verified manifest.
    /// Never modifies the running executable and never throws.
    /// </summary>
    public static Task<SelfUpdateCheck> DownloadAsync(CancellationToken token)
    {
        try
        {
            var channel = ChannelConfig.Load();
            return DownloadAsync(channel.ManifestUrl, channel.PublicKeyPem, token);
        }
        catch (Exception ex)
        {
            GameLog.Info($"Self-update failed to load channel config: {ex.Message}");
            return Task.FromResult(new SelfUpdateCheck(SelfUpdateStatus.Failed, Error: ex.Message));
        }
    }

    /// <summary>
    /// Explicit-manifest overload used by <see cref="DownloadAsync(CancellationToken)"/> and the hidden
    /// <c>--self-update-test</c> CLI mode. No environment variable may override <paramref name="publicKeyPem"/>.
    /// </summary>
    internal static async Task<SelfUpdateCheck> DownloadAsync(
        string manifestUrl,
        string publicKeyPem,
        CancellationToken token)
    {
        string? tempPath = null;
        try
        {
            if (!IsSingleFilePublish(out string? exePath))
            {
                GameLog.Info("Self-update skipped: not running as a published single-file executable.");
                return new SelfUpdateCheck(SelfUpdateStatus.Skipped);
            }

            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DisableEnvVar)))
            {
                GameLog.Info($"Self-update skipped: {DisableEnvVar} is set.");
                return new SelfUpdateCheck(SelfUpdateStatus.Skipped);
            }

            string? rid = GetCurrentRid();
            if (rid is null)
            {
                GameLog.Info($"Self-update skipped: unsupported runtime ({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}).");
                return new SelfUpdateCheck(SelfUpdateStatus.Skipped);
            }

            if (string.IsNullOrWhiteSpace(manifestUrl) || string.IsNullOrWhiteSpace(publicKeyPem))
            {
                GameLog.Info("Self-update skipped: manifest URL or public key is missing.");
                return new SelfUpdateCheck(SelfUpdateStatus.Skipped);
            }

            if (!Uri.TryCreate(manifestUrl, UriKind.Absolute, out Uri? channelUri)
                || !SafePaths.IsValidUriScheme(channelUri, allowFile: true))
            {
                GameLog.Info("Self-update failed: manifest URL must be an absolute HTTPS or file:// URL.");
                return new SelfUpdateCheck(SelfUpdateStatus.Failed, Error: "Invalid manifest URL scheme.");
            }

            bool isLocalChannel = string.Equals(channelUri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase);
            string? localManifestRoot = null;
            if (isLocalChannel)
            {
                string manifestLocalPath = Path.GetFullPath(channelUri.LocalPath);
                localManifestRoot = Path.GetDirectoryName(manifestLocalPath)
                    ?? throw new InvalidDataException($"Cannot determine directory of local manifest '{manifestLocalPath}'.");
            }

            token.ThrowIfCancellationRequested();

            (byte[] envelopeBytes, Uri assetBaseUri) = await PackUpdater.FetchManifestAsync(
                PackUpdater.SharedHttpClient,
                channelUri,
                allowFileUri: isLocalChannel,
                localFileRoot: localManifestRoot,
                maxBytes: ManifestCrypto.MaxEnvelopeBytes,
                token: token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            (PackManifest manifest, _, _) = ManifestCrypto.VerifyAndParseEnvelope(envelopeBytes, publicKeyPem);

            LauncherRelease? launcher = manifest.Launcher;
            if (launcher is null || launcher.Builds is null || launcher.Builds.Count == 0)
            {
                ClearStaged();
                GameLog.Info("Self-update: manifest has no launcher release.");
                return new SelfUpdateCheck(SelfUpdateStatus.NotNeeded);
            }

            if (!TryParseReleaseVersion(launcher.Version, out Version remoteVersion))
            {
                ClearStaged();
                GameLog.Info($"Self-update failed: invalid launcher version '{launcher.Version}' in manifest.");
                return new SelfUpdateCheck(SelfUpdateStatus.Failed, Error: $"Invalid launcher version '{launcher.Version}'.");
            }

            Version currentVersion = GetCurrentVersion();
            if (remoteVersion <= currentVersion)
            {
                ClearStaged();
                GameLog.Info($"Self-update: up to date (running {FormatVersion(currentVersion)}, latest {launcher.Version}).");
                return new SelfUpdateCheck(SelfUpdateStatus.NotNeeded);
            }

            LauncherBuild? build = launcher.Builds.FirstOrDefault(b =>
                b is not null && string.Equals(b.Rid, rid, StringComparison.OrdinalIgnoreCase));
            if (build is null)
            {
                GameLog.Info($"Self-update skipped: no build for '{rid}' in launcher release {launcher.Version}.");
                return new SelfUpdateCheck(SelfUpdateStatus.Skipped);
            }

            string expectedSha256 = Hashing.NormalizeSha256Hex(build.Sha256);
            if (build.Size <= 0 || build.Size > MaxLauncherBytes)
            {
                throw new InvalidDataException($"Launcher build size {build.Size} is out of bounds (1..{MaxLauncherBytes}).");
            }

            if (string.IsNullOrWhiteSpace(build.Url))
            {
                throw new InvalidDataException($"Launcher build for '{rid}' is missing url.");
            }

            Uri buildUri = PackUpdater.ResolveFileUri(assetBaseUri, build.Url, isLocalChannel, localManifestRoot);

            string exeDir = Path.GetDirectoryName(exePath)
                ?? throw new IOException($"Cannot determine directory of executable '{exePath}'.");
            string newPath = exePath + NewSuffix;

            if (!IsDirectoryWritable(exeDir))
            {
                GameLog.Info($"Self-update skipped: launcher directory '{exeDir}' is not writable.");
                return new SelfUpdateCheck(SelfUpdateStatus.Skipped);
            }

            FileSystemSafety.EnsureDirectoryNotSymlink(exeDir);
            FileSystemSafety.EnsureFileNotSymlink(exePath);
            FileSystemSafety.EnsureFileNotSymlink(newPath);

            // Reuse an already staged <exe>.new if its size and SHA-256 match the verified manifest.
            if (File.Exists(newPath))
            {
                var existingInfo = new FileInfo(newPath);
                if (existingInfo.Length == build.Size)
                {
                    (string existingHash, _) = await Hashing.ComputeFileSha256Async(newPath, token).ConfigureAwait(false);
                    if (string.Equals(existingHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        EnsureExecutable(newPath);
                        SetStaged(new StagedUpdate(launcher.Version, exePath, newPath, expectedSha256, build.Size));
                        GameLog.Info($"Self-update: launcher {launcher.Version} ({rid}) is already staged and verified; reusing.");
                        return new SelfUpdateCheck(SelfUpdateStatus.Ready, Version: launcher.Version);
                    }
                }

                GameLog.Info($"Self-update: discarding stale staged binary '{Path.GetFileName(newPath)}'.");
                FileSystemSafety.TryDeleteFile(newPath);
            }

            GameLog.Info($"Self-update: downloading launcher {launcher.Version} ({rid}, {build.Size} bytes)...");
            tempPath = $"{exePath}.{Guid.NewGuid():N}.mc_new_tmp";

            await PackUpdater.DownloadAndVerifyObjectAsync(
                PackUpdater.SharedHttpClient,
                buildUri,
                tempPath,
                expectedSha256,
                build.Size,
                allowFileUri: isLocalChannel,
                localFileRoot: localManifestRoot,
                onBytesRead: static _ => { },
                token: token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            EnsureExecutable(tempPath);
            File.Move(tempPath, newPath, overwrite: true);
            tempPath = null;

            SetStaged(new StagedUpdate(launcher.Version, exePath, newPath, expectedSha256, build.Size));
            GameLog.Info($"Self-update: launcher {launcher.Version} ({rid}) staged and ready to install on restart.");
            return new SelfUpdateCheck(SelfUpdateStatus.Ready, Version: launcher.Version);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            GameLog.Info("Self-update cancelled.");
            return new SelfUpdateCheck(SelfUpdateStatus.Skipped);
        }
        catch (UnauthorizedAccessException ex)
        {
            GameLog.Info($"Self-update skipped: insufficient permissions ({ex.Message}).");
            return new SelfUpdateCheck(SelfUpdateStatus.Skipped);
        }
        catch (Exception ex)
        {
            GameLog.Info($"Self-update failed: {ex.GetType().Name}: {ex.Message}");
            return new SelfUpdateCheck(SelfUpdateStatus.Failed, Error: ex.Message);
        }
        finally
        {
            if (tempPath is not null)
            {
                FileSystemSafety.TryDeleteFile(tempPath);
            }
        }
    }

    /// <summary>
    /// Installs the update staged by <see cref="DownloadAsync(CancellationToken)"/> and starts the new binary
    /// with the same command-line arguments.
    /// <para>
    /// Re-verifies the staged file's size and SHA-256 against the verified manifest values kept in memory,
    /// moves the running executable to <c>&lt;exe&gt;.old</c>, moves <c>&lt;exe&gt;.new</c> into place,
    /// and rolls back on any failure. When this method returns <see langword="true"/>, the caller must shut down the app.
    /// When it returns <see langword="false"/>, the current version remains in place and the app should keep running.
    /// </para>
    /// </summary>
    public static bool ApplyStagedAndRestart()
    {
        StagedUpdate? staged;
        lock (StateLock)
        {
            staged = _staged;
        }

        if (staged is null)
        {
            GameLog.Info("Self-update apply aborted: no staged update in memory.");
            return false;
        }

        string exePath = staged.ExePath;
        string stagedPath = staged.StagedPath;
        string oldPath = exePath + OldSuffix;
        bool movedRunningToOld = false;
        bool movedNewToExe = false;

        try
        {
            string exeDir = Path.GetDirectoryName(exePath)
                ?? throw new IOException($"Cannot determine directory of executable '{exePath}'.");

            FileSystemSafety.EnsureDirectoryNotSymlink(exeDir);
            FileSystemSafety.EnsureFileNotSymlink(exePath);
            FileSystemSafety.EnsureFileNotSymlink(stagedPath);
            FileSystemSafety.EnsureFileNotSymlink(oldPath);

            if (!File.Exists(stagedPath))
            {
                GameLog.Info($"Self-update apply aborted: staged file '{stagedPath}' is missing.");
                ClearStaged();
                return false;
            }

            var info = new FileInfo(stagedPath);
            if (info.Length != staged.Size)
            {
                GameLog.Info($"Self-update apply aborted: staged file size mismatch (expected {staged.Size}, got {info.Length}).");
                ClearStaged();
                return false;
            }

            string actualHash = ComputeFileSha256Hex(stagedPath);
            if (!string.Equals(actualHash, staged.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                GameLog.Info($"Self-update apply aborted: staged file SHA-256 mismatch (expected {staged.Sha256}, got {actualHash}).");
                ClearStaged();
                return false;
            }

            EnsureExecutable(stagedPath);

            if (File.Exists(oldPath))
            {
                File.Delete(oldPath);
            }

            File.Move(exePath, oldPath, overwrite: false);
            movedRunningToOld = true;

            File.Move(stagedPath, exePath, overwrite: false);
            movedNewToExe = true;

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = false,
            };

            string[] cmdArgs = Environment.GetCommandLineArgs();
            for (int i = 1; i < cmdArgs.Length; i++)
            {
                startInfo.ArgumentList.Add(cmdArgs[i]);
            }

            using Process? started = Process.Start(startInfo);
            if (started is null)
            {
                throw new InvalidOperationException("Process.Start returned null.");
            }

            ClearStaged();
            GameLog.Info($"Self-update: installed launcher {staged.Version} and started replacement process (pid {started.Id}).");
            return true;
        }
        catch (Exception ex)
        {
            GameLog.Info($"Self-update apply failed: {ex.GetType().Name}: {ex.Message}");
            Rollback(exePath, stagedPath, oldPath, movedRunningToOld, movedNewToExe);
            return false;
        }
    }

    internal static Version GetCurrentVersion()
    {
        Version? v = typeof(SelfUpdater).Assembly.GetName().Version;
        if (v is null)
        {
            return new Version(0, 0, 0, 0);
        }

        return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
    }

    internal static string FormatVersion(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    internal static bool TryParseReleaseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        string[] parts = raw.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        Span<int> nums = stackalloc int[3];
        for (int i = 0; i < 3; i++)
        {
            if (parts[i].Length == 0 || !parts[i].All(char.IsAsciiDigit))
            {
                return false;
            }

            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i]))
            {
                return false;
            }
        }

        version = new Version(nums[0], nums[1], nums[2], 0);
        return true;
    }

    internal static string? GetCurrentRid()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            return "win-x64";
        }

        if (OperatingSystem.IsLinux())
        {
            return "linux-x64";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "osx-x64";
        }

        return null;
    }

    private static bool IsSingleFilePublish([NotNullWhen(true)] out string? exePath)
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath))
        {
            exePath = null;
            return false;
        }

        if (!string.IsNullOrEmpty(typeof(SelfUpdater).Assembly.Location))
        {
            exePath = null;
            return false;
        }

        exePath = Path.GetFullPath(processPath);
        return true;
    }

    private static bool IsDirectoryWritable(string dirPath)
    {
        try
        {
            string probePath = Path.Combine(dirPath, $".meowcrafting-write-probe-{Guid.NewGuid():N}");
            using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static void EnsureExecutable(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const UnixFileMode Mode755 =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(filePath, Mode755);
    }

    private static string ComputeFileSha256Hex(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    private static void Rollback(
        string exePath,
        string stagedPath,
        string oldPath,
        bool movedRunningToOld,
        bool movedNewToExe)
    {
        try
        {
            if (movedNewToExe && File.Exists(exePath) && !File.Exists(stagedPath))
            {
                File.Move(exePath, stagedPath, overwrite: false);
            }

            if (movedRunningToOld && File.Exists(oldPath) && !File.Exists(exePath))
            {
                File.Move(oldPath, exePath, overwrite: false);
                GameLog.Info("Self-update rollback restored the original launcher binary.");
            }
        }
        catch (Exception rollbackEx)
        {
            GameLog.Info($"Self-update rollback failed: {rollbackEx.GetType().Name}: {rollbackEx.Message}");
        }
    }

    private static void SetStaged(StagedUpdate staged)
    {
        lock (StateLock)
        {
            _staged = staged;
        }
    }

    private static void ClearStaged()
    {
        lock (StateLock)
        {
            _staged = null;
        }
    }

    private sealed record StagedUpdate(string Version, string ExePath, string StagedPath, string Sha256, long Size);
}

/// <summary>
/// Hidden CLI test mode mirroring <c>--verify-install</c>:
/// <c>Meowcrafting --self-update-test &lt;manifestUrl&gt; &lt;publicKeyPemFile&gt; [--no-restart] [--log &lt;file&gt;]</c>.
/// Exercises both <see cref="SelfUpdater.DownloadAsync(string, string, CancellationToken)"/> and
/// <see cref="SelfUpdater.ApplyStagedAndRestart"/> against an explicit manifest URL and public key file
/// without writing to <c>%LOCALAPPDATA%\Meowcrafting</c>.
/// </summary>
internal static class SelfUpdateTest
{
    public static async Task<int> Run(string[] args)
    {
        GameLog.DisableFileOutput = true;

        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: --self-update-test <manifestUrl> <publicKeyPemFile> [--no-restart] [--log <file>]");
            return 2;
        }

        string manifestUrl = args[1];
        string publicKeyPemFile = args[2];
        bool noRestart = false;
        string? logFile = null;

        for (int i = 3; i < args.Length; i++)
        {
            if (args[i] == "--no-restart")
            {
                noRestart = true;
            }
            else if (args[i] == "--log" && i + 1 < args.Length)
            {
                logFile = args[++i];
            }
        }

        object logLock = new();
        void Emit(string line)
        {
            Console.WriteLine(line);
            if (string.IsNullOrEmpty(logFile))
            {
                return;
            }

            lock (logLock)
            {
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        using var fs = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        using var writer = new StreamWriter(fs);
                        writer.WriteLine(line);
                        return;
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(15);
                    }
                }
            }
        }

        GameLog.LineAdded += Emit;

        try
        {
            string version = SelfUpdater.FormatVersion(SelfUpdater.GetCurrentVersion());
            Emit($"[pid {Environment.ProcessId}] VERSION: {version}");

            string publicKeyPem = await File.ReadAllTextAsync(publicKeyPemFile).ConfigureAwait(false);
            SelfUpdateCheck check = await SelfUpdater.DownloadAsync(manifestUrl, publicKeyPem, CancellationToken.None).ConfigureAwait(false);
            string detail = string.Join(" ", new[] { check.Status.ToString(), check.Version, check.Error }.Where(s => !string.IsNullOrEmpty(s)));
            Emit($"[pid {Environment.ProcessId}] DOWNLOAD: {detail}");

            if (check.Status == SelfUpdateStatus.Failed)
            {
                return 1;
            }

            if (check.Status == SelfUpdateStatus.Ready && !noRestart)
            {
                bool restarted = SelfUpdater.ApplyStagedAndRestart();
                Emit($"[pid {Environment.ProcessId}] APPLY: {restarted}");
                return restarted ? 0 : 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            Emit($"[pid {Environment.ProcessId}] ERROR: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            GameLog.LineAdded -= Emit;
        }
    }
}
