using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Meowcrafting;

/// <summary>
/// Main launcher window. Uses the stock Fluent controls and, on Windows, a Mica
/// backdrop under an extended title bar so it looks like a native Windows app.
/// </summary>
public sealed class MainWindow : Window
{
    private const string RulesUrl = "https://docs.google.com/document/d/1jZVKZDlldJSzJ_mmECzVlLktea3Y4s1zTH6or4UlGeM";
    private const double TitleBarHeight = 32;
    private const double MacTitleBarHeight = 28;

    private readonly LauncherService _service;
    private readonly SnowfallOverlay _snowfall;
    private readonly SettingsDialog _settings;

    private readonly HyperlinkButton _rulesLink;
    private readonly HyperlinkButton _logsLink;
    private readonly LogsDialog _logs;
    private readonly StackPanel _errorActions;
    private readonly Button _errorReport;
    private readonly Button _errorView;
    private readonly Button _settingsButton;
    private readonly AccountSwitch _accountSwitch;
    private readonly TextBox _nicknameInput;
    private readonly Border _microsoftNote;
    private readonly TextBlock _microsoftNoteText;
    private readonly HyperlinkButton _signOutLink;
    private readonly Control _signedInCheck;
    private readonly StackPanel _signInPanel;
    private readonly SelectableTextBlock _signInCode;
    private readonly HyperlinkButton _signInLink;
    private readonly TextBlock _signInCopied;
    private readonly Button _playButton;
    private readonly Button _cancelButton;
    private readonly StackPanel _statusPanel;
    private readonly TextBlock _statusText;
    private readonly ProgressBar _progressBar;
    private readonly Border _errorBar;
    private readonly Border _errorIcon;
    private readonly TextBlock _versionText;
    private readonly Border _updateBar;
    private readonly TextBlock _updateText;
    private readonly Button _restartButton;
    private string? _updateVersion;
    private readonly TextBlock _errorTitle;
    private readonly SelectableTextBlock _errorMessage;

    private bool _russian;
    private bool _useMicrosoft;
    private int _memoryMb;
    private bool _isLaunching;
    private bool _gameRunning;
    private bool _isCancelling;
    private bool _isRepairing;
    private bool _errorIsWarning;
    private CancellationTokenSource? _launchCts;
    private Func<bool, string>? _errorTitleFor;
    private Func<bool, string>? _errorDetailFor;
    private Func<bool, string>? _statusFor;

    public MainWindow(LauncherService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _russian = _service.Russian;
        _useMicrosoft = _service.UseMicrosoft;
        _memoryMb = Math.Max(0, _service.MemoryMb);

        Width = 640;
        Height = 450;
        MinWidth = 560;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = Strings.WindowTitle(_russian);
        try
        {
            using var icon = AssetLoader.Open(new Uri("avares://Meowcrafting/UI/Assets/cat-icon.png"));
            Icon = new WindowIcon(new Bitmap(icon));
        }
        catch (Exception e) when (e is System.IO.FileNotFoundException or InvalidOperationException)
        {
        }

        PlatformLook.Apply(this);
        var look = PlatformLook.Current;
        bool windows = look == Look.Windows && OperatingSystem.IsWindows();
        double top = 20;
        if (PlatformLook.NativeChrome)
        {
            // Windows: Mica (11) or acrylic (10) under an extended title bar.
            // macOS: vibrancy under a unified title bar, traffic lights on top.
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = windows ? TitleBarHeight : MacTitleBarHeight;
            TransparencyLevelHint = windows
                ? new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None }
                : new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None };
            Background = Brushes.Transparent;
            PropertyChanged += (_, e) =>
            {
                if (e.Property == ActualTransparencyLevelProperty) ApplyBackdropFallback();
            };
            top = windows ? TitleBarHeight + 4 : MacTitleBarHeight + 6;
        }
        else
        {
            Background = new SolidColorBrush(PlatformLook.WindowColor);
        }

        var root = new Grid();

        _snowfall = new SnowfallOverlay { IsHitTestVisible = false };
        root.Children.Add(_snowfall);

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto"),
            Margin = new Thickness(32, top, 32, 12),
        };

        // Header: name on the left, Rules and Settings on the right.
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = "Meowcrafting",
            FontSize = 28,
            FontFamily = PlatformLook.TitleFont ?? FontFamily.Default,
            FontWeight = look == Look.Gnome ? FontWeight.Bold : FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _rulesLink = new HyperlinkButton
        {
            NavigateUri = new Uri(RulesUrl),
            VerticalAlignment = VerticalAlignment.Center,
        };
        // Windows links use the accent colour, which can be grey; keep them readable there.
        if (look == Look.Windows) _rulesLink.Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255));
        _logsLink = new HyperlinkButton { VerticalAlignment = VerticalAlignment.Center };
        if (look == Look.Windows) _logsLink.Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255));
        _logsLink.Click += (_, _) => OpenLogs();
        Grid.SetColumn(_logsLink, 1);
        header.Children.Add(_logsLink);
        Grid.SetColumn(_rulesLink, 2);
        header.Children.Add(_rulesLink);
        _settingsButton = new Button
        {
            Content = GearIcon(windows),
            Background = Brushes.Transparent,
            MinHeight = 0,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8),
            Margin = new Thickness(4, 0, -8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _settingsButton.Classes.Add("subtle");
        _settingsButton.Click += (_, _) => OpenSettings();
        Grid.SetColumn(_settingsButton, 3);
        header.Children.Add(_settingsButton);
        layout.Children.Add(header);

        // Error bar (Windows InfoBar style), shown only on errors.
        _errorBar = new Border
        {
            IsVisible = false,
            MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(14, 10, 6, 10),
            CornerRadius = new CornerRadius(4),
            BorderBrush = new SolidColorBrush(Color.FromArgb(25, 0, 0, 0)),
            BorderThickness = new Thickness(1),
        };
        var errorGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        _errorIcon = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 2, 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = "!",
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.Black,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        errorGrid.Children.Add(_errorIcon);
        var errorText = new StackPanel { Spacing = 2 };
        _errorTitle = new TextBlock { FontWeight = FontWeight.SemiBold };
        _errorMessage = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
        errorText.Children.Add(_errorTitle);
        errorText.Children.Add(_errorMessage);
        _errorReport = new Button { Padding = new Thickness(12, 4), MinHeight = 0 };
        _errorReport.Click += async (_, _) =>
        {
            _errorReport.IsEnabled = false;
            _errorReport.Content = await SaveReportAsync() ? Strings.ReportSaved(_russian) : Strings.ReportFailed(_russian);
            _errorReport.IsEnabled = true;
        };
        _errorView = new Button { Padding = new Thickness(12, 4), MinHeight = 0 };
        _errorView.Click += (_, _) => OpenLogs();
        _errorActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        _errorActions.Children.Add(_errorReport);
        _errorActions.Children.Add(_errorView);
        errorText.Children.Add(_errorActions);
        Grid.SetColumn(errorText, 1);
        errorGrid.Children.Add(errorText);
        var errorClose = new Button
        {
            Content = windows
                ? new TextBlock { Text = "\uE711", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12 }
                : "×",
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 6),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Top,
        };
        errorClose.Classes.Add("subtle");
        errorClose.Click += (_, _) => ClearError();
        Grid.SetColumn(errorClose, 2);
        errorGrid.Children.Add(errorClose);
        _errorBar.Child = errorGrid;
        Grid.SetRow(_errorBar, 2);
        layout.Children.Add(_errorBar);

        // Launcher update: downloaded in the background, installed only when the player clicks Restart.
        _updateText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _restartButton = new Button { Padding = new Thickness(14, 4), MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
        _restartButton.Classes.Add("accent");
        _restartButton.Click += (_, _) => RestartIntoUpdate();
        var updateRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,Auto") };
        updateRow.Children.Add(_updateText);
        Grid.SetColumn(_restartButton, 2);
        updateRow.Children.Add(_restartButton);
        _updateBar = new Border
        {
            IsVisible = false,
            MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 16, 0, 0),
            Padding = new Thickness(14, 8, 8, 8),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            Child = updateRow,
        };
        Grid.SetRow(_updateBar, 1);
        layout.Children.Add(_updateBar);

        // Account, name and Play.
        var bottom = new StackPanel { Spacing = 10 };

        _accountSwitch = new AccountSwitch(_useMicrosoft ? 1 : 0);
        _accountSwitch.Changed += i => SetAccountMode(i == 1);
        bottom.Children.Add(_accountSwitch);

        _statusPanel = new StackPanel { Spacing = 6, IsVisible = false };
        _statusText = new TextBlock { FontSize = 12, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis };
        _progressBar = new ProgressBar { Minimum = 0, Maximum = 1, MinWidth = 0 };
        _statusPanel.Children.Add(_statusText);

        // Device-code sign-in: the code, and a link back to the page if the browser tab was closed.
        _signInPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, IsVisible = false };
        _signInCode = new SelectableTextBlock
        {
            FontSize = 24,
            FontWeight = FontWeight.SemiBold,
            LetterSpacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _signInLink = new HyperlinkButton { VerticalAlignment = VerticalAlignment.Center };
        if (look == Look.Windows) _signInLink.Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255));
        _signInCopied = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        _signInPanel.Children.Add(_signInCode);
        _signInPanel.Children.Add(_signInLink);
        _signInPanel.Children.Add(_signInCopied);
        _statusPanel.Children.Add(_signInPanel);

        _statusPanel.Children.Add(_progressBar);
        bottom.Children.Add(_statusPanel);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,Auto") };
        _nicknameInput = new TextBox
        {
            MaxLength = 16,
            Width = 280,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            Text = _service.Nickname ?? "",
        };
        _nicknameInput.TextChanged += (_, _) => _service.Nickname = (_nicknameInput.Text ?? "").Trim();
        _nicknameInput.LostFocus += (_, _) => TrySave();
        _nicknameInput.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && !_isLaunching) { e.Handled = true; await StartLaunchAsync(); }
        };
        row.Children.Add(_nicknameInput);

        _microsoftNoteText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.8,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _signOutLink = new HyperlinkButton { VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 4) };
        if (look == Look.Windows) _signOutLink.Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255));
        _signOutLink.Click += (_, _) =>
        {
            _service.SignOutMicrosoft();
            UpdateAccountUi();
        };
        var note = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _signedInCheck = windows
            ? new TextBlock { Text = "\uE73E", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14 }
            : new TextBlock { Text = "\u2713", FontSize = 15, FontWeight = FontWeight.Bold };
        ((TextBlock)_signedInCheck).Foreground = new SolidColorBrush(Color.FromRgb(108, 203, 95));
        _signedInCheck.VerticalAlignment = VerticalAlignment.Center;
        _signedInCheck.Margin = new Thickness(0, 0, 8, 0);
        note.Children.Add(_signedInCheck);
        Grid.SetColumn(_microsoftNoteText, 1);
        note.Children.Add(_microsoftNoteText);
        Grid.SetColumn(_signOutLink, 2);
        note.Children.Add(_signOutLink);
        _microsoftNote = new Border
        {
            IsVisible = false,
            MinHeight = 32,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = note,
        };
        row.Children.Add(_microsoftNote);

        _playButton = new Button
        {
            MinWidth = 120,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _playButton.Classes.Add("accent");
        _playButton.Click += async (_, _) => await StartLaunchAsync();
        _cancelButton = new Button
        {
            MinWidth = 120,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsVisible = false,
        };
        _cancelButton.Click += (_, _) => CancelLaunch();
        var actions = new Grid();
        actions.Children.Add(_playButton);
        actions.Children.Add(_cancelButton);
        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);
        bottom.Children.Add(row);

        Grid.SetRow(bottom, 3);
        layout.Children.Add(bottom);

        // Launcher and modpack versions, small, bottom-left.
        _versionText = new TextBlock { FontSize = 11, Opacity = 0.45, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(_versionText, 4);
        layout.Children.Add(_versionText);
        root.Children.Add(layout);

        _settings = new SettingsDialog(
            onLanguageChanged: SetLanguage,
            onMemoryChanged: mb => { _memoryMb = mb; _service.MemoryMb = mb; TrySave(); },
            onJvmArgsChanged: args => { _service.JvmArgs = args; TrySave(); },
            onAppleSiliconChanged: on => { _service.AppleSiliconNative = on; TrySave(); },
            onRepair: () => _ = StartRepairAsync(),
            onOpenFolder: () => Try(_service.OpenFolder, Strings.ErrorPrefixFolder),
            onClosed: () => _settingsButton.Focus());
        root.Children.Add(_settings);
        _logs = new LogsDialog(SaveReportAsync, onClosed: () => _logsLink.Focus());
        root.Children.Add(_logs);

        Content = root;
        KeyDown += OnKeyDown;
        Closed += (_, _) =>
        {
            _launchCts?.Cancel();
            _snowfall.Stop();
        };

        UpdateAccountUi();
        ApplyLocalization();

        // Notice a game that is still running from an earlier launcher session, and when it closes.
        var gameWatch = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        gameWatch.Tick += (_, _) => RefreshGameRunning();
        gameWatch.Start();
        Closed += (_, _) => gameWatch.Stop();
        RefreshGameRunning();
        Opened += async (_, _) => await CheckLauncherUpdateAsync();
    }

    private async Task CheckLauncherUpdateAsync()
    {
        var result = await Task.Run(() => SelfUpdater.DownloadAsync(CancellationToken.None));
        if (result.Status != SelfUpdateStatus.Ready || result.Version is null) return;
        _updateVersion = result.Version;
        RenderUpdateBar();
        _updateBar.IsVisible = true;
    }

    private void RefreshVersionText() =>
        _versionText.Text = Strings.VersionLine(LauncherService.LauncherVersion, _service.InstalledPackVersion(), _russian);

    private void RenderUpdateBar()
    {
        if (_updateVersion is null) return;
        _updateText.Text = Strings.UpdateReady(_updateVersion, _russian);
        _restartButton.Content = Strings.Restart(_russian);
    }

    private void RestartIntoUpdate()
    {
        if (_isLaunching) return;
        // Let the new launcher take the one-window lock, then swap and start it.
        SingleInstance.Release();
        if (SelfUpdater.ApplyStagedAndRestart())
        {
            _launchCts?.Cancel();
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
            else
                Close();
            return;
        }
        SingleInstance.TryAcquire();
        _updateBar.IsVisible = false;
        ShowError(Strings.UpdateFailedTitle, Strings.UpdateFailedDetail);
    }

    private void RefreshGameRunning()
    {
        if (_isLaunching) return;
        bool running = _service.IsGameRunning();
        if (running == _gameRunning) return;
        _gameRunning = running;
        if (running) SetStatus(Strings.GameRunningStatus, null);
        else if (_statusFor == Strings.GameRunningStatus) { _statusPanel.IsVisible = false; _statusFor = null; }
        _progressBar.IsVisible = false;
        SetIdle(true);
    }

    /// <summary>Brings the window forward when the launcher is opened a second time.</summary>
    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void ApplyBackdropFallback()
    {
        // No Mica/acrylic available (older Windows, transparency off): use the Windows dark base colour.
        Background = ActualTransparencyLevel == WindowTransparencyLevel.None
            ? new SolidColorBrush(PlatformLook.WindowColor)
            : Brushes.Transparent;
    }

    private static Control GearIcon(bool windows)
    {
        if (windows)
            return new TextBlock { Text = "\uE713", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16 };
        return new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(
                "M12,15.5A3.5,3.5 0 0,1 8.5,12A3.5,3.5 0 0,1 12,8.5A3.5,3.5 0 0,1 15.5,12A3.5,3.5 0 0,1 12,15.5" +
                "M19.43,12.97C19.47,12.65 19.5,12.33 19.5,12C19.5,11.67 19.47,11.34 19.43,11L21.54,9.37" +
                "C21.73,9.22 21.78,8.95 21.66,8.73L19.66,5.27C19.54,5.05 19.27,4.96 19.05,5.05L16.56,6.05" +
                "C16.04,5.66 15.5,5.32 14.87,5.07L14.5,2.42C14.46,2.18 14.25,2 14,2H10C9.75,2 9.54,2.18 9.5,2.42" +
                "L9.13,5.07C8.5,5.32 7.96,5.66 7.44,6.05L4.95,5.05C4.73,4.96 4.46,5.05 4.34,5.27L2.34,8.73" +
                "C2.21,8.95 2.27,9.22 2.46,9.37L4.57,11C4.53,11.34 4.5,11.67 4.5,12C4.5,12.33 4.53,12.65 4.57,12.97" +
                "L2.46,14.63C2.27,14.78 2.21,15.05 2.34,15.27L4.34,18.73C4.46,18.95 4.73,19.03 4.95,18.95" +
                "L7.44,17.94C7.96,18.34 8.5,18.68 9.13,18.93L9.5,21.58C9.54,21.82 9.75,22 10,22H14" +
                "C14.25,22 14.46,21.82 14.5,21.58L14.87,18.93C15.5,18.67 16.04,18.34 16.56,17.94L19.05,18.95" +
                "C19.27,19.03 19.54,18.95 19.66,18.73L21.66,15.27C21.78,15.05 21.73,14.78 21.54,14.63L19.43,12.97Z"),
            Fill = Brushes.White,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
        };
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (_logs.IsVisible) _logs.Close();
        else if (_settings.IsVisible) _settings.TryApplyAndClose();
        else ClearError();
        e.Handled = true;
    }

    private void OpenSettings()
    {
        ClearError();
        _settings.Open(_russian, _memoryMb, _service.JvmArgs ?? string.Empty, _service.AppleSiliconNative, !_gameRunning);
    }

    private void SetLanguage(bool russian)
    {
        _russian = russian;
        _service.Russian = russian;
        TrySave();
        ApplyLocalization();
    }

    private void SetAccountMode(bool useMicrosoft)
    {
        if (_isLaunching || _useMicrosoft == useMicrosoft) return;
        _useMicrosoft = useMicrosoft;
        _service.UseMicrosoft = useMicrosoft;
        ClearError();
        UpdateAccountUi();
        TrySave();
    }

    private void UpdateAccountUi() => ShowAccount(_service.MicrosoftAccountName);

    private void ShowAccount(string? name)
    {
        _nicknameInput.IsVisible = !_useMicrosoft;
        _microsoftNote.IsVisible = _useMicrosoft;
        _signedInCheck.IsVisible = name is not null;
        _microsoftNoteText.Text = name is not null ? Strings.SignedInAs(name, _russian)
            : _isLaunching && !_isRepairing ? Strings.WaitingForSignIn(_russian)
            : Strings.MicrosoftHint(_russian);
        _signOutLink.Content = Strings.SignOut(_russian);
        _signOutLink.IsVisible = name is not null && !_isLaunching;
    }

    private SignInCode? _shownCode;

    private void ShowSignInCode(SignInCode? code)
    {
        _signInPanel.IsVisible = code is not null;
        _progressBar.IsVisible = code is null;
        if (code is null || code == _shownCode) return;
        _shownCode = code;
        _signInCode.Text = code.Code;
        _signInLink.Content = Strings.OpenSignInPage(_russian);
        _signInLink.NavigateUri = new Uri(code.Url);
        _signInCopied.Text = "";
        LauncherService.OpenUrl(code.Url);
        _ = CopyCodeAsync(code.Code);
    }

    private async Task CopyCodeAsync(string code)
    {
        try
        {
            if (Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(code);
                _signInCopied.Text = Strings.CodeCopied(_russian);
            }
        }
        catch (Exception)
        {
            // Clipboard can be unavailable (e.g. Wayland without a portal); the code is on screen anyway.
        }
    }

    private void ApplyLocalization()
    {
        Title = Strings.WindowTitle(_russian);
        _rulesLink.Content = Strings.Rules(_russian);
        _logsLink.Content = Strings.Logs(_russian);
        RefreshVersionText();
        RenderUpdateBar();
        if (_logs.IsVisible) _logs.ApplyLocalization(_russian);
        ToolTip.SetTip(_settingsButton, Strings.SettingsButtonTooltip(_russian));
        _accountSwitch.SetLabels(Strings.OfflineTab(_russian), Strings.MicrosoftTab(_russian));
        _nicknameInput.Watermark = Strings.NicknamePlaceholder(_russian);
        UpdateAccountUi();
        if (_signInPanel.IsVisible) _signInLink.Content = Strings.OpenSignInPage(_russian);
        _playButton.Content = _gameRunning ? Strings.Running(_russian) : Strings.Play(_russian);
        _cancelButton.Content = Strings.Cancel(_russian);
        if (_statusFor != null) _statusText.Text = _statusFor(_russian);
        if (_errorBar.IsVisible) RenderError();
        if (_settings.IsVisible) _settings.ApplyLocalization(_russian);
    }

    private void TrySave() => Try(_service.SaveSettings, Strings.ErrorPrefixSave);

    private void Try(Action action, Func<bool, string> errorTitle)
    {
        try { action(); }
        catch (Exception ex) { ShowError(errorTitle, ex.Message); }
    }

    private async Task StartLaunchAsync()
    {
        if (_isLaunching || _gameRunning) return;
        ClearError();
        if (!_useMicrosoft && string.IsNullOrWhiteSpace(_nicknameInput.Text))
        {
            ShowError(Strings.ErrorPrefixLaunch, Strings.ErrorEmptyNickname);
            _nicknameInput.Focus();
            return;
        }

        _service.Nickname = (_nicknameInput.Text ?? "").Trim();
        _service.UseMicrosoft = _useMicrosoft;
        _service.MemoryMb = _memoryMb;
        TrySave();

        await RunJobAsync(Strings.LaunchingStatus, Strings.ErrorPrefixLaunch, Strings.CancelledStatus, async (progress, token) =>
        {
            bool exited = false;
            await _service.PlayAsync(progress, token, exit =>
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { exited = true; OnGameExited(exit); }));
            // Play stays locked until Minecraft exits; its window takes a while to appear.
            if (!exited)
            {
                _gameRunning = true;
                SetStatus(Strings.GameRunningStatus, null);
            }
        });
    }

    private async Task StartRepairAsync()
    {
        if (_isLaunching || _gameRunning) return;
        ClearError();
        _isRepairing = true;
        try
        {
            await RunJobAsync(Strings.RepairingStatus, Strings.RepairFailed, Strings.RepairCancelled, async (progress, token) =>
            {
                int files = await _service.RepairAsync(progress, token);
                SetStatus(ru => Strings.RepairDone(files, ru), null);
            });
        }
        finally
        {
            _isRepairing = false;
        }
    }

    /// <summary>Runs Play or Repair with the progress bar, Cancel and error handling.</summary>
    private async Task RunJobAsync(Func<bool, string> startStatus, Func<bool, string> errorTitle, Func<bool, string> cancelledStatus,
        Func<IProgress<LaunchProgress>, CancellationToken, Task> job)
    {
        _isLaunching = true;
        _isCancelling = false;
        var cts = new CancellationTokenSource();
        _launchCts = cts;
        SetIdle(false);
        SetStatus(startStatus, null);

        // Progress<T> posts back to the UI thread it was created on.
        var progress = new Progress<LaunchProgress>(p =>
        {
            if (!_isLaunching || _isCancelling || _launchCts != cts) return;
            var message = p.Message;
            SetStatus(p.Transfer is { } transfer ? ru => Strings.Downloading(transfer, ru) : _ => message, p.Fraction);
            ShowSignInCode(p.SignIn);
            if (p.SignedInAs is { } account) ShowAccount(account);
            if (p.UpdateFailed is { } reason)
            {
                // Stays up while the game loads, until the player closes it or presses Play again.
                var version = _service.InstalledPackVersion();
                ShowError(ru => Strings.UpdateFailedPlayingOld(version, ru), ru => Strings.UpdateFailedPlayingOldDetail(reason, ru), warning: true);
            }
        });

        try
        {
            await job(progress, cts.Token);
            _progressBar.IsVisible = false;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetStatus(cancelledStatus, null);
            _progressBar.IsVisible = false;
        }
        catch (Exception ex)
        {
            _statusPanel.IsVisible = false;
            _statusFor = null;
            GameLog.Info($"{errorTitle(false)}: {ex}");
            ShowError(errorTitle, ex.Message);
        }
        finally
        {
            _signInPanel.IsVisible = false;
            _shownCode = null;
            _isLaunching = false;
            UpdateAccountUi();
            RefreshVersionText();
            _launchCts = null;
            cts.Dispose();
            SetIdle(true);
        }
    }

    /// <summary>Saves the report zip and shows it in the file manager, ready to send.</summary>
    private async Task<bool> SaveReportAsync()
    {
        try
        {
            var path = await Task.Run(_service.SaveReport);
            GameLog.Info($"Report saved: {path}");
            try { BugReport.Reveal(path); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            return true;
        }
        catch (Exception e)
        {
            GameLog.Info($"Saving the report failed: {e.Message}");
            return false;
        }
    }

    private void SetStatus(Func<bool, string> text, double? fraction)
    {
        _statusFor = text;
        _statusText.Text = text(_russian);
        _statusPanel.IsVisible = true;
        _progressBar.IsVisible = true;
        _progressBar.IsIndeterminate = fraction is null;
        if (fraction is { } f) _progressBar.Value = Math.Clamp(f, 0, 1);
    }

    private void CancelLaunch()
    {
        if (!_isLaunching || _isCancelling) return;
        _isCancelling = true;
        _cancelButton.IsEnabled = false;
        SetStatus(Strings.Cancelling, null);
        try { _launchCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void SetIdle(bool idle)
    {
        _playButton.IsVisible = idle;
        _playButton.IsEnabled = idle && !_gameRunning;
        _playButton.Content = _gameRunning ? Strings.Running(_russian) : Strings.Play(_russian);
        _cancelButton.IsVisible = !idle;
        _cancelButton.IsEnabled = !idle;
        _accountSwitch.IsEnabled = idle;
        _restartButton.IsEnabled = idle;
        _signOutLink.IsVisible = idle && _signedInCheck.IsVisible;
        if (!idle && !_isRepairing && _useMicrosoft && !_signedInCheck.IsVisible) _microsoftNoteText.Text = Strings.WaitingForSignIn(_russian);
        _nicknameInput.IsEnabled = idle;
        _settingsButton.IsEnabled = idle;
    }

    private void ShowError(Func<bool, string> title, string detail) => ShowError(title, _ => detail);

    private void ShowError(Func<bool, string> title, Func<bool, string> detail, bool warning = false)
    {
        _errorIsWarning = warning;
        // Windows InfoBar colours: yellow for warnings, red for errors.
        _errorBar.Background = new SolidColorBrush(warning ? Color.FromRgb(67, 53, 25) : Color.FromRgb(68, 39, 38));
        _errorIcon.Background = new SolidColorBrush(warning ? Color.FromRgb(252, 225, 0) : Color.FromRgb(255, 153, 164));
        _errorTitleFor = title;
        _errorDetailFor = detail;
        RenderError();
        _errorBar.IsVisible = true;
    }

    private void OpenLogs()
    {
        _logs.Open(_russian);
    }

    private void OnGameExited(GameExit exit)
    {
        _gameRunning = false;
        if (!_isLaunching) SetIdle(true);
        if (!exit.Crashed)
        {
            if (!_isLaunching) { _statusPanel.IsVisible = false; _statusFor = null; }
            return;
        }
        _statusPanel.IsVisible = false;
        _statusFor = null;
        int code = exit.ExitCode;
        if (exit.AppleSiliconFailed)
            ShowError(Strings.AppleSiliconFailed, Strings.AppleSiliconFailedDetail);
        else
            ShowError(Strings.GameCrashed, ru => Strings.GameCrashedDetail(code, ru));
    }

    private void RenderError()
    {
        _errorActions.IsVisible = !_errorIsWarning && !GameLog.IsEmpty;
        _errorReport.Content = Strings.SaveReport(_russian);
        _errorView.Content = Strings.ViewLog(_russian);
        _errorTitle.Text = _errorTitleFor?.Invoke(_russian) ?? "";
        var detail = _errorDetailFor?.Invoke(_russian) ?? "";
        _errorMessage.Text = string.IsNullOrWhiteSpace(detail) ? Strings.ErrorUnknown(_russian) : detail;
    }

    private void ClearError()
    {
        _errorBar.IsVisible = false;
        _errorTitleFor = null;
        _errorDetailFor = null;
    }
}
