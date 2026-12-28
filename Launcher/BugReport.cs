using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Meowcrafting;

/// <summary>Collects logs, crash reports and system details into one small zip the player can send to the admins.</summary>
internal static partial class BugReport
{
    private const int MaxTextBytes = 4 * 1024 * 1024;

    /// <param name="details">Launcher, system and settings summary for the top of report.txt.</param>
    /// <param name="managedMods">Mod files the modpack installed, to point out the ones a player added.</param>
    /// <returns>Full path of the zip.</returns>
    public static string Save(string? gameDir, string details, IReadOnlySet<string> managedMods)
    {
        var name = $"Meowcrafting-report-{DateTime.Now:yyyy-MM-dd-HHmmss}.zip";
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        foreach (var folder in new[] { desktop, Path.GetDirectoryName(GameLog.FilePath)! })
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
            var path = Path.Combine(folder, name);
            try
            {
                Write(path, gameDir, details, managedMods);
                return path;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && folder == desktop)
            {
                // Desktop not writable (e.g. protected folders): use the launcher's own folder.
                try { File.Delete(path); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            }
        }
        throw new IOException("No writable folder for the report.");
    }

    private static void Write(string path, string? gameDir, string details, IReadOnlySet<string> managedMods)
    {
        using var zip = new ZipArchive(new FileStream(path, FileMode.CreateNew), ZipArchiveMode.Create);
        AddText(zip, "report.txt", details + Environment.NewLine + ModList(gameDir, managedMods));
        AddText(zip, "session.log", GameLog.Text());
        foreach (var file in GameLog.Files) AddFile(zip, "launcher/" + Path.GetFileName(file), file);
        if (gameDir is null) return;
        foreach (var file in Newest(Path.Combine(gameDir, "crash-reports"), "*.txt", 3)) AddFile(zip, "crash-reports/" + Path.GetFileName(file), file);
        foreach (var file in Newest(gameDir, "hs_err_pid*.log", 2)) AddFile(zip, "java-crashes/" + Path.GetFileName(file), file);
        foreach (var file in Newest(Path.Combine(gameDir, "logs"), "*latest*.log", 3)) AddFile(zip, "game-logs/" + Path.GetFileName(file), file);
    }

    private static string ModList(string? gameDir, IReadOnlySet<string> managedMods)
    {
        var mods = gameDir is null ? null : new DirectoryInfo(Path.Combine(gameDir, "mods"));
        if (mods is not { Exists: true }) return "Mods: none installed";
        var text = new StringBuilder("Mods:").AppendLine();
        foreach (var file in mods.GetFiles("*", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
        {
            var relative = "mods/" + Path.GetRelativePath(mods.FullName, file.FullName).Replace('\\', '/');
            text.AppendLine($"  {relative} ({file.Length:N0} bytes){(managedMods.Contains(relative) ? "" : "  <- not from the modpack")}");
        }
        return text.ToString();
    }

    private static IEnumerable<string> Newest(string folder, string pattern, int count) =>
        Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).Take(count).Select(f => f.FullName)
            : [];

    private static void AddFile(ZipArchive zip, string name, string path)
    {
        try
        {
            // The running game and launcher keep their logs open.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file, Encoding.UTF8);
            string text;
            if (file.Length <= MaxTextBytes) text = reader.ReadToEnd();
            else
            {
                // Start and end of a huge log.
                var half = new char[MaxTextBytes / 2];
                int read = reader.ReadBlock(half);
                file.Seek(-MaxTextBytes / 2, SeekOrigin.End);
                reader.DiscardBufferedData();
                text = new string(half, 0, read) + "\n... middle of the log left out ...\n" + reader.ReadToEnd();
            }
            AddText(zip, name, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AddText(zip, name + ".error.txt", e.Message);
        }
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(Redact(text));
    }

    /// <summary>Removes login tokens and the player's home folder name. Java crash files contain the full command line.</summary>
    internal static string Redact(string text)
    {
        text = TokenArgument().Replace(text, "$1<removed>");
        text = Jwt().Replace(text, "<removed>");
        text = SessionToken().Replace(text, "token:<removed>");
        text = UserVariable().Replace(text, "$1=<removed>");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 3)
        {
            text = text.Replace(home, "~", StringComparison.OrdinalIgnoreCase);
            text = text.Replace(home.Replace('\\', '/'), "~", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    /// <summary>Opens the file manager with the file selected.</summary>
    public static void Reveal(string path)
    {
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            : OperatingSystem.IsMacOS() ? new ProcessStartInfo("open") { ArgumentList = { "-R", path } }
            : new ProcessStartInfo("xdg-open") { ArgumentList = { Path.GetDirectoryName(path)! } };
        start.UseShellExecute = false;
        Process.Start(start)?.Dispose();
    }

    [GeneratedRegex(@"(--(?:accessToken|session)[ =]+)\S+", RegexOptions.IgnoreCase)]
    private static partial Regex TokenArgument();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{10,}(?:\.[A-Za-z0-9_-]+)*")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"token:[^\s)]+", RegexOptions.IgnoreCase)]
    private static partial Regex SessionToken();

    [GeneratedRegex(@"\b(USERNAME|USER|LOGNAME)=\S+")]
    private static partial Regex UserVariable();
}
