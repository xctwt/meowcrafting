using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Meowcrafting;

/// <summary>
/// Main window for the Meowcrafting 7 Christmas Edition launcher.
/// Code-only Avalonia 11.3.9 UI.
/// </summary>
public sealed class MainWindow : Window
{
    private readonly LauncherService _service;

    // Media resources disposed cleanly when window closes
    private readonly Bitmap? _backgroundBitmap;
    private readonly Bitmap? _logoBitmap;
    private readonly Bitmap? _catIconBitmap;

    // Interactive controls
    private readonly SnowfallOverlay _snowfall;
    private readonly SettingsOverlay _settingsOverlay;

    private readonly Button _langToggleButton;
    private readonly Button _settingsButton;

    private readonly Border _errorBanner;
    private readonly TextBlock _errorTitleText;
    private readonly SelectableTextBlock _errorMessageText;
    private readonly Button _errorDismissButton;

    private readonly Button _offlineTabButton;
    private readonly Button _microsoftTabButton;
    private readonly TextBox _nicknameInput;
    private readonly Border _microsoftCard;
    private readonly TextBlock _microsoftTitleText;
    private readonly TextBlock _microsoftHintText;

    private readonly TextBlock _statusText;
    private readonly TextBlock _percentText;
    private readonly Button _ramBadgeButton;
    private StackPanel _statusPanel = null!;
    private readonly PixelProgressBar _progressBar;

    private readonly Button _playButton;
    private readonly Button _cancelButton;

    // UI state
    private bool _russian;
    private bool _useMicrosoft;
    private int _memoryMb;
    private bool _isLaunching;
    private bool _isCancelling;
    private bool _hasActiveError;
    private ErrorKind _errorKind;
    private string _errorDetail = string.Empty;
    private StatusKind _statusKind = StatusKind.Ready;
    private string _customStatusMessage = string.Empty;
    private bool _suppressInputEvents;

    private CancellationTokenSource? _launchCts;

    private enum ErrorKind
    {
        None,
        EmptyNickname,
        LaunchFailed,
        FolderFailed,
        SaveFailed,
    }

    private enum StatusKind
    {
        Ready,
        Launching,
        Custom,
        Cancelling,
        Cancelled,
    }

    public MainWindow(LauncherService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));

        // Load initial state from service
        _russian = _service.Russian;
        _useMicrosoft = _service.UseMicrosoft;
        _memoryMb = _service.MemoryMb < 0 ? 0 : _service.MemoryMb;

        // Window configuration — compact, cozy, game-like proportions (2x scale of 430x260 pixel art)
        Width = 640;
        Height = 380;
        MinWidth = 560;
        MinHeight = 340;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = UiTheme.Brush(UiTheme.DeepNight);
        FontFamily = UiTheme.UiFont;

        // Load embedded assets safely
        _backgroundBitmap = UiTheme.LoadBitmap("winter-dusk.png");
        _logoBitmap = UiTheme.LoadBitmap("logo.png");
        _catIconBitmap = UiTheme.LoadBitmap("cat-icon.png");

        if (_catIconBitmap != null)
            Icon = new WindowIcon(_catIconBitmap);

        // Register deterministic button/input styles (zero FluentTheme wash)
        UiTheme.InstallWindowStyles(this);
        UiTheme.AddActiveTextStyles(this);

        var root = new Grid();

        // ─────────────────────────────────────────────────────────────────
        // Layer 0: Custom pixel-art winter dusk landscape (nearest-neighbor)
        // ─────────────────────────────────────────────────────────────────
        if (_backgroundBitmap != null)
        {
            var bgImage = new Image
            {
                Source = _backgroundBitmap,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
            };
            RenderOptions.SetBitmapInterpolationMode(bgImage, BitmapInterpolationMode.None);
            root.Children.Add(bgImage);
        }
        else
        {
            // Fallback winter twilight gradient if resources are not embedded (e.g. stub host)
            root.Children.Add(new Border
            {
                Background = UiTheme.VerticalGradient(
                    Color.FromRgb(10, 16, 36),
                    Color.FromRgb(42, 46, 80)),
                IsHitTestVisible = false,
            });
        }

        // ─────────────────────────────────────────────────────────────────
        // Layer 1: Subtle dusk readability vignette (keeps logo & dock crisp)
        // ─────────────────────────────────────────────────────────────────
        root.Children.Add(new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(72, 6, 10, 22), 0.00),
                    new GradientStop(Color.FromArgb(14, 10, 16, 32), 0.25),
                    new GradientStop(Color.FromArgb(0, 10, 16, 32), 0.58),
                    new GradientStop(Color.FromArgb(128, 6, 10, 22), 1.00),
                }
            }
        });

        // ─────────────────────────────────────────────────────────────────
        // Layer 2: Animated pixel snowfall + twinkling stars + lantern glow
        // ─────────────────────────────────────────────────────────────────
        _snowfall = new SnowfallOverlay();
        root.Children.Add(_snowfall);

        // ─────────────────────────────────────────────────────────────────
        // Layer 3: Main layout (minimal top bar, hero logo, toast, dock)
        // ─────────────────────────────────────────────────────────────────
        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
        };

        // ── Row 0: settings gear only ────────────────────────────────────
        _langToggleButton = UiTheme.CreateStyledButton("icon-btn", new Thickness(6, 4), 11, FontWeight.SemiBold, UiTheme.TextSecondary);
        _langToggleButton.Click += (_, _) => SetLanguage(!_russian); // language lives in Settings; kept for state sync

        _settingsButton = UiTheme.CreateStyledButton("icon-btn", new Thickness(7, 6), 12, FontWeight.Normal, UiTheme.TextSecondary,
            hAlign: HorizontalAlignment.Right);
        _settingsButton.Content = BuildGearIcon();
        _settingsButton.Margin = new Thickness(0, 10, 12, 0);
        _settingsButton.Click += (_, _) => OpenSettings();
        Grid.SetRow(_settingsButton, 0);
        layout.Children.Add(_settingsButton);

        // ── Row 1: logo ──────────────────────────────────────────────────
        if (_logoBitmap != null)
        {
            var logoImage = new Image
            {
                Source = _logoBitmap,
                Stretch = Stretch.Uniform,
                MaxWidth = 540,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(28, -18, 28, 0),
                IsHitTestVisible = false,
            };
            RenderOptions.SetBitmapInterpolationMode(logoImage, BitmapInterpolationMode.HighQuality);
            Grid.SetRow(logoImage, 1);
            layout.Children.Add(logoImage);
        }

        // ── Row 2: error toast (only on error) ───────────────────────────
        _errorBanner = new Border
        {
            IsVisible = false,
            Margin = new Thickness(0, 0, 0, 10),
            MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = UiTheme.Brush(UiTheme.ErrorBg),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(12, 8, 6, 8),
        };
        var errorGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var errorTextStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        _errorTitleText = new TextBlock
        {
            FontFamily = UiTheme.UiFont,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = UiTheme.Brush(UiTheme.TextPrimary),
        };
        _errorMessageText = new SelectableTextBlock
        {
            FontFamily = UiTheme.UiFont,
            FontSize = 11.5,
            Foreground = UiTheme.Brush(UiTheme.ErrorText),
            TextWrapping = TextWrapping.Wrap,
        };
        errorTextStack.Children.Add(_errorTitleText);
        errorTextStack.Children.Add(_errorMessageText);
        errorGrid.Children.Add(errorTextStack);
        _errorDismissButton = UiTheme.CreateStyledButton("toast-close", new Thickness(7, 0), 14, FontWeight.Normal, UiTheme.ErrorText,
            hAlign: HorizontalAlignment.Right, vAlign: VerticalAlignment.Top);
        _errorDismissButton.Content = "×";
        _errorDismissButton.Click += (_, _) => ClearError();
        Grid.SetColumn(_errorDismissButton, 1);
        errorGrid.Children.Add(_errorDismissButton);
        _errorBanner.Child = errorGrid;
        Grid.SetRow(_errorBanner, 2);
        layout.Children.Add(_errorBanner);

        // ── Row 3: nickname + play ───────────────────────────────────────
        var bottom = new StackPanel
        {
            Spacing = 8,
            MaxWidth = 460,
            Margin = new Thickness(24, 0, 24, 18),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        // Status + progress: visible only while launching.
        _statusPanel = new StackPanel { Spacing = 5, IsVisible = false };
        var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _statusText = new TextBlock
        {
            FontFamily = UiTheme.UiFont,
            FontSize = 11.5,
            Foreground = UiTheme.Brush(UiTheme.TextSecondary),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0),
        };
        statusRow.Children.Add(_statusText);
        _percentText = new TextBlock
        {
            FontFamily = UiTheme.UiFont,
            FontSize = 11.5,
            Foreground = UiTheme.Brush(UiTheme.TextSecondary),
            IsVisible = false,
        };
        Grid.SetColumn(_percentText, 1);
        statusRow.Children.Add(_percentText);
        _statusPanel.Children.Add(statusRow);
        _progressBar = new PixelProgressBar();
        _statusPanel.Children.Add(_progressBar);
        bottom.Children.Add(_statusPanel);

        _offlineTabButton = UiTheme.CreateStyledButton("seg-btn", new Thickness(14, 5), 12, FontWeight.Normal, UiTheme.TextSecondary);
        _offlineTabButton.Click += (_, _) => SetAccountMode(useMicrosoft: false);
        _microsoftTabButton = UiTheme.CreateStyledButton("seg-btn", new Thickness(14, 5), 12, FontWeight.Normal, UiTheme.TextSecondary);
        _microsoftTabButton.Click += (_, _) => SetAccountMode(useMicrosoft: true);
        var accountSwitch = UiTheme.Segmented(_offlineTabButton, _microsoftTabButton);
        accountSwitch.Width = 220;
        accountSwitch.HorizontalAlignment = HorizontalAlignment.Left;
        bottom.Children.Add(accountSwitch);

        var mainRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto") };
        var accountHost = new Grid();

        _nicknameInput = new TextBox
        {
            Height = 40,
            FontSize = 14,
            Padding = new Thickness(12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            MaxLength = 16,
        };
        _nicknameInput.Classes.Add("pixel-input");
        _suppressInputEvents = true;
        _nicknameInput.Text = _service.Nickname ?? string.Empty;
        _suppressInputEvents = false;
        _nicknameInput.TextChanged += OnNicknameTextChanged;
        _nicknameInput.LostFocus += (_, _) => SaveNicknameSilently();
        _nicknameInput.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && !_isLaunching)
            {
                e.Handled = true;
                await StartLaunchAsync();
            }
        };
        accountHost.Children.Add(_nicknameInput);

        _microsoftCard = new Border
        {
            Height = 40,
            Background = UiTheme.Brush(UiTheme.InputBg),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(12, 0),
            IsVisible = false,
        };
        var msRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        msRow.Children.Add(BuildMicrosoftIcon());
        _microsoftTitleText = new TextBlock
        {
            FontFamily = UiTheme.UiFont,
            FontSize = 13,
            Foreground = UiTheme.Brush(UiTheme.TextPrimary),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _microsoftHintText = new TextBlock(); // shown as tooltip
        msRow.Children.Add(_microsoftTitleText);
        _microsoftCard.Child = msRow;
        accountHost.Children.Add(_microsoftCard);
        mainRow.Children.Add(accountHost);

        var actionHost = new Grid();
        _playButton = UiTheme.CreateStyledButton("play-btn", new Thickness(22, 0), 14, FontWeight.Bold, UiTheme.TextPrimary,
            hAlign: HorizontalAlignment.Stretch, vAlign: VerticalAlignment.Stretch);
        _playButton.MinWidth = 120;
        _playButton.Height = 40;
        _playButton.Click += async (_, _) => await StartLaunchAsync();
        actionHost.Children.Add(_playButton);
        _cancelButton = UiTheme.CreateStyledButton("cancel-btn", new Thickness(18, 0), 13, FontWeight.SemiBold, UiTheme.TextPrimary,
            hAlign: HorizontalAlignment.Stretch, vAlign: VerticalAlignment.Stretch);
        _cancelButton.MinWidth = 120;
        _cancelButton.Height = 40;
        _cancelButton.IsVisible = false;
        _cancelButton.Click += (_, _) => CancelLaunch();
        actionHost.Children.Add(_cancelButton);
        Grid.SetColumn(actionHost, 2);
        mainRow.Children.Add(actionHost);
        bottom.Children.Add(mainRow);

        _ramBadgeButton = new Button { IsVisible = false }; // RAM is configured in Settings only

        Grid.SetRow(bottom, 3);
        layout.Children.Add(bottom);

        root.Children.Add(layout);

        // ─────────────────────────────────────────────────────────────────
        // Layer 4: In-window modal Settings overlay
        // ─────────────────────────────────────────────────────────────────
        _settingsOverlay = new SettingsOverlay(
            onLanguageChanged: SetLanguage,
            onMemoryChanged: SetMemoryMb,
            onJvmArgsChanged: args => { _service.JvmArgs = args; TrySaveSettings(); },
            onOpenFolder: OpenDataFolder,
            onClosed: () => _settingsButton.Focus());
        root.Children.Add(_settingsOverlay);

        Content = root;

        // Keyboard shortcuts (Esc closes settings or dismisses error)
        KeyDown += OnWindowKeyDown;
        Closed += OnWindowClosed;

        // Apply initial state & localization
        UpdateAccountModeUi();
        ApplyLocalization();
        UpdateStatusUi();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        if (_settingsOverlay.IsVisible)
        {
            _settingsOverlay.TryApplyAndClose();
            e.Handled = true;
        }
        else if (_errorBanner.IsVisible)
        {
            ClearError();
            e.Handled = true;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _snowfall.Stop();
        try
        {
            _launchCts?.Cancel();
            _launchCts?.Dispose();
            _launchCts = null;
        }
        catch
        {
            // Ignore disposal races on shutdown
        }

        _backgroundBitmap?.Dispose();
        _logoBitmap?.Dispose();
        _catIconBitmap?.Dispose();
    }

    private void OpenSettings()
    {
        if (_isLaunching) return;
        _settingsOverlay.Open(_russian, _memoryMb, _service.JvmArgs ?? string.Empty);
    }

    private void SetLanguage(bool russian)
    {
        _russian = russian;
        _service.Russian = russian;
        ApplyLocalization();
        TrySaveSettings();
    }

    private void SetMemoryMb(int memoryMb)
    {
        _memoryMb = memoryMb < 0 ? 0 : memoryMb;
        _service.MemoryMb = _memoryMb;
        _ramBadgeButton.Content = Strings.FormatRamBadge(_memoryMb, _russian);
        TrySaveSettings();
    }

    private void SetAccountMode(bool useMicrosoft)
    {
        if (_isLaunching) return;
        _useMicrosoft = useMicrosoft;
        _service.UseMicrosoft = useMicrosoft;
        UpdateAccountModeUi();
        ClearErrorIfKind(ErrorKind.EmptyNickname);
        TrySaveSettings();
    }

    private void OnNicknameTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressInputEvents) return;
        _service.Nickname = (_nicknameInput.Text ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(_service.Nickname))
            ClearErrorIfKind(ErrorKind.EmptyNickname);
    }

    private void SaveNicknameSilently()
    {
        _service.Nickname = (_nicknameInput.Text ?? string.Empty).Trim();
        TrySaveSettings();
    }

    private void OpenDataFolder()
    {
        try
        {
            _service.OpenFolder();
        }
        catch (Exception ex)
        {
            ShowError(ErrorKind.FolderFailed, ExtractMessage(ex));
        }
    }

    private void TrySaveSettings()
    {
        try
        {
            _service.SaveSettings();
        }
        catch (Exception ex)
        {
            ShowError(ErrorKind.SaveFailed, ExtractMessage(ex));
        }
    }

    private async Task StartLaunchAsync()
    {
        if (_isLaunching) return;

        var trimmedNick = (_nicknameInput.Text ?? string.Empty).Trim();
        if (!_useMicrosoft && string.IsNullOrWhiteSpace(trimmedNick))
        {
            ShowError(ErrorKind.EmptyNickname, string.Empty);
            _nicknameInput.Focus();
            return;
        }

        // Sync service state before launching
        _service.Russian = _russian;
        _service.UseMicrosoft = _useMicrosoft;
        _service.MemoryMb = _memoryMb;
        _service.Nickname = trimmedNick;

        try
        {
            _service.SaveSettings();
        }
        catch (Exception ex)
        {
            ShowError(ErrorKind.SaveFailed, ExtractMessage(ex));
            // Keep going only if user fixes; actually aborting prevents launching with stale state
            return;
        }

        ClearError();
        _isLaunching = true;
        _isCancelling = false;
        _launchCts?.Dispose();
        _launchCts = new CancellationTokenSource();
        var token = _launchCts.Token;

        SetLaunchControlsEnabled(false);
        _statusKind = StatusKind.Launching;
        _customStatusMessage = string.Empty;
        _percentText.IsVisible = false;
        _statusPanel.IsVisible = true;
        _progressBar.SetState(active: true, fraction: null);
        UpdateStatusUi();

        var progress = new UiProgress<LaunchProgress>(report =>
        {
            if (!_isLaunching || _isCancelling) return;

            if (!string.IsNullOrWhiteSpace(report.Message))
            {
                _statusKind = StatusKind.Custom;
                _customStatusMessage = report.Message;
            }

            if (report.Fraction.HasValue)
            {
                var clamped = Math.Clamp(report.Fraction.Value, 0.0, 1.0);
                _progressBar.SetState(active: true, fraction: clamped);
                _percentText.Text = $"{(int)Math.Round(clamped * 100)}%";
                _percentText.IsVisible = true;
            }
            else
            {
                _progressBar.SetState(active: true, fraction: null);
                _percentText.IsVisible = false;
            }

            UpdateStatusUi();
        });

        try
        {
            await _service.PlayAsync(progress, token);
            _statusKind = StatusKind.Ready;
            _customStatusMessage = string.Empty;
        }
        catch (OperationCanceledException)
        {
            _statusKind = StatusKind.Cancelled;
            _customStatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            _statusKind = StatusKind.Ready;
            _customStatusMessage = string.Empty;
            ShowError(ErrorKind.LaunchFailed, ExtractMessage(ex));
        }
        finally
        {
            _isLaunching = false;
            _isCancelling = false;
            _launchCts?.Dispose();
            _launchCts = null;

            _progressBar.SetState(active: false, fraction: null);
            _percentText.IsVisible = false;
            _statusPanel.IsVisible = _statusKind is StatusKind.Cancelled;
            SetLaunchControlsEnabled(true);
            UpdateStatusUi();
        }
    }

    private void CancelLaunch()
    {
        if (!_isLaunching || _isCancelling) return;

        _isCancelling = true;
        _cancelButton.IsEnabled = false;
        _statusKind = StatusKind.Cancelling;
        UpdateStatusUi();

        try
        {
            _launchCts?.Cancel();
        }
        catch
        {
            // Ignore cancellation races
        }
    }

    private void SetLaunchControlsEnabled(bool idle)
    {
        _playButton.IsVisible = idle;
        _cancelButton.IsVisible = !idle;
        _cancelButton.IsEnabled = !idle;

        _offlineTabButton.IsEnabled = idle;
        _microsoftTabButton.IsEnabled = idle;
        _nicknameInput.IsEnabled = idle;
        _settingsButton.IsEnabled = idle;
        _langToggleButton.IsEnabled = true; // Allow instant language switch anytime
        _ramBadgeButton.IsEnabled = idle;
    }

    private void UpdateAccountModeUi()
    {
        _offlineTabButton.Classes.Set("active", !_useMicrosoft);
        _microsoftTabButton.Classes.Set("active", _useMicrosoft);
        _nicknameInput.IsVisible = !_useMicrosoft;
        _microsoftCard.IsVisible = _useMicrosoft;
    }

    private void ApplyLocalization()
    {
        Title = Strings.WindowTitle(_russian);
        _langToggleButton.Content = _russian ? "RU" : "EN";
        ToolTip.SetTip(_langToggleButton, Strings.LangSwitchTooltip(_russian));
        ToolTip.SetTip(_settingsButton, Strings.SettingsButtonTooltip(_russian));

        _offlineTabButton.Content = Strings.OfflineTab(_russian);
        _microsoftTabButton.Content = Strings.MicrosoftTab(_russian);
        _nicknameInput.Watermark = Strings.NicknamePlaceholder(_russian);
        ToolTip.SetTip(_nicknameInput, Strings.NicknameTooltip(_russian));
        _microsoftTitleText.Text = Strings.MicrosoftReady(_russian);
        ToolTip.SetTip(_microsoftCard, Strings.MicrosoftHint(_russian));

        _playButton.Content = Strings.Play(_russian);
        _cancelButton.Content = Strings.Cancel(_russian);
        _ramBadgeButton.Content = Strings.FormatRamBadge(_memoryMb, _russian);
        ToolTip.SetTip(_ramBadgeButton, Strings.RamChipTooltip(_russian));
        ToolTip.SetTip(_errorDismissButton, Strings.DismissTooltip(_russian));

        if (_settingsOverlay.IsVisible)
            _settingsOverlay.ApplyLocalization(_russian);

        UpdateStatusUi();
        if (_hasActiveError)
            RenderErrorBanner();
    }

    private void UpdateStatusUi()
    {
        var text = _statusKind switch
        {
            StatusKind.Ready => Strings.ReadyStatus(_russian),
            StatusKind.Launching => Strings.LaunchingStatus(_russian),
            StatusKind.Custom => _customStatusMessage,
            StatusKind.Cancelling => Strings.Cancelling(_russian),
            StatusKind.Cancelled => Strings.CancelledStatus(_russian),
            _ => Strings.ReadyStatus(_russian),
        };
        _statusText.Text = text;
        ToolTip.SetTip(_statusText, text);

        _statusText.Foreground = _statusKind switch
        {
            StatusKind.Cancelled => UiTheme.Brush(UiTheme.GoldSoft),
            StatusKind.Launching or StatusKind.Custom => UiTheme.Brush(UiTheme.TextPrimary),
            _ => UiTheme.Brush(UiTheme.TextSecondary),
        };
    }

    private void ShowError(ErrorKind kind, string detail)
    {
        _hasActiveError = true;
        _errorKind = kind;
        _errorDetail = detail;
        RenderErrorBanner();
        _errorBanner.IsVisible = true;
    }

    private void RenderErrorBanner()
    {
        if (_errorKind == ErrorKind.EmptyNickname)
        {
            _errorTitleText.Text = Strings.ErrorPrefixLaunch(_russian);
            _errorMessageText.Text = Strings.ErrorEmptyNickname(_russian);
            return;
        }

        _errorTitleText.Text = _errorKind switch
        {
            ErrorKind.FolderFailed => Strings.ErrorPrefixFolder(_russian),
            ErrorKind.SaveFailed => Strings.ErrorPrefixSave(_russian),
            _ => Strings.ErrorPrefixLaunch(_russian),
        };
        _errorMessageText.Text = string.IsNullOrWhiteSpace(_errorDetail)
            ? Strings.ErrorUnknown(_russian)
            : _errorDetail;
    }

    private void ClearError()
    {
        _hasActiveError = false;
        _errorKind = ErrorKind.None;
        _errorDetail = string.Empty;
        _errorBanner.IsVisible = false;
    }

    private void ClearErrorIfKind(ErrorKind kind)
    {
        if (_hasActiveError && _errorKind == kind)
            ClearError();
    }

    private string ExtractMessage(Exception ex) =>
        string.IsNullOrWhiteSpace(ex.Message) ? Strings.ErrorUnknown(_russian) : ex.Message.Trim();

    private static Control BuildGearIcon()
    {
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
            Fill = UiTheme.Brush(UiTheme.TextPrimary),
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static Control BuildMicrosoftIcon()
    {
        var grid = new Grid
        {
            Width = 14,
            Height = 14,
            RowDefinitions = new RowDefinitions("*,*"),
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var tl = new Border { Background = UiTheme.Brush(Color.FromRgb(242, 80, 34)), Margin = new Thickness(0, 0, 1, 1) };
        var tr = new Border { Background = UiTheme.Brush(Color.FromRgb(127, 186, 0)), Margin = new Thickness(1, 0, 0, 1) };
        var bl = new Border { Background = UiTheme.Brush(Color.FromRgb(0, 164, 239)), Margin = new Thickness(0, 1, 1, 0) };
        var br = new Border { Background = UiTheme.Brush(Color.FromRgb(255, 185, 0)), Margin = new Thickness(1, 1, 0, 0) };

        Grid.SetRow(tl, 0); Grid.SetColumn(tl, 0);
        Grid.SetRow(tr, 0); Grid.SetColumn(tr, 1);
        Grid.SetRow(bl, 1); Grid.SetColumn(bl, 0);
        Grid.SetRow(br, 1); Grid.SetColumn(br, 1);

        grid.Children.Add(tl);
        grid.Children.Add(tr);
        grid.Children.Add(bl);
        grid.Children.Add(br);
        return grid;
    }

    private sealed class UiProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public UiProgress(Action<T> handler) => _handler = handler;

        public void Report(T value)
        {
            if (Dispatcher.UIThread.CheckAccess())
                _handler(value);
            else
                Dispatcher.UIThread.Post(() => _handler(value));
        }
    }
}
