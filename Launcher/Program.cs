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
        SelfUpdater.CleanupOldBinary();
        if (args.Length > 0 && args[0] == "--verify-install")
            return InstallSmokeTest.Run(args).GetAwaiter().GetResult();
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
            desktop.MainWindow = new MainWindow(new LauncherService());
        base.OnFrameworkInitializationCompleted();
    }
}
