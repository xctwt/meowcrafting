#nullable enable

using System;
using System.IO;

namespace Meowcrafting.Updates;

internal static class FileSystemSafety
{
    public static bool IsReparsePointOrSymlink(FileSystemInfo info)
    {
        if (!info.Exists)
        {
            return false;
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return true;
        }

        return info.LinkTarget != null;
    }

    public static void EnsureDirectoryNotSymlink(string dirPath)
    {
        var dirInfo = new DirectoryInfo(dirPath);
        if (dirInfo.Exists && IsReparsePointOrSymlink(dirInfo))
        {
            throw new IOException($"Refusing to use symlink or reparse point directory: '{dirPath}'.");
        }
    }

    public static void EnsureFileNotSymlink(string filePath)
    {
        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Exists && IsReparsePointOrSymlink(fileInfo))
        {
            throw new IOException($"Refusing to access symlink or reparse point file: '{filePath}'.");
        }

        var dirInfo = new DirectoryInfo(filePath);
        if (dirInfo.Exists && IsReparsePointOrSymlink(dirInfo))
        {
            throw new IOException($"Refusing to access symlink or reparse point directory: '{filePath}'.");
        }
    }

    /// <summary>
    /// Verifies that rootDirectory and every existing directory/file component along
    /// validatedRelativePath under rootDirectory is not a symlink or reparse point.
    /// </summary>
    public static void EnsureNoSymlinkInHierarchy(string rootDirectory, string validatedRelativePath)
    {
        string rootFull = Path.GetFullPath(rootDirectory);
        EnsureDirectoryNotSymlink(rootFull);

        string[] segments = validatedRelativePath.Split('/');
        string current = rootFull;

        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            bool isLeaf = i == segments.Length - 1;

            if (isLeaf)
            {
                EnsureFileNotSymlink(current);
            }
            else
            {
                if (File.Exists(current))
                {
                    throw new IOException($"Expected directory but found file at '{current}'.");
                }

                EnsureDirectoryNotSymlink(current);
            }
        }
    }

    /// <summary>
    /// Verifies that a local file path (outside or inside root) is not a symlink or reparse point.
    /// </summary>
    public static void EnsureLocalFileSafe(string filePath, string? requiredRootDirectory)
    {
        string fullPath = Path.GetFullPath(filePath);

        if (requiredRootDirectory != null)
        {
            string rootFull = Path.GetFullPath(requiredRootDirectory);
            string rootWithSep = SafePaths.EnsureTrailingSeparator(rootFull);
            if (!fullPath.StartsWith(rootWithSep, SafePaths.PathComparison))
            {
                throw new InvalidDataException($"Local file URI escapes manifest directory: '{fullPath}'.");
            }

            string relative = Path.GetRelativePath(rootFull, fullPath).Replace('\\', '/');
            EnsureNoSymlinkInHierarchy(rootFull, relative);
            return;
        }

        EnsureFileNotSymlink(fullPath);
        string? parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            EnsureDirectoryNotSymlink(parent);
        }
    }

    public static void EnsureDirectoryCreatedSafely(string rootDirectory, string relativeDirectory)
    {
        string rootFull = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(rootFull);
        EnsureDirectoryNotSymlink(rootFull);

        if (string.IsNullOrEmpty(relativeDirectory))
        {
            return;
        }

        string[] segments = relativeDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string current = rootFull;

        foreach (string segment in segments)
        {
            current = Path.Combine(current, segment);
            if (File.Exists(current))
            {
                throw new IOException($"Cannot create directory because a file exists at '{current}'.");
            }

            if (Directory.Exists(current))
            {
                EnsureDirectoryNotSymlink(current);
            }
            else
            {
                Directory.CreateDirectory(current);
                EnsureDirectoryNotSymlink(current);
            }
        }
    }

    public static void AtomicWriteAllBytes(string destinationPath, ReadOnlySpan<byte> bytes)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        string? parent = Path.GetDirectoryName(fullDest);
        if (string.IsNullOrEmpty(parent))
        {
            throw new IOException($"Destination path has no parent directory: '{fullDest}'.");
        }

        Directory.CreateDirectory(parent);
        EnsureDirectoryNotSymlink(parent);
        EnsureFileNotSymlink(fullDest);

        string tempPath = Path.Combine(parent, $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullDest, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    public static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of temp files.
        }
    }

    public static void TryDeleteDirectoryRecursive(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var info = new DirectoryInfo(path);
                if (!IsReparsePointOrSymlink(info))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
        }
        catch
        {
            // Best-effort cleanup of staging directory.
        }
    }

    public static void PruneEmptyParentDirectories(string rootDirectory, string deletedFileFullPath)
    {
        string rootFull = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? current = Path.GetDirectoryName(Path.GetFullPath(deletedFileFullPath));

        while (!string.IsNullOrEmpty(current))
        {
            string normalizedCurrent = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalizedCurrent, rootFull, SafePaths.PathComparison))
            {
                break;
            }

            if (!SafePaths.IsPathInsideDirectory(normalizedCurrent, rootFull))
            {
                break;
            }

            var dirInfo = new DirectoryInfo(normalizedCurrent);
            if (!dirInfo.Exists || IsReparsePointOrSymlink(dirInfo))
            {
                break;
            }

            try
            {
                // Directory.Delete(path, false) only succeeds when empty.
                Directory.Delete(normalizedCurrent, recursive: false);
            }
            catch (IOException)
            {
                break;
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }

            current = Path.GetDirectoryName(normalizedCurrent);
        }
    }
}
