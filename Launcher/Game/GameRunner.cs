using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.FileExtractors;
using CmlLib.Core.Installer.Forge;
using CmlLib.Core.Installer.Forge.Versions;
using CmlLib.Core.Installers;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core.Rules;
using CmlLib.Core.Version;

namespace Meowcrafting;

public static class GameRunner
{
    public const string MinecraftVersion = "1.7.10";
    public const string ForgeVersion = "10.13.4.1614";
    public const string ForgeFullVersionId = "1.7.10-Forge10.13.4.1614-1.7.10";

    private const int MinMemoryMb = 512;
    private const int DefaultMinecraftPort = 25565;

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    // LWJGL 2 (Minecraft 1.7.10) must NOT receive -XstartOnFirstThread on macOS,
    // which CmlLib.Core adds by default for OSX.
    // In Apple Silicon mode the arm64 natives folder replaces CmlLib's x64 one, and the
    // LWJGL 2.9.4 jars go in front of the classpath so they win over the profile's 2.9.x jars.
    private static MArgument[] MacOsLegacyJvmArgs(AppleSiliconNatives.Result? arm64) =>
    [
        new("-Xdock:name=Meowcrafting"),
        new("-XX:+UnlockExperimentalVMOptions"),
        new("-XX:+UseG1GC"),
        new("-XX:G1NewSizePercent=20"),
        new("-XX:G1ReservePercent=20"),
        new("-XX:MaxGCPauseMillis=50"),
        new("-XX:G1HeapRegionSize=16M"),
        new("-Dlog4j2.formatMsgNoLookups=true"),
        new(arm64 is null
            ? "-Djava.library.path=${natives_directory}"
            : "-Djava.library.path=" + arm64.NativesDirectory),
        new("-cp"),
        new(arm64 is null
            ? "${classpath}"
            : string.Join(':', arm64.ClasspathJars) + ":${classpath}")
    ];

    // Lines in the game's output that mean the arm64 natives or arm64 Java failed, not a mod.
    private static readonly string[] NativeFailureMarkers =
    [
        "UnsatisfiedLinkError", "LWJGLException", "Pixel format not accelerated", "incompatible architecture",
        "wrong architecture", "mach-o", "Could not initialize class org.lwjgl", "Library not loaded",
        "A fatal error has been detected by the Java Runtime Environment", "hs_err_pid", "code signature"
    ];

    public static async Task RunAsync(
        string root,
        string gameDir,
        int memoryMb,
        string server,
        MSession session,
        IProgress<LaunchProgress> progress,
        CancellationToken token,
        IReadOnlyList<string>? extraJvmArgs = null,
        Action<GameExit>? onExit = null,
        bool preferNativeArm64 = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDir);
        ArgumentNullException.ThrowIfNull(session);
        token.ThrowIfCancellationRequested();

        var fullRoot = Path.GetFullPath(root);
        var fullGameDir = Path.GetFullPath(gameDir);
        var maxRamMb = Math.Max(MinMemoryMb, memoryMb);
        var minRamMb = Math.Min(1024, maxRamMb);
        var (serverHost, serverPort) = ParseServerAddress(server);

        Directory.CreateDirectory(fullRoot);
        Directory.CreateDirectory(fullGameDir);

        var platform = Java8Runtime.DetectPlatform(preferNativeArm64);
        void ReportJava(string message, double? fraction) => ReportScaled(progress, message, fraction, 0.0, 0.25);

        // Phase 1: Ensure Java 8 runtime (0.00 -> 0.25)
        string? javaPath = null;
        AppleSiliconNatives.Result? arm64 = null;
        if (platform.NativeArm64)
        {
            // Apple Silicon mode: arm64 Java + arm64 LWJGL. Any failure here falls back to Rosetta.
            try
            {
                javaPath = await Java8Runtime.EnsureAsync(fullRoot, SharedHttpClient, platform, ReportJava, token).ConfigureAwait(false);
                arm64 = await AppleSiliconNatives.EnsureAsync(fullRoot, SharedHttpClient, ReportJava, token).ConfigureAwait(false);
                GameLog.Info("Apple Silicon mode: arm64 Java and LWJGL 2.9.4 natives.");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                GameLog.Info($"Apple Silicon mode unavailable, using Rosetta instead: {e.Message}");
                platform = Java8Runtime.DetectPlatform(preferNativeArm64: false);
                javaPath = null;
                arm64 = null;
            }
        }

        javaPath ??= await Java8Runtime.EnsureAsync(fullRoot, SharedHttpClient, platform, ReportJava, token).ConfigureAwait(false);
        var rulesContext = Java8Runtime.CreateRulesContext(platform);

        token.ThrowIfCancellationRequested();

        // Phase 2: Prepare CmlLib launcher using isolated root (without Mojang Java extractor)
        var mcPath = new MinecraftPath(fullRoot);
        mcPath.CreateDirs();

        var launcher = CreateLauncher(mcPath, rulesContext);

        // Phase 3: Install Minecraft 1.7.10 + Forge 10.13.4.1614 (0.25 -> 0.65)
        Report(progress, "Checking Minecraft 1.7.10 and Forge...", 0.25);

        var forgeProgress = new CallbackProgress<InstallerProgressChangedEventArgs>(e =>
        {
            var fraction = e.TotalTasks > 0
                ? Math.Clamp((double)e.ProgressedTasks / e.TotalTasks, 0.0, 1.0)
                : (double?)null;
            var label = string.IsNullOrWhiteSpace(e.Name)
                ? "Installing Forge 1.7.10..."
                : $"Installing {e.Name}...";
            ReportScaled(progress, label, fraction, 0.25, 0.65);
        });

        var forgeOptions = new ForgeInstallOptions
        {
            JavaPath = javaPath,
            RulesContext = rulesContext,
            RulesEvaluator = launcher.RulesEvaluator,
            FileProgress = forgeProgress,
            CancellationToken = token,
            SkipIfAlreadyInstalled = true
        };

        var installedVersionId = await InstallForgeWithoutAdAsync(launcher, forgeOptions, token)
            .ConfigureAwait(false);

        token.ThrowIfCancellationRequested();

        // Phase 4: Verify and install all vanilla + Forge libraries, assets, and log config (0.65 -> 0.90)
        Report(progress, "Verifying game files and libraries...", 0.65);

        var version = await launcher.GetVersionAsync(installedVersionId, token).ConfigureAwait(false);

        var verifyProgress = new CallbackProgress<InstallerProgressChangedEventArgs>(e =>
        {
            var fraction = e.TotalTasks > 0
                ? Math.Clamp((double)e.ProgressedTasks / e.TotalTasks, 0.0, 1.0)
                : (double?)null;
            var label = string.IsNullOrWhiteSpace(e.Name)
                ? "Downloading game files..."
                : $"Checking {e.Name}...";
            ReportScaled(progress, label, fraction, 0.65, 0.90);
        });

        // Verify the full inheritance chain (vanilla 1.7.10 parent first, then Forge)
        // so assets, vanilla libs, and platform natives are always complete even when
        // ForgeInstaller skips re-installing an already-present Forge profile.
        var versionsToVerify = new List<IVersion>();
        for (var current = version; current is not null; current = current.ParentVersion)
        {
            versionsToVerify.Add(current);
        }
        versionsToVerify.Reverse();

        foreach (var ver in versionsToVerify)
        {
            await launcher.InstallAsync(ver, verifyProgress, null, token).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();

        // Phase 5: Extract platform natives & build launch process (0.90 -> 0.98)
        Report(progress, "Extracting native libraries...", 0.92);

        var launchOption = BuildLaunchOption(
            mcPath,
            version,
            javaPath,
            fullGameDir,
            session,
            maxRamMb,
            minRamMb,
            serverHost,
            serverPort,
            platform,
            extraJvmArgs,
            arm64);

        var process = launcher.BuildProcess(version, launchOption);
        process.StartInfo.WorkingDirectory = fullGameDir;
        process.StartInfo.UseShellExecute = false;
        // Capture the game's console for the Logs view and crash reports.
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.StandardOutputEncoding = System.Text.Encoding.UTF8;
        process.StartInfo.StandardErrorEncoding = System.Text.Encoding.UTF8;
        process.StartInfo.CreateNoWindow = true;
        process.EnableRaisingEvents = true;
        var nativeFailure = false;
        void OnGameOutput(string? line)
        {
            GameLog.Game(line);
            if (arm64 is not null && line is not null && !nativeFailure &&
                NativeFailureMarkers.Any(m => line.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                nativeFailure = true;
            }
        }
        process.OutputDataReceived += (_, e) => OnGameOutput(e.Data);
        process.ErrorDataReceived += (_, e) => OnGameOutput(e.Data);
        var startedAt = DateTime.Now;
        process.Exited += (_, _) =>
        {
            int code;
            try { process.WaitForExit(); code = process.ExitCode; } catch (InvalidOperationException) { code = 0; }
            var crash = FindCrashReport(fullGameDir, startedAt);
            GameLog.Info($"Minecraft exited with code {code}.");
            if (crash is not null)
            {
                GameLog.Info($"Crash report: {crash}");
                try { GameLog.Add(File.ReadAllText(crash)); } catch (IOException) { }
            }
            process.Dispose();
            ClearRunningGame(fullGameDir);
            // Only blame Apple Silicon mode for a crash whose output points at natives or the JVM.
            var arm64Failed = arm64 is not null && code != 0 && nativeFailure;
            if (arm64Failed) GameLog.Info("The crash looks like an Apple Silicon mode problem.");
            onExit?.Invoke(new GameExit(code, crash, arm64Failed));
        };

        token.ThrowIfCancellationRequested();

        // Phase 6: Start the game process (never log arguments/tokens).
        Report(progress, "Launching Minecraft...", 0.98);
        bool started;
        try
        {
            started = process.Start();
        }
        catch (Exception ex)
        {
            process.Dispose();
            throw new InvalidOperationException($"Failed to start Minecraft process: {ex.Message}");
        }

        if (!started)
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start the Minecraft process.");
        }

        RecordRunningGame(fullGameDir, process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        GameLog.Info($"Minecraft started (Java {javaPath}, {maxRamMb} MB{(arm64 is not null ? ", Apple Silicon mode" : platform.RequiresRosetta ? ", Rosetta" : "")}).");
        Report(progress, "Minecraft started.", 1.0);
    }

    // ── one game at a time ──────────────────────────────────────────────────
    // The running game's PID and start time are kept in the game folder, so any launcher
    // instance (or a restarted one) can tell that Minecraft is still running there.
    private static string RunningFile(string gameDir) => Path.Combine(gameDir, ".meowcrafting", "game.pid");

    private static void RecordRunningGame(string gameDir, System.Diagnostics.Process process)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RunningFile(gameDir))!);
            File.WriteAllText(RunningFile(gameDir), $"{process.Id}\n{process.StartTime.ToUniversalTime().Ticks}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    private static void ClearRunningGame(string gameDir)
    {
        try { File.Delete(RunningFile(gameDir)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>True if a Minecraft started by this launcher is still running from this game folder.</summary>
    public static bool IsGameRunning(string gameDir)
    {
        try
        {
            var path = RunningFile(Path.GetFullPath(gameDir));
            if (!File.Exists(path)) return false;
            var parts = File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || !int.TryParse(parts[0], out int pid) || !long.TryParse(parts[1], out long ticks)) return false;
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            if (p.HasExited) return false;
            // Guard against PID reuse: the start time must match.
            return Math.Abs(p.StartTime.ToUniversalTime().Ticks - ticks) < TimeSpan.TicksPerSecond;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static string? FindCrashReport(string gameDir, DateTime since)
    {
        try
        {
            var dir = new DirectoryInfo(Path.Combine(gameDir, "crash-reports"));
            if (!dir.Exists) return null;
            return dir.GetFiles("crash-*.txt")
                .Where(f => f.LastWriteTime >= since.AddSeconds(-5))
                .OrderByDescending(f => f.LastWriteTime)
                .FirstOrDefault()?.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // CmlLib's ForgeInstaller.Install() always opens Forge's adfoc.us page in the
    // player's browser after installing. This mirrors its InstallerRunner using the
    // library's public pieces, minus that popup.
    private static async Task<string> InstallForgeWithoutAdAsync(
        MinecraftLauncher launcher, ForgeInstallOptions options, CancellationToken token)
    {
        var versions = await new ForgeVersionLoader(SharedHttpClient)
            .GetForgeVersions(MinecraftVersion).ConfigureAwait(false);
        var forge = versions.FirstOrDefault(v => v.ForgeVersionName == ForgeVersion)
            ?? throw new InvalidOperationException($"Forge {ForgeVersion} was not found for Minecraft {MinecraftVersion}.");
        var installer = new ForgeInstallerVersionMapper().CreateInstaller(forge);

        try
        {
            await launcher.GetVersionAsync(installer.VersionName, token).ConfigureAwait(false);
            return installer.VersionName;
        }
        catch (KeyNotFoundException)
        {
        }

        var vanilla = await launcher.GetVersionAsync(MinecraftVersion, token).ConfigureAwait(false);
        await launcher.InstallAsync(vanilla, options.FileProgress, options.ByteProgress, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await installer.Install(launcher.MinecraftPath, launcher.GameInstaller, options).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await launcher.GetAllVersionsAsync(token).ConfigureAwait(false);
        return installer.VersionName;
    }

    internal static MinecraftLauncher CreateLauncher(MinecraftPath mcPath, RulesEvaluatorContext rulesContext)
    {
        var parameters = MinecraftLauncherParameters.CreateDefault(mcPath, SharedHttpClient);

        // We manage Java 8 ourselves via Java8Runtime (Temurin x64, or Azul Zulu arm64 on Apple Silicon).
        // Remove Mojang's JavaFileExtractor so CmlLib does not download a second legacy JRE.
        if (parameters.FileExtractors is not null)
        {
            var javaExtractors = parameters.FileExtractors
                .Where(e => e is JavaFileExtractor or LegacyJavaFileExtractor)
                .ToList();
            foreach (var extractor in javaExtractors)
            {
                parameters.FileExtractors.Remove(extractor);
            }
        }

        var launcher = new MinecraftLauncher(parameters)
        {
            RulesContext = rulesContext
        };
        return launcher;
    }

    internal static MLaunchOption BuildLaunchOption(
        MinecraftPath mcPath,
        IVersion version,
        string javaPath,
        string gameDir,
        MSession session,
        int maxRamMb,
        int minRamMb,
        string? serverHost,
        int serverPort,
        Java8Runtime.PlatformInfo platform,
        IReadOnlyList<string>? extraJvmArgs = null,
        AppleSiliconNatives.Result? arm64 = null)
    {
        var option = new MLaunchOption
        {
            Path = mcPath,
            StartVersion = version,
            JavaPath = javaPath,
            Session = session,
            MaximumRamMb = maxRamMb,
            MinimumRamMb = minRamMb,
            // No DockName: CmlLib emits it as "-Xdock:name <value>" (two tokens) on every OS, and
            // Java on Windows/Linux refuses to start with -Xdock. macOS gets -Xdock:name=... below.
            VersionType = "Meowcrafting",
            ArgumentDictionary = new Dictionary<string, string>
            {
                ["game_directory"] = gameDir
            }
        };

        if (!string.IsNullOrEmpty(serverHost))
        {
            option.ServerIp = serverHost;
            option.ServerPort = serverPort;
        }

        if (extraJvmArgs is { Count: > 0 })
        {
            // Player-supplied Java arguments from Settings, appended after the defaults.
            option.ExtraJvmArguments = extraJvmArgs.Select(a => new MArgument(a)).ToArray();
        }

        if (OperatingSystem.IsMacOS() || platform.LauncherOsName == LauncherOSRule.OSX)
        {
            option.JvmArgumentOverrides = MacOsLegacyJvmArgs(arm64);
        }

        return option;
    }

    internal static (string? Host, int Port) ParseServerAddress(string? server)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            return (null, DefaultMinecraftPort);
        }

        var trimmed = server.Trim().TrimEnd('/');
        if (trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("Server address must not contain whitespace or control characters.", nameof(server));
        }

        string host;
        int port = DefaultMinecraftPort;

        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket < 0)
            {
                throw new ArgumentException("Invalid IPv6 server address.", nameof(server));
            }

            host = trimmed[1..closeBracket];
            var rest = trimmed[(closeBracket + 1)..];
            if (rest.Length > 0)
            {
                if (!rest.StartsWith(':') || !TryParsePort(rest[1..], out port))
                {
                    throw new ArgumentException("Invalid server port.", nameof(server));
                }
            }
        }
        else
        {
            var firstColon = trimmed.IndexOf(':');
            var lastColon = trimmed.LastIndexOf(':');
            if (firstColon >= 0 && firstColon == lastColon)
            {
                host = trimmed[..firstColon];
                var portText = trimmed[(firstColon + 1)..];
                if (!TryParsePort(portText, out port))
                {
                    throw new ArgumentException("Invalid server port.", nameof(server));
                }
            }
            else
            {
                host = trimmed;
            }
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("Server host cannot be empty.", nameof(server));
        }

        return (host, port);
    }

    private static bool TryParsePort(string text, out int port) =>
        int.TryParse(text, out port) && port is >= 1 and <= 65535;

    private static void ReportScaled(
        IProgress<LaunchProgress>? progress,
        string message,
        double? innerFraction,
        double rangeStart,
        double rangeEnd)
    {
        if (progress is null)
        {
            return;
        }

        double? scaled = innerFraction.HasValue
            ? Math.Clamp(rangeStart + Math.Clamp(innerFraction.Value, 0.0, 1.0) * (rangeEnd - rangeStart), 0.0, 1.0)
            : null;
        progress.Report(new LaunchProgress(message, scaled));
    }

    private static void Report(IProgress<LaunchProgress>? progress, string message, double? fraction)
    {
        if (progress is null)
        {
            return;
        }

        double? clamped = fraction.HasValue ? Math.Clamp(fraction.Value, 0.0, 1.0) : null;
        progress.Report(new LaunchProgress(message, clamped));
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Meowcrafting-Launcher/0.1");
        return client;
    }

    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
