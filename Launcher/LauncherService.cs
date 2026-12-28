using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using CmlLib.Core.Auth;

namespace Meowcrafting;

/// <param name="Transfer">Set while the modpack downloads: size, speed and time left.</param>
/// <param name="UpdateFailed">Set when the update failed and the installed version starts instead: the reason.</param>
public sealed record LaunchProgress(string Message, double? Fraction, SignInCode? SignIn = null, string? SignedInAs = null,
    TransferProgress? Transfer = null, string? UpdateFailed = null);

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
    /// <summary>Apple Silicon Macs: run arm64 Java + natives (null = default, on). Off = Rosetta.</summary>
    public bool? AppleSiliconNative { get; set; }
}

public sealed partial class LauncherService
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meowcrafting");
    private static readonly string SettingsFile = Path.Combine(SettingsDir, "settings.json");

    private readonly ChannelConfig _channel = ChannelConfig.Load();
    private readonly LauncherSettings _settings = LoadSettings();
    private MicrosoftLogin? _microsoftLogin;
    private MicrosoftLogin _microsoft => _microsoftLogin ??= new MicrosoftLogin(_channel.MicrosoftClientId, SettingsDir);

    public bool Russian { get => _settings.Russian; set => _settings.Russian = value; }
    public bool UseMicrosoft { get => _settings.UseMicrosoft; set => _settings.UseMicrosoft = value; }
    public int MemoryMb { get => _settings.MemoryMb; set => _settings.MemoryMb = value; }
    public string? Nickname { get => _settings.Nickname; set => _settings.Nickname = value; }
    public string? JvmArgs { get => _settings.JvmArgs; set => _settings.JvmArgs = value; }

    /// <summary>True on an Apple Silicon Mac, where the Apple Silicon mode setting applies.</summary>
    public static bool IsAppleSilicon { get; } = Java8Runtime.IsAppleSilicon()
        || Environment.GetEnvironmentVariable("MEOWCRAFTING_SHOW_APPLE_SILICON") == "1";

    public bool AppleSiliconNative
    {
        get => _settings.AppleSiliconNative ?? true;
        set => _settings.AppleSiliconNative = value;
    }

    // MEOWCRAFTING_APPLE_SILICON=0/1 forces the mode for testing without touching settings.
    private static string? AppleSiliconOverride =>
        Environment.GetEnvironmentVariable("MEOWCRAFTING_APPLE_SILICON") switch { "0" => "0", "1" => "1", _ => null };
    private bool UseAppleSiliconNative => AppleSiliconOverride is { } v ? v == "1" : AppleSiliconNative;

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

    private readonly object _saveLock = new();

    // Called from the UI thread and from the game-exit callback (thread pool), so serialize writes.
    public void SaveSettings()
    {
        lock (_saveLock)
        {
            Directory.CreateDirectory(SettingsDir);
            var temp = $"{SettingsFile}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(_settings, ChannelConfig.Json));
                File.Move(temp, SettingsFile, overwrite: true);
            }
            finally
            {
                try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private string EnsureInstallDir()
    {
        var installed = _settings.InstallDir is { Length: > 0 } existing && HasCompleteInstall(GameDirOf(existing));
        var dir = InstallLocation.Resolve(_settings.InstallDir, Russian, installed);
        if (!string.Equals(dir, _settings.InstallDir, StringComparison.OrdinalIgnoreCase))
        {
            _settings.InstallDir = dir;
            SaveSettings();
        }
        return dir;
    }

    /// <summary>The game folder from the settings, or null before the first install. Never touches the disk.</summary>
    private string? KnownGameDir => _settings.InstallDir is { Length: > 0 } root ? GameDirOf(root) : null;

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
        OpenFolderPath(Directory.Exists(GameDirOf(root)) ? GameDirOf(root) : root);
    }

    public static void OpenFolderPath(string target)
    {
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

    /// <summary>
    /// Restores modpack files and configs, Java and Minecraft files. Worlds, options, keybinds and the
    /// server list stay; replaced configs are copied to .meowcrafting/repair-backup.
    /// </summary>
    /// <returns>How many modpack files were restored.</returns>
    public Task<int> RepairAsync(IProgress<LaunchProgress> progress, CancellationToken token) => ExplainErrorsAsync(async () =>
    {
        GameLog.BeginSession();
        GameLog.Info("Repair started.");
        var root = EnsureInstallDir();
        var gameDir = GameDirOf(root);
        Directory.CreateDirectory(gameDir);
        ThrowIfGameRunning(gameDir);
        int restored;
        try
        {
            restored = await PackUpdater.ApplyAsync(_channel.ManifestUrl, _channel.PublicKeyPem, gameDir,
                new Scaled(progress, 0.0, 0.5), token, repair: true);
        }
        catch (PackLockedException e) { throw new InvalidOperationException(PackLockedText, e); }
        await GameRunner.RunAsync(root, gameDir, AutoMemoryMb(), _channel.Server, MSession.CreateOfflineSession("Repair"),
            new Scaled(progress, 0.5, 1.0), token, preferNativeArm64: UseAppleSiliconNative, repairOnly: true);
        GameLog.Info($"Repair finished, {restored} modpack files restored.");
        return restored;
    }, token);

    public Task PlayAsync(IProgress<LaunchProgress> progress, CancellationToken token, Action<GameExit>? onGameExit = null) =>
        ExplainErrorsAsync(async () => { await PlayCoreAsync(progress, token, onGameExit); return 0; }, token);

    /// <summary>HttpClient reports a timeout as a cancellation. Only the Cancel button may look like one.</summary>
    private async Task<T> ExplainErrorsAsync<T>(Func<Task<T>> work, CancellationToken token)
    {
        try { return await work(); }
        catch (Exception e) when (!token.IsCancellationRequested && e is OperationCanceledException or NotEnoughSpaceException)
        {
            throw new InvalidOperationException(Explain(e), e);
        }
    }

    private string Explain(Exception e) => e switch
    {
        OperationCanceledException => Russian
            ? "Сервер не ответил вовремя. Проверьте интернет и попробуйте ещё раз. Загруженные файлы сборки сохранены."
            : "The connection timed out. Check your internet and try again. Modpack files you already downloaded are kept.",
        NotEnoughSpaceException s => Russian
            ? $"Мало места на диске: нужно {s.RequiredBytes >> 20} МБ, свободно {s.FreeBytes >> 20} МБ."
            : $"Not enough disk space: {s.RequiredBytes >> 20} MB needed, {s.FreeBytes >> 20} MB free.",
        _ => e.Message,
    };

    private string PackLockedText => Russian
        ? "Игра уже устанавливается или обновляется в другом окне Meowcrafting."
        : "Another Meowcrafting window is already installing or updating the game.";

    private void ThrowIfGameRunning(string gameDir)
    {
        if (GameRunner.IsGameRunning(gameDir))
            throw new InvalidOperationException(Russian
                ? "Minecraft уже запущен. Закройте его и попробуйте ещё раз."
                : "Minecraft is already running. Close it and try again.");
    }

    /// <summary>Zips logs, crash reports and system details. Returns the zip's path.</summary>
    public string SaveReport()
    {
        var gameDir = KnownGameDir is { } dir && Directory.Exists(dir) ? dir : null;
        var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string free = "unknown";
        if (gameDir is not null)
        {
            managed.UnionWith(Meowcrafting.Updates.UpdaterState.Load(Path.Combine(gameDir, ".meowcrafting", "state.json")).ManagedFiles.Keys);
            try { free = $"{InstallLocation.FreeBytes(gameDir) >> 20} MB"; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        var details = string.Join(Environment.NewLine,
            $"Meowcrafting report, {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}",
            $"Launcher: {LauncherVersion}",
            $"Modpack: {InstalledPackVersion() ?? "not installed"}",
            $"System: {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})",
            $"System memory: {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20} MB",
            $"Game memory: {(MemoryMb > 0 ? $"{MemoryMb} MB (set by player)" : $"{AutoMemoryMb()} MB (automatic)")}",
            $"Java arguments: {(string.IsNullOrWhiteSpace(JvmArgs) ? "default" : JvmArgs)}",
            $"Account: {(UseMicrosoft ? "Microsoft" : "nickname")}",
            IsAppleSilicon ? $"Apple Silicon mode: {(UseAppleSiliconNative ? "on" : "off")}" : "",
            $"Game folder: {gameDir ?? "not created"}",
            $"Free disk space: {free}",
            "");
        return BugReport.Save(gameDir, details, managed);
    }

    private async Task PlayCoreAsync(IProgress<LaunchProgress> progress, CancellationToken token, Action<GameExit>? onGameExit)
    {
        GameLog.BeginSession();
        GameLog.Info($"Play pressed ({(UseMicrosoft ? "Microsoft" : "nickname")}, {Environment.OSVersion}, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}).");
        var nickname = (Nickname ?? "").Trim();
        if (!UseMicrosoft && !NicknamePattern().IsMatch(nickname))
            throw new InvalidOperationException(Russian
                ? "Ник должен быть от 3 до 16 символов: латинские буквы, цифры и _."
                : "Nicknames must be 3 to 16 characters: English letters, digits and _.");

        var root = EnsureInstallDir();
        var gameDir = GameDirOf(root);
        Directory.CreateDirectory(gameDir);

        // One game at a time, even across launcher windows or restarts. Checked before the
        // modpack update so files are never replaced under a running game.
        ThrowIfGameRunning(gameDir);

        // Sign in first, so a failed login doesn't cost the player a 600 MB download.
        MSession session;
        if (UseMicrosoft)
        {
            progress.Report(new LaunchProgress(Russian ? "Вход через Microsoft..." : "Signing in with Microsoft...", null));
            try
            {
                session = await _microsoft.SignInAsync(code =>
                {
                    var url = code.Url.Contains('?') ? code.Url : $"{code.Url}?otc={Uri.EscapeDataString(code.Code)}";
                    progress.Report(new LaunchProgress(Russian
                        ? "Подтвердите вход в браузере. Если страница попросит код, введите:"
                        : "Confirm the sign-in in your browser. If it asks for a code, enter:", null, code with { Url = url }));
                }, token);
            }
            catch (MicrosoftLoginException e)
            {
                throw new InvalidOperationException(MicrosoftErrorText(e), e);
            }
            catch (HttpRequestException e)
            {
                throw new InvalidOperationException(Russian
                    ? $"Не удалось связаться с Microsoft: {e.Message}"
                    : $"Couldn't reach Microsoft: {e.Message}", e);
            }
            progress.Report(new LaunchProgress(Russian ? $"Вы вошли как {session.Username}" : $"Signed in as {session.Username}",
                null, SignedInAs: session.Username));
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
        catch (PackLockedException e)
        {
            // Never play while another window is rewriting the files.
            throw new InvalidOperationException(PackLockedText, e);
        }
        catch (Exception e) when (!token.IsCancellationRequested
            && HasCompleteInstall(gameDir))
        {
            // Update failed (offline, slow, GitHub hiccup) but a verified install exists:
            // play the installed version instead of locking the player out.
            GameLog.Info($"Modpack update failed, playing the installed version: {e.Message}");
            progress.Report(new LaunchProgress(Russian
                ? "Запускаем установленную версию..."
                : "Starting the installed version...", null, UpdateFailed: Explain(e)));
        }
        token.ThrowIfCancellationRequested();

        // Java, Minecraft, Forge, then launch: 50% → 100%.
        int memory = MemoryMb > 0 ? MemoryMb : AutoMemoryMb();
        await GameRunner.RunAsync(root, gameDir, memory, _channel.Server, session, new Scaled(progress, 0.5, 1.0), token,
            SplitArgs(JvmArgs), exit =>
            {
                if (exit.AppleSiliconFailed && AppleSiliconOverride is not null)
                {
                    // Forced by the environment: leave settings alone and report it as a normal crash.
                    GameLog.Info("Apple Silicon mode failed (forced by MEOWCRAFTING_APPLE_SILICON, settings unchanged).");
                    exit = exit with { AppleSiliconFailed = false };
                }
                else if (exit.AppleSiliconFailed)
                {
                    // Next Play uses Rosetta; the player can turn Apple Silicon mode back on in Settings.
                    AppleSiliconNative = false;
                    try { SaveSettings(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    GameLog.Info("Switched to Rosetta mode for the next launch.");
                }
                onGameExit?.Invoke(exit);
            },
            preferNativeArm64: UseAppleSiliconNative);
    }

    public static string LauncherVersion => SelfUpdater.FormatVersion(SelfUpdater.GetCurrentVersion());

    /// <summary>Version of the modpack currently installed, or null if it isn't installed yet.</summary>
    public string? InstalledPackVersion()
    {
        try
        {
            if (KnownGameDir is not { } gameDir) return null;
            var path = Path.Combine(gameDir, ".meowcrafting", "state.json");
            if (!File.Exists(path)) return null;
            var state = Meowcrafting.Updates.UpdaterState.Load(path);
            return state.LastSequence > 0 && !string.IsNullOrWhiteSpace(state.LastVersion) ? state.LastVersion : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>True while a Minecraft started from this install is running (any launcher instance).</summary>
    public bool IsGameRunning() => KnownGameDir is { } gameDir && GameRunner.IsGameRunning(gameDir);

    /// <summary>Name of the signed-in Microsoft account, or null.</summary>
    public string? MicrosoftAccountName => _microsoft.CachedName;

    public void SignOutMicrosoft() => _microsoft.SignOut();

    private string MicrosoftErrorText(MicrosoftLoginException e) => (e.Kind, Russian) switch
    {
        (MicrosoftLoginError.Declined, true) => "Вход отменён.",
        (MicrosoftLoginError.Declined, false) => "Sign-in was cancelled.",
        (MicrosoftLoginError.Expired, true) => "Время на вход истекло. Нажмите «Играть» ещё раз.",
        (MicrosoftLoginError.Expired, false) => "The sign-in code expired. Press Play to try again.",
        (MicrosoftLoginError.NoMinecraft, true) => "На этом аккаунте нет Minecraft: Java Edition. Используйте вкладку «Ник».",
        (MicrosoftLoginError.NoMinecraft, false) => "This account doesn't own Minecraft: Java Edition. Use the Nickname tab.",
        (MicrosoftLoginError.NoXboxProfile, true) => "У аккаунта нет профиля Xbox. Войдите один раз на minecraft.net и попробуйте снова.",
        (MicrosoftLoginError.NoXboxProfile, false) => "This account has no Xbox profile. Sign in once at minecraft.net, then try again.",
        (MicrosoftLoginError.ChildAccount, true) => "Детский аккаунт: взрослый должен добавить его в семейную группу Microsoft.",
        (MicrosoftLoginError.ChildAccount, false) => "This is a child account. An adult needs to add it to a Microsoft family group.",
        (MicrosoftLoginError.AdultVerification, true) => "Xbox требует подтвердить возраст на xbox.com.",
        (MicrosoftLoginError.AdultVerification, false) => "Xbox needs age verification on xbox.com first.",
        (MicrosoftLoginError.XboxUnavailableInRegion, true) => "Xbox Live недоступен в вашей стране.",
        (MicrosoftLoginError.XboxUnavailableInRegion, false) => "Xbox Live isn't available in your country.",
        (_, true) => $"Не удалось войти через Microsoft: {e.Detail}",
        (_, false) => $"Microsoft sign-in failed: {e.Detail}",
    };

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
