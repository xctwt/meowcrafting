#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using Meowcrafting.Updates;

namespace Meowcrafting.ReleaseTool;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = new string[args.Length - 1];
        Array.Copy(args, 1, rest, 0, rest.Length);

        try
        {
            return command switch
            {
                "publish" => RunPublish(rest),
                "verify" => RunVerify(rest),
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static int RunPublish(string[] args)
    {
        string? zipPath = null;
        string? outputDir = null;
        string? version = null;
        string? keyPath = null;
        string? overlayDir = null;
        string? launcherDir = null;
        string? launcherVersion = null;
        string packId = "meowcrafting-7";
        string channel = "stable";
        long? sequence = null;
        string? baseUrl = null;
        string manifestName = "manifest.json";
        bool githubMode = false;
        long smallFileThresholdBytes = PublishOptions.DefaultGitHubSmallFileThresholdBytes;
        long maxBundleBytes = PublishOptions.DefaultGitHubMaxBundleBytes;
        bool stripTopLevel = false;
        bool dryRun = false;
        long maxFileBytes = 512L * 1024 * 1024;
        var seedPaths = new List<string>();
        var excludeRules = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--zip":
                    zipPath = RequireValue(args, ref i, arg);
                    break;
                case "--output":
                    outputDir = RequireValue(args, ref i, arg);
                    break;
                case "--version":
                    version = RequireValue(args, ref i, arg);
                    break;
                case "--key":
                    keyPath = RequireValue(args, ref i, arg);
                    break;
                case "--overlay":
                    overlayDir = RequireValue(args, ref i, arg);
                    break;
                case "--launcher-dir":
                    launcherDir = RequireValue(args, ref i, arg);
                    break;
                case "--launcher-version":
                    launcherVersion = RequireValue(args, ref i, arg);
                    break;
                case "--pack-id":
                    packId = RequireValue(args, ref i, arg);
                    break;
                case "--channel":
                    channel = RequireValue(args, ref i, arg);
                    break;
                case "--sequence":
                    string seqStr = RequireValue(args, ref i, arg);
                    if (!long.TryParse(seqStr, out long parsedSeq) || parsedSeq < 0)
                    {
                        throw new ArgumentException($"Invalid --sequence value: '{seqStr}'.");
                    }

                    sequence = parsedSeq;
                    break;
                case "--base-url":
                    baseUrl = RequireValue(args, ref i, arg);
                    break;
                case "--manifest-name":
                    manifestName = RequireValue(args, ref i, arg);
                    break;
                case "--github":
                    githubMode = true;
                    break;
                case "--small-file-threshold":
                    string thresholdStr = RequireValue(args, ref i, arg);
                    if (!long.TryParse(thresholdStr, out smallFileThresholdBytes) || smallFileThresholdBytes < 0)
                    {
                        throw new ArgumentException($"Invalid --small-file-threshold value: '{thresholdStr}'.");
                    }

                    break;
                case "--max-bundle-bytes":
                    string bundleMaxStr = RequireValue(args, ref i, arg);
                    if (!long.TryParse(bundleMaxStr, out maxBundleBytes) || maxBundleBytes <= 0)
                    {
                        throw new ArgumentException($"Invalid --max-bundle-bytes value: '{bundleMaxStr}'.");
                    }

                    break;
                case "--strip-top-level":
                    stripTopLevel = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--max-file-bytes":
                    string maxStr = RequireValue(args, ref i, arg);
                    if (!long.TryParse(maxStr, out maxFileBytes) || maxFileBytes <= 0)
                    {
                        throw new ArgumentException($"Invalid --max-file-bytes value: '{maxStr}'.");
                    }

                    break;
                case "--seed":
                    seedPaths.Add(RequireValue(args, ref i, arg));
                    break;
                case "--exclude":
                    excludeRules.Add(RequireValue(args, ref i, arg));
                    break;
                case "-h":
                case "--help":
                    PrintUsage();
                    return 0;
                default:
                    throw new ArgumentException($"Unknown option for publish: '{arg}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(zipPath)
            || string.IsNullOrWhiteSpace(outputDir)
            || string.IsNullOrWhiteSpace(version)
            || string.IsNullOrWhiteSpace(keyPath))
        {
            throw new ArgumentException("publish requires --zip, --output, --version, and --key.");
        }

        var options = new PublishOptions
        {
            ZipPath = zipPath,
            OutputDir = outputDir,
            Version = version,
            KeyPath = keyPath,
            OverlayDir = overlayDir,
            LauncherDir = launcherDir,
            LauncherVersion = launcherVersion,
            PackId = packId,
            Channel = channel,
            Sequence = sequence,
            BaseUrl = baseUrl,
            ManifestName = manifestName,
            GitHub = githubMode,
            SmallFileThresholdBytes = smallFileThresholdBytes,
            MaxBundleBytes = maxBundleBytes,
            StripTopLevel = stripTopLevel,
            DryRun = dryRun,
            MaxFileBytes = maxFileBytes,
            SeedPaths = seedPaths,
            ExcludeRules = excludeRules
        };

        PublishResult result = Publisher.Publish(options, Console.Error);

        string modeLabel = result.DryRun ? "DRY RUN - validated" : "Published";
        Console.WriteLine($"{modeLabel} {result.PackId} [{result.Channel}] v{result.Version} (seq {result.Sequence})");
        Console.WriteLine($"  Key ID:       {result.KeyId}");
        Console.WriteLine($"  Manifest:     {result.ManifestPath}");
        Console.WriteLine($"  Files:        {result.TotalFiles} ({result.ManagedFiles} managed, {result.SeedFiles} seed)");
        Console.WriteLine($"  Overlay:      {result.OverlayFilesApplied} file(s) applied");
        Console.WriteLine($"  Skipped:      {result.SkippedProtectedFiles} protected, {result.SkippedExcludedFiles} excluded");
        if (result.LauncherVersion != null)
        {
            Console.WriteLine($"  Launcher:     v{result.LauncherVersion} ({string.Join(", ", result.LauncherRids)})");
        }

        if (result.GitHubMode)
        {
            int totalAssets = 1 + result.BundlesCreated + result.LargeAssets + result.LauncherBuilds;
            Console.WriteLine($"  Layout:       github (flat assets)");
            Console.WriteLine($"  Bundles:      {result.BundlesCreated} ({result.BundledUniqueObjects} unique small object(s))");
            Console.WriteLine($"  Large assets: {result.LargeAssets}");
            Console.WriteLine($"  Total assets: {totalAssets} (including manifest)");
        }

        if (!result.DryRun)
        {
            Console.WriteLine($"  Objects:      {result.ObjectsWritten} written, {result.ObjectsReused} reused");
        }

        Console.WriteLine($"  Total size:   {result.TotalContentBytes:N0} bytes");
        return 0;
    }

    private static int RunVerify(string[] args)
    {
        string? manifestPath = null;
        string? publicKeyPath = null;
        bool checkObjects = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--manifest":
                    manifestPath = RequireValue(args, ref i, arg);
                    break;
                case "--public-key":
                    publicKeyPath = RequireValue(args, ref i, arg);
                    break;
                case "--check-objects":
                    checkObjects = true;
                    break;
                case "-h":
                case "--help":
                    PrintUsage();
                    return 0;
                default:
                    throw new ArgumentException($"Unknown option for verify: '{arg}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(manifestPath) || string.IsNullOrWhiteSpace(publicKeyPath))
        {
            throw new ArgumentException("verify requires --manifest and --public-key.");
        }

        (PackManifest manifest, string keyId, int objectsChecked) = Publisher.Verify(new VerifyOptions
        {
            ManifestPath = manifestPath,
            PublicKeyPath = publicKeyPath,
            CheckObjects = checkObjects
        });

        Console.WriteLine($"Verified {manifest.PackId} [{manifest.Channel}] v{manifest.Version} (seq {manifest.Sequence})");
        Console.WriteLine($"  Key ID:       {keyId}");
        Console.WriteLine($"  Published:    {manifest.PublishedAt:O}");
        Console.WriteLine($"  Files:        {manifest.Files.Count}");
        if (manifest.Launcher != null)
        {
            Console.WriteLine($"  Launcher:     v{manifest.Launcher.Version} ({string.Join(", ", manifest.Launcher.Builds.ConvertAll(b => b.Rid))})");
        }

        if (checkObjects)
        {
            Console.WriteLine($"  Objects OK:   {objectsChecked}");
        }

        return 0;
    }

    private static string RequireValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"Missing value for {option}.");
        }

        index++;
        return args[index];
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command: '{command}'.");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Meowcrafting ReleaseTool (signed incremental modpack publisher)

            Usage:
              ReleaseTool publish --zip <file> --output <dir> --version <ver> --key <private.pem> [options]
              ReleaseTool verify  --manifest <manifest.json> --public-key <public.pem> [--check-objects]

            Publish options:
              --zip <path>              Local modpack ZIP (root contains mods/, config/, Flan/, options.txt, etc.)
              --output <dir>            Public output directory (manifest + content-addressed objects/)
              --version <ver>           Release version string (e.g. 7.12.1)
              --key <path>              ECDSA P-256 private key PEM (MUST be outside --output)
              --overlay <dir>           Optional folder overlaid on top of ZIP (overrides matching paths)
              --launcher-dir <dir>      Optional dotnet publish root containing <rid>/Meowcrafting[.exe]
                                        (win-x64, linux-x64, osx-x64; missing RIDs skipped, >= 1 required)
              --launcher-version <ver>  Launcher version MAJOR.MINOR.PATCH (required with --launcher-dir)
              --pack-id <id>            Pack identifier (default: meowcrafting-7)
              --channel <name>          Channel label in manifest (default: stable)
              --sequence <int64>        Monotonic release sequence (default: auto UTC epoch / prev+1)
              --base-url <url>          Optional absolute HTTPS or file:// base URL for object links
              --manifest-name <name>    Manifest filename in output dir (default: manifest.json)
              --github                  Emit flat GitHub Releases assets adjacent to manifest
                                        (deterministic small-file ZIP bundle(s) + obj-<sha256>)
              --small-file-threshold <n> Bytes below which --github bundles files (default: 524288)
              --max-bundle-bytes <n>    Max bundle asset size in --github mode (default: 134217728)
              --strip-top-level         Strip a single shared wrapper directory from ZIP entries
              --seed <rel-path>         Repeatable; mark extra file as seed-only (install if missing)
              --exclude <path-or-pfx/>  Repeatable; exclude path or prefix (trailing '/' for prefix)
              --max-file-bytes <bytes>  Per-file safety cap (default: 536870912)
              --dry-run                 Validate inputs and print summary without writing output

            Verify options:
              --manifest <path>         Path to signed manifest envelope JSON
              --public-key <path>       ECDSA P-256 public key PEM
              --check-objects           Verify local content-addressed object files match size and SHA-256
            """);
    }
}
