using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Meowcrafting;

/// <summary>
/// Launcher and game output for the Logs view and bug reports. Memory holds the start and the most
/// recent part of the current session; launcher.log next to settings.json has everything, and the
/// logs of the last few launcher runs are kept beside it.
/// </summary>
public static class GameLog
{
    // The start has the mod list and early errors, the end has the crash: keep both.
    private const int HeadLines = 4_000;
    private const int TailLines = 8_000;
    private const int OldLogs = 3;

    private static readonly object Gate = new();
    private static readonly List<string> Head = new();
    private static readonly Queue<string> Tail = new();
    private static long _dropped;
    private static bool _played;
    private static StreamWriter? _file;

    /// <summary>When true, lines are kept in memory and raised via <see cref="LineAdded"/> without writing launcher.log.</summary>
    internal static bool DisableFileOutput { get; set; }

    /// <summary>Raised on any thread when a line is added.</summary>
    public static event Action<string>? LineAdded;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meowcrafting", "launcher.log");

    /// <summary>launcher.log and the kept older logs, newest first.</summary>
    internal static IEnumerable<string> Files =>
        Enumerable.Range(0, OldLogs + 1).Select(FileAt).Where(File.Exists);

    private static string FileAt(int age) => age == 0 ? FilePath : Path.ChangeExtension(FilePath, $".{age}.log");

    /// <summary>Starts a new game session: the view drops the previous one (its lines stay in launcher.log).</summary>
    public static void BeginSession()
    {
        lock (Gate)
        {
            if (_played) { Head.Clear(); Tail.Clear(); _dropped = 0; }
            _played = true;
        }
    }

    public static void Info(string message) => Add($"[{DateTime.Now:HH:mm:ss}] [Launcher] {message}");

    public static void Add(string line)
    {
        lock (Gate)
        {
            if (Head.Count < HeadLines) Head.Add(line);
            else
            {
                Tail.Enqueue(line);
                while (Tail.Count > TailLines) { Tail.Dequeue(); _dropped++; }
            }
            if (!DisableFileOutput)
            {
                try
                {
                    _file ??= OpenFile();
                    _file.WriteLine(line);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // The in-memory log still works.
                }
            }
        }
        LineAdded?.Invoke(line);
    }

    private static StreamWriter OpenFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        try
        {
            for (int age = OldLogs; age > 0; age--)
                if (File.Exists(FileAt(age - 1))) File.Move(FileAt(age - 1), FileAt(age), overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Something holds an old log open: append instead of losing it.
        }
        return new StreamWriter(new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
        {
            AutoFlush = true,
        };
    }

    public static string Text()
    {
        lock (Gate)
        {
            IEnumerable<string> gap = _dropped > 0 ? [$"... {_dropped} lines skipped, the full log is in {FilePath} ..."] : [];
            return string.Join(Environment.NewLine, Head.Concat(gap).Concat(Tail));
        }
    }

    public static bool IsEmpty
    {
        get { lock (Gate) return Head.Count == 0; }
    }
}

/// <summary>
/// Minecraft prints its console as log4j XML, several lines per message. This turns one output
/// stream back into normal log lines; anything that isn't an event passes through unchanged.
/// </summary>
internal sealed partial class Log4jReader(Action<string> emit)
{
    private const int MaxEventLines = 2_000;
    private readonly List<string> _event = new();

    public void Feed(string line)
    {
        if (_event.Count == 0 && !line.TrimStart().StartsWith("<log4j:Event ", StringComparison.Ordinal))
        {
            emit(line);
            return;
        }
        _event.Add(line);
        if (line.TrimEnd().EndsWith("</log4j:Event>", StringComparison.Ordinal))
        {
            var text = string.Join('\n', _event);
            _event.Clear();
            emit(Format(text) ?? text);
        }
        else if (_event.Count >= MaxEventLines) Flush();
    }

    /// <summary>Emits an unfinished event as it is (the game died mid-message).</summary>
    public void Flush()
    {
        foreach (var line in _event) emit(line);
        _event.Clear();
    }

    private static string? Format(string xml)
    {
        var header = HeaderPattern().Match(xml);
        if (!header.Success) return null;
        string Attr(string name)
        {
            var m = Regex.Match(header.Value, $" {name}=\"([^\"]*)\"");
            return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value) : "";
        }
        var time = long.TryParse(Attr("timestamp"), out long ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("HH:mm:ss") : "--:--:--";
        var body = string.Join('\n', SectionPattern().Matches(xml).Select(m =>
            m.Groups[1].Value.Replace("]]>]]&gt;<![CDATA[", "]]>").TrimEnd()));
        var logger = Attr("logger");
        // STDOUT/STDERR messages already name the class that printed them.
        var source = logger is "STDOUT" or "STDERR" or "" ? "" : $" [{logger}]";
        return $"[{time}] [{Attr("thread")}/{Attr("level")}]{source}: {body}".Replace("\n", Environment.NewLine);
    }

    [GeneratedRegex("<log4j:Event [^>]*>")]
    private static partial Regex HeaderPattern();

    [GeneratedRegex(@"<log4j:(?:Message|Throwable)><!\[CDATA\[(.*?)\]\]></log4j:(?:Message|Throwable)>", RegexOptions.Singleline)]
    private static partial Regex SectionPattern();
}

/// <summary>How the game process ended.</summary>
/// <param name="AppleSiliconFailed">Apple Silicon mode was on and the crash output points at it.</param>
public sealed record GameExit(int ExitCode, string? CrashReportPath, bool AppleSiliconFailed = false)
{
    public bool Crashed => ExitCode != 0 || CrashReportPath is not null;
}
