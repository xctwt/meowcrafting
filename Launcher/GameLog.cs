using System.Text;

namespace Meowcrafting;

/// <summary>
/// Launcher and game output for the Logs view and "Copy log". Keeps the most recent lines in
/// memory and mirrors them to launcher.log next to settings.json.
/// </summary>
public static class GameLog
{
    private const int MaxLines = 20_000;
    private static readonly object Gate = new();
    private static readonly LinkedList<string> Lines = new();
    private static StreamWriter? _file;

    /// <summary>When true, lines are kept in memory and raised via <see cref="LineAdded"/> without writing launcher.log.</summary>
    internal static bool DisableFileOutput { get; set; }

    /// <summary>Raised on any thread when a line is added.</summary>
    public static event Action<string>? LineAdded;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meowcrafting", "launcher.log");

    public static void Info(string message) => Add($"[{DateTime.Now:HH:mm:ss}] [Launcher] {message}");

    public static void Game(string? line)
    {
        if (line is not null) Add(line);
    }

    public static void Add(string line)
    {
        lock (Gate)
        {
            Lines.AddLast(line);
            while (Lines.Count > MaxLines) Lines.RemoveFirst();
            if (!DisableFileOutput)
            {
                try
                {
                    if (_file is null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                        _file = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8)
                        {
                            AutoFlush = true,
                        };
                    }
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

    public static string Text()
    {
        lock (Gate) return string.Join(Environment.NewLine, Lines);
    }

    public static bool IsEmpty
    {
        get { lock (Gate) return Lines.Count == 0; }
    }
}

/// <summary>How the game process ended.</summary>
/// <param name="AppleSiliconFailed">Apple Silicon mode was on and the crash output points at it.</param>
public sealed record GameExit(int ExitCode, string? CrashReportPath, bool AppleSiliconFailed = false)
{
    public bool Crashed => ExitCode != 0 || CrashReportPath is not null;
}
