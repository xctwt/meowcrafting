using Avalonia;
using Avalonia.Media;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace Meowcrafting;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--self-update-test")
        {
            GameLog.DisableFileOutput = true;
            SelfUpdater.CleanupOldBinary();
            return SelfUpdateTest.Run(args).GetAwaiter().GetResult();
        }
        if (args.Length > 0 && args[0] == "--verify-install")
            return InstallSmokeTest.Run(args).GetAwaiter().GetResult();
        if (!SingleInstance.TryAcquire())
        {
            // Already open: bring that window to the front instead of starting a second launcher.
            SingleInstance.SignalExisting();
            return 0;
        }
        // After the lock: a second copy must not touch the running launcher's log.
        SelfUpdater.CleanupOldBinary();
        var builder = AppBuilder.Configure<LauncherApp>().UsePlatformDetect();
        // Native system font on Windows (Segoe UI Variable on 11, Segoe UI on 10); Inter elsewhere.
        builder = OperatingSystem.IsWindows()
            ? builder.With(new FontManagerOptions
            {
                DefaultFamilyName = Environment.OSVersion.Version.Build >= 22000 ? "Segoe UI Variable Text" : "Segoe UI",
                FontFallbacks = new[] { new FontFallback { FontFamily = new Avalonia.Media.FontFamily("Segoe UI") } },
            })
            : builder.WithInterFont();
        return builder.StartWithClassicDesktopLifetime(args);
    }
}

public sealed class LauncherApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(new LauncherService());
            desktop.MainWindow = window;
            SingleInstance.ActivationRequested += () =>
                Avalonia.Threading.Dispatcher.UIThread.Post(window.BringToFront);
        }
        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>
/// One launcher at a time: an exclusive lock file in the settings folder. A second copy touches
/// an "activate" file, which the running copy watches to bring its window forward. Works the
/// same on Windows, macOS and Linux.
/// </summary>
internal static class SingleInstance
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meowcrafting");
    private static readonly string LockPath = Path.Combine(Dir, "launcher.lock");
    private static readonly string ActivatePath = Path.Combine(Dir, "activate");
    private static FileStream? _lock;
    private static FileSystemWatcher? _watcher;

    public static event Action? ActivationRequested;

    public static bool TryAcquire()
    {
        Directory.CreateDirectory(Dir);
        // A restarting launcher (self-update) may still be closing: retry briefly.
        for (int attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                _lock = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                StartWatching();
                return true;
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException)
            {
                return true; // can't lock (odd permissions): don't block the player
            }
        }
        return false;
    }

    /// <summary>Releases the lock early, e.g. right before restarting into an updated launcher.</summary>
    public static void Release()
    {
        _watcher?.Dispose();
        _watcher = null;
        _lock?.Dispose();
        _lock = null;
    }

    public static void SignalExisting()
    {
        try { File.WriteAllText(ActivatePath, DateTime.UtcNow.Ticks.ToString()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void StartWatching()
    {
        try
        {
            _watcher = new FileSystemWatcher(Dir, "activate")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, _) => ActivationRequested?.Invoke();
            _watcher.Created += (_, _) => ActivationRequested?.Invoke();
        }
        catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException) { }
    }
}
