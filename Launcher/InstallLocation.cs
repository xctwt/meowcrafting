namespace Meowcrafting;

internal static class InstallLocation
{
    internal const long MiB = 1024L * 1024;
    internal const long GiB = 1024 * MiB;
    internal static string Choose(string? existing, IEnumerable<string> folders,
        Func<string,long> available, Func<string,bool> writable, bool russian, bool installed = false)
    {
        bool first = string.IsNullOrEmpty(existing);
        // Java, native libraries, assets, staging copies and some room for worlds.
        // A finished install only needs room to run; updates check their own space.
        long required = first ? 5 * GiB : installed ? 200 * MiB : 2 * GiB;
        string size = required >= GiB ? $"{required/GiB} {(russian ? "ГиБ" : "GiB")}" : $"{required/MiB} {(russian ? "МиБ" : "MiB")}";
        foreach(var folder in first ? folders : new[]{existing!})
        {
            try
            {
                if(available(folder) >= required && writable(folder)) return folder;
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) {}
        }
        string where = first ? "" : $" ({existing})";
        throw new IOException(russian
            ? $"Нет доступной папки для игры{where}. Нужно {size} свободного места и доступ для записи."
            : $"No writable game folder{where}. Make sure the drive is available and has {size} free.");
    }

    internal static IEnumerable<string> Candidates()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (string drive in new[]{@"C:\",@"D:\"})
                if(new DriveInfo(drive).DriveType==DriveType.Fixed)
                    yield return Path.Combine(drive,"Games","Meowcrafting");
        }
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Meowcrafting","data");
    }

    private static bool Writable(string path)
    {
        Directory.CreateDirectory(path);
        for(var dir=new DirectoryInfo(path); dir!=null; dir=dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        using var probe = new FileStream(Path.Combine(path,Path.GetRandomFileName()),FileMode.CreateNew,
            FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
        return true;
    }

    /// <summary>Free space on the drive holding a folder.</summary>
    internal static long FreeBytes(string path)
    {
        if (OperatingSystem.IsWindows()) return new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
        // macOS and Linux mount drives at folders: ask about the nearest folder that exists.
        string? folder = path;
        while (folder is not null && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        return new DriveInfo(folder ?? "/").AvailableFreeSpace;
    }

    internal static string Resolve(string? previous,bool russian,bool installed) =>
        Choose(previous,Candidates(),FreeBytes,Writable,russian,installed);
}
