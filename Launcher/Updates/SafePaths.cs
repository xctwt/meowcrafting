#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace Meowcrafting.Updates;

internal static class SafePaths
{
    public const string StateDirectoryName = ".meowcrafting";

    private static readonly char[] InvalidFileNameChars = new[]
    {
        '<', '>', ':', '"', '\\', '|', '?', '*'
    };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    // Directories containing user data or updater state; never managed or deleted.
    private static readonly string[] ProtectedDirectoryPrefixes = new[]
    {
        "saves/",
        "screenshots/",
        "logs/",
        "crash-reports/",
        "backups/",
        "replay_recordings/",
        "replay_cache/",
        StateDirectoryName + "/"
    };

    // Exact paths treated as seed-only (installed only if missing, never overwritten or deleted).
    private static readonly HashSet<string> SeedOnlyExactPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "options.txt",
        "optionsof.txt",
        "optionsshaders.txt",
        "servers.dat",
        "servers.dat_old",
        "usercache.json",
        "usernamecache.json",
        "realms_persistence.json",
        "launcher_profiles.json"
    };

    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Validates a canonical forward-slash relative path from a signed manifest.
    /// Rejects traversal, backslashes, rooted paths, drive prefixes, ADS colons,
    /// trailing dots/spaces, control chars, and Windows reserved device names.
    /// </summary>
    public static string ValidateManifestRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidDataException("Manifest path is empty.");
        }

        if (path.Length > 512)
        {
            throw new InvalidDataException($"Manifest path exceeds maximum length: '{path}'.");
        }

        if (path.StartsWith('/') || path.EndsWith('/'))
        {
            throw new InvalidDataException($"Manifest path must not start or end with '/': '{path}'.");
        }

        if (Path.IsPathRooted(path))
        {
            throw new InvalidDataException($"Manifest path must be relative: '{path}'.");
        }

        foreach (char c in path)
        {
            if (c < 0x20 || c == 0x7F)
            {
                throw new InvalidDataException($"Manifest path contains control character: '{path}'.");
            }

            if (Array.IndexOf(InvalidFileNameChars, c) >= 0)
            {
                throw new InvalidDataException($"Manifest path contains disallowed character '{c}': '{path}'.");
            }
        }

        string[] segments = path.Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0)
            {
                throw new InvalidDataException($"Manifest path contains an empty segment: '{path}'.");
            }

            if (segment.Length > 255)
            {
                throw new InvalidDataException($"Manifest path segment exceeds 255 characters: '{path}'.");
            }

            if (segment is "." or "..")
            {
                throw new InvalidDataException($"Manifest path contains traversal segment '{segment}': '{path}'.");
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                throw new InvalidDataException($"Manifest path segment ends with dot or space: '{path}'.");
            }

            string baseName = segment;
            int dotIndex = segment.IndexOf('.');
            if (dotIndex >= 0)
            {
                baseName = segment.Substring(0, dotIndex);
            }

            if (ReservedDeviceNames.Contains(baseName))
            {
                throw new InvalidDataException($"Manifest path contains reserved device name '{segment}': '{path}'.");
            }
        }

        return path;
    }

    /// <summary>
    /// Normalizes a path coming from a local ZIP or overlay directory to forward slashes
    /// and validates it with the same rules as manifest paths.
    /// </summary>
    public static string NormalizeAndValidateSourcePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new InvalidDataException("Source path is empty.");
        }

        string normalized = rawPath.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized.Substring(2);
        }

        return ValidateManifestRelativePath(normalized);
    }

    public static bool IsProtectedUserDataPath(string validatedRelativePath)
    {
        if (validatedRelativePath.Equals(StateDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string prefix in ProtectedDirectoryPrefixes)
        {
            if (validatedRelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Also reject directory name matching exact root folder without trailing slash.
        string root = validatedRelativePath.Split('/')[0];
        foreach (string prefix in ProtectedDirectoryPrefixes)
        {
            string dirName = prefix.TrimEnd('/');
            if (root.Equals(dirName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsSeedOnlyPath(string validatedRelativePath)
    {
        return SeedOnlyExactPaths.Contains(validatedRelativePath);
    }

    public static string ResolveContainedPath(string rootDirectory, string validatedRelativePath)
    {
        string rootFull = Path.GetFullPath(rootDirectory);
        string rootWithSep = EnsureTrailingSeparator(rootFull);

        string nativeRelative = validatedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        string combined = Path.GetFullPath(Path.Combine(rootFull, nativeRelative));

        if (!combined.StartsWith(rootWithSep, PathComparison))
        {
            throw new InvalidDataException($"Path escapes root directory: '{validatedRelativePath}'.");
        }

        return combined;
    }

    public static bool IsPathInsideDirectory(string candidatePath, string directoryPath)
    {
        string candidateFull = Path.GetFullPath(candidatePath);
        string dirFull = EnsureTrailingSeparator(Path.GetFullPath(directoryPath));

        return candidateFull.StartsWith(dirFull, PathComparison)
            || string.Equals(
                candidateFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                dirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                PathComparison);
    }

    public static string EnsureTrailingSeparator(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
        {
            return fullPath;
        }

        char last = fullPath[fullPath.Length - 1];
        if (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar)
        {
            return fullPath;
        }

        return fullPath + Path.DirectorySeparatorChar;
    }

    public static void ValidateNoPathCollisions(IReadOnlyList<string> validatedPaths)
    {
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in validatedPaths)
        {
            if (!seenFiles.Add(path))
            {
                throw new InvalidDataException($"Duplicate or case-colliding manifest path: '{path}'.");
            }

            if (seenDirs.Contains(path))
            {
                throw new InvalidDataException($"Path collides with directory prefix of another entry: '{path}'.");
            }

            string[] segments = path.Split('/');
            string prefix = string.Empty;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                prefix = i == 0 ? segments[i] : prefix + "/" + segments[i];
                if (seenFiles.Contains(prefix))
                {
                    throw new InvalidDataException($"Directory prefix '{prefix}' collides with file entry.");
                }

                seenDirs.Add(prefix);
            }
        }
    }

    public static bool IsValidUriScheme(Uri uri, bool allowFile)
    {
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (allowFile && string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}
