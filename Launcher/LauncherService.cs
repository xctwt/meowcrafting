using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using CmlLib.Core.Auth;

namespace Meowcrafting;

public sealed record LaunchProgress(string Message, double? Fraction);

/// <summary>Build-time distribution settings, embedded from Assets/channel.json.</summary>
internal sealed class ChannelConfig
{
    public string ManifestUrl { get; set; } = "";
    public string PublicKeyPem { get; set; } = "";
    public string Server { get; set; } = "";
    public string MicrosoftClientId { get; set; } = "";

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static ChannelConfig Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Meowcrafting.Assets.channel.json")
            ?? throw new InvalidOperationException("channel.json is missing from the launcher build.");
        var config = JsonSerializer.Deserialize<ChannelConfig>(stream, Json) ?? new ChannelConfig();
        // Lets a tester point a build at a local or staging release without rebuilding.
        var overrideUrl = Environment.GetEnvironmentVariable("MEOWCRAFTING_MANIFEST_URL");
        if (!string.IsNullOrWhiteSpace(overrideUrl)) config.ManifestUrl = overrideUrl.Trim();
        return config;
    }
}

internal sealed class LauncherSettings
{
    public bool Russian { get; set; } = true;
    public bool UseMicrosoft { get; set; }
    public int MemoryMb { get; set; }
    public string? Nickname { get; set; }
    public string? InstallDir { get; set; }
    public string? JvmArgs { get; set; }
}

public sealed partial class LauncherService
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meowcrafting");
    private static readonly string SettingsFile = Path.Combine(SettingsDir, "settings.json");

    private readonly ChannelConfig _channel = ChannelConfig.Load();
    private readonly LauncherSettings _settings = LoadSettings();

    public bool Russian { get => _settings.Russian; set => _settings.Russian = value; }
    public bool UseMicrosoft { get => _settings.UseMicrosoft; set => _settings.UseMicrosoft = value; }
    public int MemoryMb { get => _settings.MemoryMb; set => _settings.MemoryMb = value; }
    public string? Nickname { get => _settings.Nickname; set => _settings.Nickname = value; }
    public string? JvmArgs { get => _settings.JvmArgs; set => _settings.JvmArgs = value; }

    /// <summary>Splits "-Xss2m -Dfoo=\"a b\"" into arguments, honouring double quotes.</summary>
    internal static List<string> SplitArgs(string? text)
    {
        var args = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (char c in text ?? "")
        {
            if (c == '"') { quoted = !quoted; any = true; }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) { args.Add(current.ToString()); current.Clear(); any = false; }
            }
            else { current.Append(c); any = true; }
        }
        if (any) args.Add(current.ToString());
        return args;
    }

    [GeneratedRegex("^[A-Za-z0-9_]{3,16}$")]
    private static partial Regex NicknamePattern();

    private static LauncherSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsFile))
                return JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(SettingsFile), ChannelConfig.Json)
                    ?? new LauncherSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        var settings = new LauncherSettings();
        var ui = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        settings.Russian = ui is "ru" or "kk" or "uk" or "be";
        return settings;
    }

    public void SaveSettings()
    {
        Directory.CreateDirectory(SettingsDir);
        var temp = SettingsFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_settings, ChannelConfig.Json));
        File.Move(temp, SettingsFile, overwrite: true);
    }

    private string EnsureInstallDir()
    {
        var dir = InstallLocation.Resolve(_settings.InstallDir, Russian);
        if (!string.Equals(dir, _settings.InstallDir, StringComparison.OrdinalIgnoreCase))
        {
            _settings.InstallDir = dir;
            SaveSettings();
        }
        return dir;
    }

    private static string GameDirOf(string root) => Path.Combine(root, "game");

    public static void OpenUrl(string url)
    {
        if (OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        else
            Process.Start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open", url)
                { UseShellExecute = false })?.Dispose();
    }

    public void OpenFolder()
    {
        var root = EnsureInstallDir();
        var target = Directory.Exists(GameDirOf(root)) ? GameDirOf(root) : root;
        if (OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = false })?.Dispose();
        else
            Process.Start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open", target)
                { UseShellExecute = false })?.Dispose();
    }

    /// <summary>The 7.12 pack recommends 6 GB and needs at least 4 GB.</summary>
    internal static int AutoMemoryMb()
    {
        long totalMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
        return totalMb switch
        {
            >= 15_000 => 6144,
            >= 11_000 => 5120,
            >= 7_500 => 4096,
            _ => 3072
        };
    }

    public async Task PlayAsync(IProgress<LaunchProgress> progress, CancellationToken token)
    {
        var nickname = (Nickname ?? "").Trim();
        if (!UseMicrosoft && !NicknamePattern().IsMatch(nickname))
            throw new InvalidOperationException(Russian
                ? "Ник должен быть от 3 до 16 символов: латинские буквы, цифры и _."
                : "Nicknames must be 3 to 16 characters: English letters, digits and _.");

        var root = EnsureInstallDir();
        var gameDir = GameDirOf(root);
        Directory.CreateDirectory(gameDir);

        // Sign in first, so a failed login doesn't cost the player a 600 MB download.
        MSession session;
        if (UseMicrosoft)
        {
            if (string.IsNullOrWhiteSpace(_channel.MicrosoftClientId))
                throw new InvalidOperationException(Russian
                    ? "Вход через Microsoft в этой сборке ещё не настроен. Используйте вкладку «Ник»."
                    : "Microsoft sign-in isn't set up in this build yet. Use the Nickname tab.");
            progress.Report(new LaunchProgress(Russian ? "Вход через Microsoft..." : "Signing in with Microsoft...", null));
            session = await AccountLogin.MicrosoftAsync(_channel.MicrosoftClientId, SettingsDir, token);
        }
        else
        {
            session = MSession.CreateOfflineSession(nickname);
        }

        // Modpack files: 0% → 50%.
        var packProgress = new Scaled(progress, 0.0, 0.5);
        try
        {
            await PackUpdater.ApplyAsync(_channel.ManifestUrl, _channel.PublicKeyPem, gameDir, packProgress, token);
        }
        catch (Exception e) when (!token.IsCancellationRequested
            && HasCompleteInstall(gameDir))
        {
            // Update failed (offline, slow, GitHub hiccup) but a verified install exists:
            // play the installed version instead of locking the player out.
            progress.Report(new LaunchProgress(Russian
                ? $"Обновление не удалось ({e.Message}). Запускаем установленную версию..."
                : $"Update failed ({e.Message}). Starting the installed version...", null));
        }
        token.ThrowIfCancellationRequested();

        // Java, Minecraft, Forge, then launch: 50% → 100%.
        int memory = MemoryMb > 0 ? MemoryMb : AutoMemoryMb();
        await GameRunner.RunAsync(root, gameDir, memory, _channel.Server, session, new Scaled(progress, 0.5, 1.0), token,
            SplitArgs(JvmArgs));
    }

    private static bool HasCompleteInstall(string gameDir)
    {
        var path = Path.Combine(gameDir, ".meowcrafting", "state.json");
        try { return File.Exists(path) && Meowcrafting.Updates.UpdaterState.Load(path).LastSequence > 0; }
        catch { return false; }
    }

    /// <summary>Maps a phase's 0–1 progress into its slice of the overall bar.</summary>
    private sealed class Scaled(IProgress<LaunchProgress> inner, double from, double to) : IProgress<LaunchProgress>
    {
        public void Report(LaunchProgress value) => inner.Report(value with
        {
            Fraction = value.Fraction is { } f ? from + Math.Clamp(f, 0, 1) * (to - from) : null
        });
    }
}

/// <summary>
/// Headless check used by the release process:
/// Meowcrafting --verify-install [folder] installs/updates the pack from the channel and exits.
/// </summary>
internal static class InstallSmokeTest
{
    public static async Task<int> Run(string[] args)
    {
        var channel = ChannelConfig.Load();
        var gameDir = args.Length > 1 ? Path.GetFullPath(args[1])
            : Path.Combine(Path.GetTempPath(), "meowcrafting-verify");
        var progress = new Progress<LaunchProgress>(p =>
            Console.WriteLine(p.Fraction is { } f ? $"[{f,6:P0}] {p.Message}" : $"[  ... ] {p.Message}"));
        try
        {
            await PackUpdater.ApplyAsync(channel.ManifestUrl, channel.PublicKeyPem, gameDir, progress, CancellationToken.None);
            Console.WriteLine($"OK: pack installed in {gameDir}");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAILED: {e.GetType().Name}: {e.Message}");
            return 1;
        }
    }
}
