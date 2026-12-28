using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CmlLib.Core.Rules;

namespace Meowcrafting;

internal static class Java8Runtime
{
    private const string MarkerFileName = ".meowcrafting-java8.json";
    private const string AdoptiumEndpointFormat =
        "https://api.adoptium.net/v3/assets/latest/8/hotspot?os={0}&architecture=x64&image_type=jre&vendor=eclipse";
    // Temurin has no Java 8 for Apple Silicon; Azul Zulu does (Prism uses it too).
    private const string AzulArm64Endpoint =
        "https://api.azul.com/metadata/v1/zulu/packages/?java_version=8&os=macos&arch=aarch64&archive_type=tar.gz" +
        "&java_package_type=jre&javafx_bundled=false&latest=true&release_status=ga&availability_types=CA" +
        "&include_fields=sha256_hash,size&page_size=1";

    internal sealed record PlatformInfo(
        string Key,
        string AdoptiumOs,
        string ExpectedExtension,
        string LauncherOsName,
        bool RequiresRosetta,
        bool NativeArm64 = false);

    private sealed record RuntimeMarker(string Platform, string Version, string Executable);

    private sealed record AdoptiumPackage(string Url, long Size, string Sha256, string Version);

    /// <param name="preferNativeArm64">On Apple Silicon, run arm64 Java with arm64 LWJGL natives instead of x64 under Rosetta.</param>
    internal static PlatformInfo DetectPlatform(bool preferNativeArm64 = false)
    {
        var arch = RuntimeInformation.OSArchitecture;

        if (OperatingSystem.IsWindows())
        {
            if (arch is Architecture.X64 or Architecture.Arm64)
            {
                return new PlatformInfo("windows-x64", "windows", ".zip", LauncherOSRule.Windows, false);
            }

            throw new PlatformNotSupportedException($"Windows architecture '{arch}' is not supported for Minecraft 1.7.10.");
        }

        if (OperatingSystem.IsLinux())
        {
            if (arch == Architecture.X64)
            {
                return new PlatformInfo("linux-x64", "linux", ".tar.gz", LauncherOSRule.Linux, false);
            }

            throw new PlatformNotSupportedException($"Linux architecture '{arch}' is not supported for Minecraft 1.7.10.");
        }

        if (OperatingSystem.IsMacOS())
        {
            // Check the hardware, not the process: this launcher is x64 and runs under Rosetta.
            if (IsAppleSilicon())
            {
                return preferNativeArm64
                    ? new PlatformInfo("mac-arm64", "mac", ".tar.gz", LauncherOSRule.OSX, false, NativeArm64: true)
                    : CreateMacPlatform(requiresRosetta: true);
            }

            if (arch == Architecture.X64)
            {
                return CreateMacPlatform(requiresRosetta: false);
            }

            throw new PlatformNotSupportedException($"macOS architecture '{arch}' is not supported for Minecraft 1.7.10.");
        }

        throw new PlatformNotSupportedException("This operating system is not supported for Minecraft 1.7.10.");
    }

    /// <summary>True on an Apple Silicon Mac, including when this process runs under Rosetta.</summary>
    internal static bool IsAppleSilicon()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (RuntimeInformation.OSArchitecture == Architecture.Arm64) return true;
        try
        {
            int value = 0;
            nint size = sizeof(int);
            return sysctlbyname("hw.optional.arm64", ref value, ref size, 0, 0) == 0 && value == 1;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "sysctlbyname")]
    private static extern int sysctlbyname(string name, ref int oldp, ref nint oldlenp, nint newp, nint newlen);

    private static PlatformInfo CreateMacPlatform(bool requiresRosetta) =>
        new("mac-x64", "mac", ".tar.gz", LauncherOSRule.OSX, requiresRosetta);

    internal static RulesEvaluatorContext CreateRulesContext(PlatformInfo platform)
    {
        // Always evaluate as 64-bit x64 so Minecraft 1.7.10 selects x64 LWJGL 2 natives
        // (including under Rosetta 2 on Apple Silicon Macs and WOW64 on Windows ARM64).
        var osRule = new LauncherOSRule
        {
            Name = platform.LauncherOsName,
            Arch = "64",
            Version = LauncherOSRule.Current.Version
        };
        return new RulesEvaluatorContext(osRule);
    }

    internal static async Task<string> EnsureAsync(
        string root,
        HttpClient httpClient,
        PlatformInfo platform,
        Action<string, double?> report,
        CancellationToken token,
        bool reinstall = false)
    {
        token.ThrowIfCancellationRequested();

        if (platform.RequiresRosetta && !IsRosettaAvailable())
        {
            throw new InvalidOperationException(
                "Rosetta 2 is required on Apple Silicon Macs to run Minecraft 1.7.10. " +
                "Install it by running 'softwareupdate --install-rosetta' in Terminal and try again.");
        }

        var runtimeBase = Path.Combine(root, "runtime");
        // Separate folder for arm64 so switching back to Rosetta keeps the x64 Java.
        var installDir = Path.Combine(runtimeBase, platform.NativeArm64 ? "java8-arm64" : "java8");

        var cachedExe = reinstall ? null : TryGetCachedExecutable(installDir, platform);
        if (cachedExe is not null)
        {
            report("Java 8 runtime ready.", 1.0);
            return cachedExe;
        }

        report("Checking Java 8 runtime...", null);
        var pkg = platform.NativeArm64
            ? await FetchLatestAzulArm64PackageAsync(httpClient, token).ConfigureAwait(false)
            : await FetchLatestAdoptiumPackageAsync(httpClient, platform, token).ConfigureAwait(false);

        Directory.CreateDirectory(runtimeBase);
        var tempWorkDir = Path.Combine(runtimeBase, $"java8-tmp-{Guid.NewGuid():N}");
        var archivePath = Path.Combine(tempWorkDir, "jre8" + platform.ExpectedExtension);
        var extractDir = Path.Combine(tempWorkDir, "extract");

        try
        {
            Directory.CreateDirectory(extractDir);

            await DownloadAndVerifyAsync(httpClient, pkg, archivePath, report, token).ConfigureAwait(false);

            report("Extracting Java 8 runtime...", null);
            token.ThrowIfCancellationRequested();
            if (platform.ExpectedExtension == ".zip")
            {
                ExtractZipSafe(archivePath, extractDir, token);
            }
            else
            {
                await ExtractTarGzSafeAsync(archivePath, extractDir, token).ConfigureAwait(false);
            }

            var sourceRoot = UnwrapSingleRootDirectory(extractDir);
            var relativeExe = FindJavaExecutableRelative(sourceRoot);
            if (relativeExe is null)
            {
                throw new InvalidDataException("Downloaded Java 8 archive did not contain a valid Java executable.");
            }

            var extractedExe = Path.Combine(sourceRoot, relativeExe);
            if (!OperatingSystem.IsWindows())
            {
                EnsureExecutableMode(extractedExe);
            }

            var marker = new RuntimeMarker(platform.Key, pkg.Version, relativeExe.Replace('\\', '/'));
            var markerJson = JsonSerializer.Serialize(marker);
            await File.WriteAllTextAsync(Path.Combine(sourceRoot, MarkerFileName), markerJson, token).ConfigureAwait(false);

            ReplaceDirectory(sourceRoot, installDir);

            var finalExe = Path.Combine(installDir, relativeExe);
            if (!File.Exists(finalExe))
            {
                throw new IOException("Failed to finalize Java 8 runtime installation.");
            }

            report("Java 8 runtime ready.", 1.0);
            return finalExe;
        }
        finally
        {
            TryDeleteDirectory(tempWorkDir);
        }
    }

    private static string? TryGetCachedExecutable(string installDir, PlatformInfo platform)
    {
        var markerPath = Path.Combine(installDir, MarkerFileName);
        if (!File.Exists(markerPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(markerPath);
            var marker = JsonSerializer.Deserialize<RuntimeMarker>(json);
            if (marker is null || !string.Equals(marker.Platform, platform.Key, StringComparison.Ordinal))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(marker.Executable))
            {
                return null;
            }

            var rel = marker.Executable.Replace('/', Path.DirectorySeparatorChar);
            var fullExe = Path.GetFullPath(Path.Combine(installDir, rel));
            var fullRoot = Path.GetFullPath(installDir) + Path.DirectorySeparatorChar;
            if (!fullExe.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullExe))
            {
                return null;
            }

            if (!OperatingSystem.IsWindows())
            {
                EnsureExecutableMode(fullExe);
            }

            return fullExe;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<AdoptiumPackage> FetchLatestAdoptiumPackageAsync(
        HttpClient httpClient,
        PlatformInfo platform,
        CancellationToken token)
    {
        var url = string.Format(AdoptiumEndpointFormat, platform.AdoptiumOs);
        using var response = await httpClient.GetAsync(url, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);

        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Unexpected response from Adoptium Java 8 API.");
        }

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("binary", out var binary) ||
                !binary.TryGetProperty("package", out var pkg))
            {
                continue;
            }

            var name = pkg.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            var link = pkg.TryGetProperty("link", out var linkEl) ? linkEl.GetString() : null;
            var checksum = pkg.TryGetProperty("checksum", out var shaEl) ? shaEl.GetString() : null;
            var size = pkg.TryGetProperty("size", out var sizeEl) ? sizeEl.GetInt64() : 0L;

            if (string.IsNullOrWhiteSpace(name) ||
                string.IsNullOrWhiteSpace(link) ||
                string.IsNullOrWhiteSpace(checksum) ||
                !name.EndsWith(platform.ExpectedExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var version = "8";
            if (item.TryGetProperty("version", out var verEl) &&
                verEl.TryGetProperty("semver", out var semverEl) &&
                !string.IsNullOrWhiteSpace(semverEl.GetString()))
            {
                version = semverEl.GetString()!;
            }

            if (!Uri.TryCreate(link, UriKind.Absolute, out var pkgUri) ||
                !string.Equals(pkgUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Adoptium returned a non-HTTPS Java 8 download URL.");
            }

            return new AdoptiumPackage(link, size, checksum, version);
        }

        throw new InvalidDataException($"No Eclipse Temurin Java 8 JRE archive found for {platform.Key}.");
    }

    private static async Task<AdoptiumPackage> FetchLatestAzulArm64PackageAsync(HttpClient httpClient, CancellationToken token)
    {
        // Short timeout: a stuck metadata request should fall back to Rosetta quickly, not after 10 minutes.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await httpClient.GetAsync(AzulArm64Endpoint, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);

        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                var link = item.TryGetProperty("download_url", out var l) ? l.GetString() : null;
                var sha = item.TryGetProperty("sha256_hash", out var h) ? h.GetString() : null;
                var size = item.TryGetProperty("size", out var z) && z.ValueKind == JsonValueKind.Number ? z.GetInt64() : 0L;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(link) || string.IsNullOrWhiteSpace(sha) ||
                    !name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                    !name.Contains("aarch64", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                {
                    throw new InvalidDataException("Azul returned a non-HTTPS Java 8 download URL.");
                }
                return new AdoptiumPackage(link, size, sha, name);
            }
        }

        throw new InvalidDataException("No Azul Zulu Java 8 JRE found for Apple Silicon.");
    }

    private static async Task DownloadAndVerifyAsync(
        HttpClient httpClient,
        AdoptiumPackage pkg,
        string destinationPath,
        Action<string, double?> report,
        CancellationToken token)
    {
        report("Downloading Java 8 runtime...", 0.0);

        using var response = await httpClient
            .GetAsync(pkg.Url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? pkg.Size;
        long bytesRead = 0;
        var lastReportedPercent = -1;

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var remote = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
        await using (var local = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            while (true)
            {
                var read = await remote.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await local.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                hasher.AppendData(buffer, 0, read);
                bytesRead += read;

                if (totalBytes > 0)
                {
                    var fraction = Math.Clamp((double)bytesRead / totalBytes, 0.0, 1.0);
                    var percent = (int)(fraction * 100);
                    if (percent != lastReportedPercent)
                    {
                        lastReportedPercent = percent;
                        report($"Downloading Java 8 runtime ({percent}%)...", fraction);
                    }
                }
            }
        }

        var actualSha256 = Convert.ToHexString(hasher.GetHashAndReset());
        if (!string.Equals(actualSha256, pkg.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Java 8 runtime download failed SHA-256 verification.");
        }
    }

    private static void ExtractZipSafe(string archivePath, string destinationDir, CancellationToken token)
    {
        var fullDestRoot = Path.GetFullPath(destinationDir) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(archivePath);

        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();

            var targetPath = ResolveSafePath(destinationDir, fullDestRoot, entry.FullName);
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static async Task ExtractTarGzSafeAsync(string archivePath, string destinationDir, CancellationToken token)
    {
        var fullDestRoot = Path.GetFullPath(destinationDir) + Path.DirectorySeparatorChar;

        await using var fileStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        await using var tarReader = new TarReader(gzipStream);

        while (await tarReader.GetNextEntryAsync(copyData: false, token).ConfigureAwait(false) is { } entry)
        {
            token.ThrowIfCancellationRequested();

            var normalizedName = entry.Name.TrimStart('.', '/');
            if (string.IsNullOrWhiteSpace(normalizedName))
            {
                continue;
            }

            var targetPath = ResolveSafePath(destinationDir, fullDestRoot, normalizedName);

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(targetPath);
                    ApplyUnixModeIfSupported(targetPath, entry.Mode);
                    break;

                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                {
                    var parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    if (entry.DataStream is not null)
                    {
                        await using var outFile = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                        await entry.DataStream.CopyToAsync(outFile, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await File.WriteAllBytesAsync(targetPath, [], token).ConfigureAwait(false);
                    }

                    ApplyUnixModeIfSupported(targetPath, entry.Mode);
                    break;
                }

                case TarEntryType.SymbolicLink:
                {
                    var linkTarget = entry.LinkName;
                    if (string.IsNullOrWhiteSpace(linkTarget))
                    {
                        break;
                    }

                    if (Path.IsPathRooted(linkTarget))
                    {
                        throw new InvalidDataException("Refusing to extract absolute symlink from Java 8 archive.");
                    }

                    var parent = Path.GetDirectoryName(targetPath)!;
                    Directory.CreateDirectory(parent);

                    var resolvedTarget = Path.GetFullPath(Path.Combine(parent, linkTarget));
                    if (!resolvedTarget.StartsWith(fullDestRoot, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Refusing to extract escaping symlink from Java 8 archive.");
                    }

                    if (!OperatingSystem.IsWindows())
                    {
                        if (File.Exists(targetPath) || Directory.Exists(targetPath))
                        {
                            File.Delete(targetPath);
                        }

                        File.CreateSymbolicLink(targetPath, linkTarget);
                    }

                    break;
                }

                case TarEntryType.HardLink:
                {
                    var linkTarget = entry.LinkName;
                    if (string.IsNullOrWhiteSpace(linkTarget))
                    {
                        break;
                    }

                    var sourcePath = ResolveSafePath(destinationDir, fullDestRoot, linkTarget.TrimStart('.', '/'));
                    var parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    if (File.Exists(sourcePath))
                    {
                        File.Copy(sourcePath, targetPath, overwrite: true);
                        ApplyUnixModeIfSupported(targetPath, entry.Mode);
                    }

                    break;
                }
            }
        }
    }

    private static string ResolveSafePath(string destinationDir, string fullDestRoot, string entryName)
    {
        var relative = entryName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(destinationDir, relative));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(fullDestRoot, comparison))
        {
            throw new InvalidDataException($"Java 8 archive contains an unsafe path entry: '{entryName}'.");
        }

        return fullPath;
    }

    private static void ApplyUnixModeIfSupported(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows() || mode == UnixFileMode.None)
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch
        {
            // Ignore mode errors on filesystems that do not support POSIX permissions.
        }
    }

    private static void EnsureExecutableMode(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var mode = File.GetUnixFileMode(path);
            var desired = mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            if (mode != desired)
            {
                File.SetUnixFileMode(path, desired);
            }
        }
        catch
        {
            // Ignore if filesystem does not support POSIX permissions.
        }
    }

    private static string UnwrapSingleRootDirectory(string extractDir)
    {
        var entries = Directory.GetFileSystemEntries(extractDir);
        if (entries.Length == 1 && Directory.Exists(entries[0]))
        {
            return entries[0];
        }

        return extractDir;
    }

    private static string? FindJavaExecutableRelative(string javaHome)
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine("bin", "javaw.exe"), Path.Combine("bin", "java.exe")]
            : OperatingSystem.IsMacOS()
                ? [Path.Combine("Contents", "Home", "bin", "java"), Path.Combine("bin", "java")]
                : [Path.Combine("bin", "java")];

        foreach (var candidate in candidates)
        {
            if (File.Exists(Path.Combine(javaHome, candidate)))
            {
                return candidate;
            }
        }

        return null;
    }

    private static void ReplaceDirectory(string sourceDir, string destinationDir)
    {
        var backupDir = destinationDir + $".old-{Guid.NewGuid():N}";
        var hadExisting = Directory.Exists(destinationDir);

        try
        {
            if (hadExisting)
            {
                Directory.Move(destinationDir, backupDir);
            }

            Directory.Move(sourceDir, destinationDir);
        }
        catch
        {
            if (hadExisting && !Directory.Exists(destinationDir) && Directory.Exists(backupDir))
            {
                try
                {
                    Directory.Move(backupDir, destinationDir);
                }
                catch
                {
                    // Leave backup in place rather than masking the original exception.
                }
            }

            throw;
        }

        if (hadExisting)
        {
            TryDeleteDirectory(backupDir);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    /// <summary>Runs "java -version" so a Java that can't execute (quarantine, wrong arch, damaged) fails here, before launch.</summary>
    internal static async Task ProbeAsync(string javaPath, CancellationToken token)
    {
        using var probe = Process.Start(new ProcessStartInfo
        {
            FileName = javaPath,
            ArgumentList = { "-version" },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Java did not start.");
        var stderr = probe.StandardError.ReadToEndAsync(token);
        _ = probe.StandardOutput.ReadToEndAsync(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await probe.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            try { probe.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException("Java did not respond to -version.");
        }
        if (probe.ExitCode != 0)
            throw new InvalidOperationException($"Java exited with code {probe.ExitCode}: {(await stderr.ConfigureAwait(false)).Trim()}");
    }

    private static bool IsRosettaAvailable()
    {
        if (File.Exists("/Library/Apple/usr/libexec/oah/libRosettaRuntime") ||
            File.Exists("/usr/libexec/rosetta/runtime"))
        {
            return true;
        }

        try
        {
            using var probe = Process.Start(new ProcessStartInfo
            {
                FileName = "/usr/bin/arch",
                ArgumentList = { "-x86_64", "/usr/bin/true" },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (probe is null)
            {
                return false;
            }

            if (!probe.WaitForExit(5000))
            {
                try { probe.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            return probe.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
