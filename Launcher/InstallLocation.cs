namespace Meowcrafting;

internal static class InstallLocation
{
    internal const long GiB = 1024L * 1024 * 1024;
    internal static string Choose(string? existing, IEnumerable<string> folders,
        Func<string,long> available, Func<string,bool> writable, bool russian)
    {
        bool first = string.IsNullOrEmpty(existing);
        // Java, native libraries, assets, staging copies and some room for worlds.
        var required = (first ? 5 : 2) * GiB;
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
            ? $"Нет доступной папки для игры{where}. Нужно {required/GiB} ГиБ свободного места и доступ для записи."
            : $"No writable game folder{where}. Make sure the drive is available and has {required/GiB} GiB free.");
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

    internal static string Resolve(string? previous,bool russian) =>
        Choose(previous,Candidates(),path => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace,Writable,russian);
}
