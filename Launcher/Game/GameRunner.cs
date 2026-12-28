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
    // In Apple Silicon mode ${natives_directory} and ${classpath} are overridden through
    // MLaunchOption.ArgumentDictionary (see BuildLaunchOption), not by editing these templates.
    private static readonly MArgument[] MacOsLegacyJvmArgs =
    [
        new("-Xdock:name=Meowcrafting"),
        new("-XX:+UnlockExperimentalVMOptions"),
        new("-XX:+UseG1GC"),
        new("-XX:G1NewSizePercent=20"),
        new("-XX:G1ReservePercent=20"),
        new("-XX:MaxGCPauseMillis=50"),
        new("-XX:G1HeapRegionSize=16M"),
        new("-Dlog4j2.formatMsgNoLookups=true"),
        new("-Djava.library.path=${natives_directory}"),
        new("-cp"),
        new("${classpath}")
    ];

    // Output that means the arm64 natives or arm64 Java failed, not a mod. Only checked during
    // startup (until the sound engine starts, which is after OpenAL loads) and never in chat lines.
    private static readonly string[] NativeFailureMarkers =
    [
        "UnsatisfiedLinkError", "LWJGLException", "Pixel format not accelerated", "incompatible architecture",
        "Could not initialize class org.lwjgl", "sealing violation",
        "A fatal error has been detected by the Java Runtime Environment"
    ];
    private const string StartupFinishedMarker = "Sound engine started";

    private static bool HasNativeFailureMarker(string text) =>
        NativeFailureMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <param name="repairOnly">Check Java and every Minecraft file against the official lists, then stop without starting the game.</param>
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
        bool preferNativeArm64 = false,
        bool repairOnly = false)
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
                await Java8Runtime.ProbeAsync(javaPath, token).ConfigureAwait(false);
                arm64 = await AppleSiliconNatives.EnsureAsync(fullRoot, SharedHttpClient, ReportJava, token).ConfigureAwait(false);
                GameLog.Info("Apple Silicon mode: arm64 Java and LWJGL 2.9.4 natives.");
            }
            // HttpClient timeouts are OperationCanceledException too; only a real cancel stops the launch.
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                GameLog.Info($"Apple Silicon mode unavailable, using Rosetta instead: {e.Message}");
                platform = Java8Runtime.DetectPlatform(preferNativeArm64: false);
                javaPath = null;
                arm64 = null;
            }
        }

        javaPath ??= await Java8Runtime.EnsureAsync(fullRoot, SharedHttpClient, platform, ReportJava, token).ConfigureAwait(false);
        if (repairOnly)
        {
            try { await Java8Runtime.ProbeAsync(javaPath, token).ConfigureAwait(false); }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                GameLog.Info($"Java doesn't run, downloading it again: {e.Message}");
                javaPath = await Java8Runtime.EnsureAsync(fullRoot, SharedHttpClient, platform, ReportJava, token, reinstall: true).ConfigureAwait(false);
            }
        }
        var rulesContext = Java8Runtime.CreateRulesContext(platform);

        token.ThrowIfCancellationRequested();

        // Phase 2: Prepare CmlLib launcher using isolated root (without Mojang Java extractor)
        var mcPath = new MinecraftPath(fullRoot);
        mcPath.CreateDirs();

        // Phase 3: Minecraft 1.7.10 + Forge 10.13.4.1614 (0.25 -> 0.90)
        // Once installed, everything needed is on disk: no Forge or Mojang version lists, so the
        // game starts offline or while their sites are down. Missing files are still downloaded.
        var installed = repairOnly ? null : await TryLoadInstalledAsync(mcPath, rulesContext, progress, token).ConfigureAwait(false);
        var (launcher, version) = installed
            ?? await InstallAsync(mcPath, rulesContext, javaPath, progress, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        if (repairOnly) return;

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
        if (arm64 is not null)
        {
            // Second pass: same launch, but with the profile's LWJGL 2.9.x jars swapped for 2.9.4.
            var classpath = Arm64Classpath(ReadClasspath(process.StartInfo.Arguments), arm64, launchOption.PathSeparator);
            process.Dispose();
            launchOption = BuildLaunchOption(mcPath, version, javaPath, fullGameDir, session, maxRamMb, minRamMb,
                serverHost, serverPort, platform, extraJvmArgs, arm64, classpath);
            process = launcher.BuildProcess(version, launchOption);
        }
        process.StartInfo.WorkingDirectory = fullGameDir;
        process.StartInfo.UseShellExecute = false;
        // Capture the game's console for the Logs view and crash reports.
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.StandardOutputEncoding = System.Text.Encoding.UTF8;
        process.StartInfo.StandardErrorEncoding = System.Text.Encoding.UTF8;
        process.StartInfo.CreateNoWindow = true;
        process.EnableRaisingEvents = true;
        int nativeFailure = 0, startupFinished = 0;
        // One reader per stream: their lines interleave.
        var stdout = new Log4jReader(GameLog.Add);
        var stderr = new Log4jReader(GameLog.Add);
        void OnGameOutput(Log4jReader reader, string? line)
        {
            if (line is null) return;
            reader.Feed(line);
            if (arm64 is null || Volatile.Read(ref startupFinished) == 1) return;
            if (line.Contains(StartupFinishedMarker, StringComparison.Ordinal)) Volatile.Write(ref startupFinished, 1);
            else if (!line.Contains("[CHAT]", StringComparison.Ordinal) && HasNativeFailureMarker(line))
                Volatile.Write(ref nativeFailure, 1);
        }
        process.OutputDataReceived += (_, e) => OnGameOutput(stdout, e.Data);
        process.ErrorDataReceived += (_, e) => OnGameOutput(stderr, e.Data);
        var startedAt = DateTime.Now;
        process.Exited += (_, _) =>
        {
            int code;
            try { process.WaitForExit(); code = process.ExitCode; } catch (InvalidOperationException) { code = 0; }
            stdout.Flush();
            stderr.Flush();
            var crash = FindCrashReport(fullGameDir, startedAt);
            GameLog.Info($"Minecraft exited with code {code}.");
            string? crashText = null;
            if (crash is not null)
            {
                GameLog.Info($"Crash report: {crash}");
                try { crashText = File.ReadAllText(crash); GameLog.Add(crashText); } catch (IOException) { }
            }
            process.Dispose();
            ClearRunningGame(fullGameDir);
            // Only blame Apple Silicon mode for a crash whose output points at natives or the JVM.
            var arm64Failed = arm64 is not null && code != 0 && Volatile.Read(ref startupFinished) == 0 &&
                (Volatile.Read(ref nativeFailure) == 1 || (crashText is not null && HasNativeFailureMarker(crashText)));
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

    /// <summary>The installed game, checked and completed from local version files, or null if a full install is needed.</summary>
    private static async Task<(MinecraftLauncher, IVersion)?> TryLoadInstalledAsync(
        MinecraftPath mcPath, RulesEvaluatorContext rulesContext, IProgress<LaunchProgress> progress, CancellationToken token)
    {
        if (!File.Exists(mcPath.GetVersionJsonPath(ForgeFullVersionId)) || !File.Exists(mcPath.GetVersionJsonPath(MinecraftVersion)))
            return null;
        try
        {
            var launcher = CreateLauncher(mcPath, rulesContext, localOnly: true);
            var version = await launcher.GetVersionAsync(ForgeFullVersionId, token).ConfigureAwait(false);
            await VerifyFilesAsync(launcher, version, progress, 0.25, token).ConfigureAwait(false);
            return (launcher, version);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            GameLog.Info($"The installed Minecraft is incomplete, installing again: {e.Message}");
            return null;
        }
    }

    private static async Task<(MinecraftLauncher, IVersion)> InstallAsync(
        MinecraftPath mcPath, RulesEvaluatorContext rulesContext, string javaPath, IProgress<LaunchProgress> progress, CancellationToken token)
    {
        Report(progress, "Checking Minecraft 1.7.10 and Forge...", 0.25);
        var launcher = CreateLauncher(mcPath, rulesContext);
        var options = new ForgeInstallOptions
        {
            JavaPath = javaPath,
            RulesContext = rulesContext,
            RulesEvaluator = launcher.RulesEvaluator,
            FileProgress = FileProgress(progress, "Installing Minecraft and Forge", 0.25, 0.65),
            CancellationToken = token,
            SkipIfAlreadyInstalled = true
        };
        var id = await InstallForgeWithoutAdAsync(launcher, options, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var version = await launcher.GetVersionAsync(id, token).ConfigureAwait(false);
        await VerifyFilesAsync(launcher, version, progress, 0.65, token).ConfigureAwait(false);
        return (launcher, version);
    }

    /// <summary>
    /// Checks and completes libraries, assets and log config for the full inheritance chain
    /// (vanilla first, then Forge), even when Forge itself was already installed.
    /// </summary>
    private static async Task VerifyFilesAsync(
        MinecraftLauncher launcher, IVersion version, IProgress<LaunchProgress> progress, double from, CancellationToken token)
    {
        Report(progress, "Checking game files...", from);
        var chain = new List<IVersion>();
        for (IVersion? current = version; current is not null; current = current.ParentVersion) chain.Add(current);
        chain.Reverse();
        var fileProgress = FileProgress(progress, "Checking game files", from, 0.90);
        foreach (var item in chain)
            await launcher.InstallAsync(item, fileProgress, null, token).ConfigureAwait(false);
    }

    private static CallbackProgress<InstallerProgressChangedEventArgs> FileProgress(
        IProgress<LaunchProgress> progress, string label, double from, double to) => new(e =>
    {
        if (e.TotalTasks <= 0) return;
        ReportScaled(progress, $"{label} ({e.ProgressedTasks}/{e.TotalTasks})...", (double)e.ProgressedTasks / e.TotalTasks, from, to);
    });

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

    /// <param name="localOnly">Read only the version files on disk, without Mojang's online version list.</param>
    internal static MinecraftLauncher CreateLauncher(MinecraftPath mcPath, RulesEvaluatorContext rulesContext, bool localOnly = false)
    {
        var parameters = MinecraftLauncherParameters.CreateDefault(mcPath, SharedHttpClient);
        if (localOnly) parameters.VersionLoader = new CmlLib.Core.VersionLoader.LocalJsonVersionLoader(mcPath);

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
        AppleSiliconNatives.Result? arm64 = null,
        string? classpathOverride = null)
    {
        var arguments = new Dictionary<string, string>
        {
            ["game_directory"] = gameDir
        };
        if (arm64 is not null)
        {
            // Apple Silicon mode: arm64 natives folder, and (second pass) the LWJGL 2.9.4 classpath.
            arguments["natives_directory"] = arm64.NativesDirectory;
            if (classpathOverride is not null) arguments["classpath"] = classpathOverride;
        }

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
            ArgumentDictionary = arguments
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
            option.JvmArgumentOverrides = MacOsLegacyJvmArgs;
        }


        return option;
    }

    /// <summary>Reads the -cp value back out of CmlLib's argument string (escaped with quotes if it has spaces).</summary>
    internal static string ReadClasspath(string arguments)
    {
        var i = arguments.IndexOf(" -cp ", StringComparison.Ordinal);
        if (i < 0) throw new InvalidOperationException("The launch command has no classpath.");
        var rest = arguments[(i + 5)..];
        if (rest.StartsWith('"'))
        {
            var end = rest.IndexOf('"', 1);
            if (end < 0) throw new InvalidOperationException("The launch command has a malformed classpath.");
            return rest[1..end];
        }
        var space = rest.IndexOf(' ');
        return space < 0 ? rest : rest[..space];
    }

    /// <summary>The classpath without the profile's LWJGL jars, with the 2.9.4 jars in front (like Prism's LWJGL component).</summary>
    internal static string Arm64Classpath(string classpath, AppleSiliconNatives.Result arm64, string separator)
    {
        static bool IsProfileLwjgl(string entry)
        {
            var e = entry.Replace('\\', '/');
            return e.Contains("/org/lwjgl/lwjgl/lwjgl/", StringComparison.Ordinal)
                || e.Contains("/org/lwjgl/lwjgl/lwjgl_util/", StringComparison.Ordinal);
        }
        var kept = classpath.Split(separator, StringSplitOptions.RemoveEmptyEntries).Where(e => !IsProfileLwjgl(e));
        return string.Join(separator, arm64.ClasspathJars.Concat(kept));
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
        var client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) })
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
