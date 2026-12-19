using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Meowcrafting;

/// <summary>Settings sheet: language, memory slider, extra Java arguments, game folder.</summary>
internal sealed class SettingsOverlay : Grid
{
    private const int StepMb = 512;
    private const int MinMb = 2048;

    private readonly Action<bool> _onLanguageChanged;
    private readonly Action<int> _onMemoryChanged;
    private readonly Action<string> _onJvmArgsChanged;
    private readonly Action _onClosed;

    private readonly TextBlock _titleText;
    private readonly Button _closeButton;
    private readonly TextBlock _languageLabel;
    private readonly Button _langEnButton;
    private readonly Button _langRuButton;
    private readonly TextBlock _memoryLabel;
    private readonly TextBlock _memoryValue;
    private readonly TextBlock _memoryHint;
    private readonly Slider _memorySlider;
    private readonly TextBlock _jvmLabel;
    private readonly TextBox _jvmInput;
    private readonly Button _openFolderButton;

    private bool _russian;
    private readonly int _recommendedMb = LauncherService.AutoMemoryMb();

    public SettingsOverlay(
        Action<bool> onLanguageChanged,
        Action<int> onMemoryChanged,
        Action<string> onJvmArgsChanged,
        Action onOpenFolder,
        Action onClosed)
    {
        _onLanguageChanged = onLanguageChanged;
        _onMemoryChanged = onMemoryChanged;
        _onJvmArgsChanged = onJvmArgsChanged;
        _onClosed = onClosed;

        IsVisible = false;

        var backdrop = new Border { Background = UiTheme.Brush(Color.FromArgb(150, 4, 8, 18)) };
        backdrop.PointerPressed += (_, _) => TryApplyAndClose();
        Children.Add(backdrop);

        var card = new Border
        {
            Width = 380,
            Margin = new Thickness(0, 12),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = UiTheme.Brush(Color.FromArgb(250, 16, 22, 36)),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(20, 14, 14, 18),
        };

        var content = new StackPanel { Spacing = 14 };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _titleText = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = UiTheme.Brush(UiTheme.TextPrimary),
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Children.Add(_titleText);
        _closeButton = UiTheme.CreateStyledButton("icon-btn", new Thickness(8, 2), 16, FontWeight.Normal, UiTheme.TextSecondary);
        _closeButton.Content = "×";
        _closeButton.Click += (_, _) => TryApplyAndClose();
        Grid.SetColumn(_closeButton, 1);
        header.Children.Add(_closeButton);
        content.Children.Add(header);

        var body = new StackPanel { Spacing = 16, Margin = new Thickness(0, 0, 6, 0) };

        // Language
        var langRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _languageLabel = Label();
        _languageLabel.VerticalAlignment = VerticalAlignment.Center;
        langRow.Children.Add(_languageLabel);
        _langEnButton = UiTheme.CreateStyledButton("seg-btn", new Thickness(12, 4), 12, FontWeight.Normal, UiTheme.TextSecondary);
        _langEnButton.Content = "English";
        _langEnButton.Click += (_, _) => SelectLanguage(false);
        _langRuButton = UiTheme.CreateStyledButton("seg-btn", new Thickness(12, 4), 12, FontWeight.Normal, UiTheme.TextSecondary);
        _langRuButton.Content = "Русский";
        _langRuButton.Click += (_, _) => SelectLanguage(true);
        var langSeg = UiTheme.Segmented(_langEnButton, _langRuButton);
        Grid.SetColumn(langSeg, 1);
        langRow.Children.Add(langSeg);
        body.Children.Add(langRow);

        // Memory
        var memBlock = new StackPanel { Spacing = 4 };
        var memHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _memoryLabel = Label();
        memHeader.Children.Add(_memoryLabel);
        _memoryValue = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = UiTheme.Brush(UiTheme.TextPrimary),
        };
        Grid.SetColumn(_memoryValue, 1);
        memHeader.Children.Add(_memoryValue);
        memBlock.Children.Add(memHeader);

        long totalMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
        int maxMb = (int)Math.Clamp((totalMb - 2048) / StepMb * StepMb, 4096, 16384);
        _memorySlider = new Slider
        {
            Minimum = MinMb,
            Maximum = maxMb,
            TickFrequency = StepMb,
            SmallChange = StepMb,
            LargeChange = 1024,
            IsSnapToTickEnabled = true,
            Margin = new Thickness(0, -6, 0, -6),
        };
        UiTheme.StyleSlider(_memorySlider);
        _memorySlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) UpdateMemoryText();
        };
        memBlock.Children.Add(_memorySlider);
        _memoryHint = Hint();
        memBlock.Children.Add(_memoryHint);
        body.Children.Add(memBlock);

        // Java arguments
        var jvmBlock = new StackPanel { Spacing = 6 };
        _jvmLabel = Label();
        jvmBlock.Children.Add(_jvmLabel);
        _jvmInput = new TextBox
        {
            Height = 34,
            FontSize = 12.5,
            FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,monospace"),
            Padding = new Thickness(10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Watermark = "-XX:+UseG1GC",
        };
        _jvmInput.Classes.Add("pixel-input");
        _jvmInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { TryApplyAndClose(); e.Handled = true; }
        };
        jvmBlock.Children.Add(_jvmInput);
        body.Children.Add(jvmBlock);

        // Folder
        _openFolderButton = UiTheme.CreateStyledButton("sec-btn", new Thickness(12, 6), 12.5, FontWeight.Normal, UiTheme.TextPrimary);
        _openFolderButton.HorizontalAlignment = HorizontalAlignment.Left;
        _openFolderButton.Click += (_, _) => onOpenFolder();
        body.Children.Add(_openFolderButton);

        content.Children.Add(body);
        card.Child = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        Children.Add(card);
    }

    public void Open(bool russian, int memoryMb, string jvmArgs)
    {
        _russian = russian;
        _memorySlider.Value = Math.Clamp(memoryMb > 0 ? memoryMb : _recommendedMb, _memorySlider.Minimum, _memorySlider.Maximum);
        _jvmInput.Text = jvmArgs;
        ApplyLocalization(russian);
        IsVisible = true;
        _closeButton.Focus();
    }

    public void ApplyLocalization(bool russian)
    {
        _russian = russian;
        _titleText.Text = Strings.SettingsTitle(russian);
        _languageLabel.Text = Strings.LanguageLabel(russian);
        _memoryLabel.Text = Strings.MemoryLabel(russian);
        _jvmLabel.Text = Strings.JvmArgsLabel(russian);
        _openFolderButton.Content = Strings.OpenFolder(russian);
        ToolTip.SetTip(_closeButton, Strings.CloseTooltip(russian));
        _langEnButton.Classes.Set("active", !russian);
        _langRuButton.Classes.Set("active", russian);
        UpdateMemoryText();
    }

    public bool TryApplyAndClose()
    {
        int mb = (int)_memorySlider.Value;
        // Leaving it on the recommended amount keeps it automatic.
        _onMemoryChanged(mb == _recommendedMb ? 0 : mb);
        _onJvmArgsChanged((_jvmInput.Text ?? string.Empty).Trim());
        IsVisible = false;
        _onClosed();
        return true;
    }

    private void SelectLanguage(bool russian)
    {
        if (_russian == russian) return;
        ApplyLocalization(russian);
        _onLanguageChanged(russian);
    }

    private void UpdateMemoryText()
    {
        int mb = (int)_memorySlider.Value;
        _memoryValue.Text = Strings.FormatGb(mb, _russian);
        _memoryHint.Text = Strings.MemoryRecommended(_recommendedMb, _russian);
        _memoryHint.Foreground = UiTheme.Brush(mb < 4096 ? Color.FromRgb(240, 170, 120) : UiTheme.TextMuted);
    }

    private static TextBlock Label() => new()
    {
        FontSize = 13,
        Foreground = UiTheme.Brush(UiTheme.TextPrimary),
    };

    private static TextBlock Hint() => new()
    {
        FontSize = 11.5,
        Foreground = UiTheme.Brush(UiTheme.TextMuted),
    };
}
