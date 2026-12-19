using System.IO.Compression;
using System.Security.Cryptography;

namespace Meowcrafting;

/// <summary>
/// Apple Silicon (arm64) support for Minecraft 1.7.10. Mojang only ships x64 LWJGL 2 natives, so
/// on M-series Macs we swap in LWJGL 2.9.4-nightly-20150209 (the version Prism Launcher uses for
/// 1.7.10) with community arm64 natives, the same files Prism's metadata points at. Every file is
/// pinned by SHA-256; anything that fails makes the caller fall back to Rosetta.
/// </summary>
internal static class AppleSiliconNatives
{
    private sealed record Artifact(string FileName, string Url, string Sha256, long Size, bool Natives);

    private static readonly Artifact[] Artifacts =
    [
        // Java side of LWJGL 2.9.4 (Mojang's library server). Put in front of the classpath so
        // these classes win over the 2.9.1/2.9.2 jars from the 1.7.10 version profile.
        new("lwjgl-2.9.4-nightly-20150209.jar",
            "https://libraries.minecraft.net/org/lwjgl/lwjgl/lwjgl/2.9.4-nightly-20150209/lwjgl-2.9.4-nightly-20150209.jar",
            "833e721817f70d1445eec13d8ce5a86e12af70efac5014356302e2bbc68b3fe2", 1047168, false),
        new("lwjgl_util-2.9.4-nightly-20150209.jar",
            "https://libraries.minecraft.net/org/lwjgl/lwjgl/lwjgl_util/2.9.4-nightly-20150209/lwjgl_util-2.9.4-nightly-20150209.jar",
            "034456b132a336b72757325bb7aaf99e075681ee5650d2bea21717bd485de42f", 173887, false),
        // arm64 liblwjgl.dylib + openal.dylib (MinecraftMachina build, used by Prism).
        new("lwjgl-platform-2.9.4-nightly-20150209-natives-osx-arm64.jar",
            "https://github.com/MinecraftMachina/lwjgl/releases/download/2.9.4-20150209-mmachina.2/lwjgl-platform-2.9.4-nightly-20150209-natives-osx.jar",
            "a14379458c749872a1e183e88edceaab87c762328fb031481d98d0aaed5e6311", 488316, true),
        // Universal libjinput-osx.jnilib (r58Playz build, used by Prism).
        new("jinput-platform-2.0.5-natives-osx-arm64.jar",
            "https://github.com/r58Playz/jinput-m1/raw/main/plugins/OSX/bin/jinput-platform-2.0.5.jar",
            "571bdd9e576025f2a3d112da96e3152397bc6d95aa1788ea58164892010b4c6f", 10031, true),
    ];

    // The native libraries LWJGL 2.9.4 and JInput load on macOS; extraction must produce all of them.
    private static readonly string[] RequiredNatives = ["liblwjgl.dylib", "openal.dylib", "libjinput-osx.jnilib"];

    internal sealed record Result(IReadOnlyList<string> ClasspathJars, string NativesDirectory);

    /// <summary>Downloads (or reuses) the pinned files under &lt;root&gt;/arm64 and extracts the natives.</summary>
    internal static async Task<Result> EnsureAsync(string root, HttpClient http, Action<string, double?> report, CancellationToken token)
    {
        var baseDir = Path.Combine(root, "arm64");
        var libDir = Path.Combine(baseDir, "libraries");
        var nativesDir = Path.Combine(baseDir, "natives");
        Directory.CreateDirectory(libDir);

        var jars = new List<string>();
        for (int i = 0; i < Artifacts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var a = Artifacts[i];
            var path = Path.Combine(libDir, a.FileName);
            if (!await HasHashAsync(path, a.Sha256, token).ConfigureAwait(false))
            {
                report("Downloading Apple Silicon libraries...", (double)i / Artifacts.Length);
                await DownloadAsync(http, a, path, token).ConfigureAwait(false);
            }
            if (!a.Natives) jars.Add(path);
        }

        // Re-extract every launch (a handful of small files) so the folder always matches the jars.
        // Extract to a unique temp folder, then swap it in; the old folder is restored if the swap fails.
        var temp = $"{nativesDir}.tmp-{Guid.NewGuid():N}";
        var backup = $"{nativesDir}.old-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(temp);
            foreach (var a in Artifacts.Where(a => a.Natives))
                ExtractNatives(Path.Combine(libDir, a.FileName), temp);
            foreach (var name in RequiredNatives)
            {
                if (!File.Exists(Path.Combine(temp, name)))
                    throw new InvalidDataException($"Apple Silicon natives are missing {name}.");
            }

            bool hadOld = Directory.Exists(nativesDir);
            if (hadOld) Directory.Move(nativesDir, backup);
            try
            {
                Directory.Move(temp, nativesDir);
            }
            catch
            {
                if (hadOld && !Directory.Exists(nativesDir)) Directory.Move(backup, nativesDir);
                throw;
            }
        }
        finally
        {
            TryDelete(temp);
            TryDelete(backup);
        }

        return new Result(jars, nativesDir);
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<bool> HasHashAsync(string path, string sha256, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        await using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        return string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DownloadAsync(HttpClient http, Artifact a, string path, CancellationToken token)
    {
        // Small files: a stuck download should fall back to Rosetta quickly, not after the 10-minute client timeout.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var bytes = await http.GetByteArrayAsync(a.Url, timeout.Token).ConfigureAwait(false);
        if (bytes.LongLength != a.Size)
            throw new InvalidDataException($"{a.FileName}: expected {a.Size} bytes, got {bytes.LongLength}.");
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(hash, a.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{a.FileName} failed SHA-256 verification.");
        var temp = $"{path}.tmp-{Guid.NewGuid():N}";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void ExtractNatives(string jar, string destination)
    {
        using var zip = ZipFile.OpenRead(jar);
        foreach (var entry in zip.Entries)
        {
            // Only top-level native libraries; skip META-INF and anything with a path.
            var name = entry.FullName;
            if (name.Contains('/') || name.Contains('\\') || name.Length == 0) continue;
            if (!name.EndsWith(".dylib", StringComparison.Ordinal) && !name.EndsWith(".jnilib", StringComparison.Ordinal)) continue;
            entry.ExtractToFile(Path.Combine(destination, name), overwrite: true);
        }
    }
}
