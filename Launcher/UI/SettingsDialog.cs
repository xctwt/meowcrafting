using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Meowcrafting;

/// <summary>
/// Settings shown in the style of a Windows ContentDialog: dimmed window, a card with
/// language, memory, Java arguments and the game folder, and a Done button in the footer.
/// </summary>
internal sealed class SettingsDialog : Grid
{
    private const int StepMb = 512;

    private readonly Action<bool> _onLanguageChanged;
    private readonly Action<int> _onMemoryChanged;
    private readonly Action<string> _onJvmArgsChanged;
    private readonly Action<bool> _onAppleSiliconChanged;
    private readonly Action _onClosed;
    private readonly int _recommendedMb = LauncherService.AutoMemoryMb();

    private readonly TextBlock _title = new() { FontSize = 20, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _languageLabel = new();
    private readonly ComboBox _language = new() { MinWidth = 140, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _memoryLabel = new();
    private readonly TextBlock _memoryValue = new() { FontWeight = FontWeight.SemiBold };
    private readonly Slider _memory = new();
    private readonly TextBlock _memoryHint = new() { FontSize = 12, Opacity = 0.7 };
    private readonly TextBlock _jvmLabel = new();
    private readonly TextBox _jvmArgs = new() { Watermark = "-XX:+UseG1GC" };
    private readonly TextBlock _appleSiliconLabel = new();
    private readonly ToggleSwitch _appleSilicon = new() { OnContent = "", OffContent = "", HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _appleSiliconHint = new() { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _repairLabel = new();
    private readonly TextBlock _repairHint = new() { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly Button _repair = new() { Margin = new Thickness(12, 0, 0, 0) };
    private readonly Button _openFolder = new();
    private readonly Button _done = new() { MinWidth = 120, HorizontalAlignment = HorizontalAlignment.Right, HorizontalContentAlignment = HorizontalAlignment.Center };

    private bool _russian;
    private bool _syncing;

    public SettingsDialog(
        Action<bool> onLanguageChanged,
        Action<int> onMemoryChanged,
        Action<string> onJvmArgsChanged,
        Action<bool> onAppleSiliconChanged,
        Action onRepair,
        Action onOpenFolder,
        Action onClosed)
    {
        _onLanguageChanged = onLanguageChanged;
        _onMemoryChanged = onMemoryChanged;
        _onJvmArgsChanged = onJvmArgsChanged;
        _onAppleSiliconChanged = onAppleSiliconChanged;
        _onClosed = onClosed;
        IsVisible = false;

        var smoke = new Border { Background = new SolidColorBrush(Color.FromArgb(0x4D, 0, 0, 0)) };
        smoke.PointerPressed += (_, _) => TryApplyAndClose();
        Children.Add(smoke);

        // Card: content area on top, darker footer with the button, like ContentDialog.
        var card = new Border
        {
            Width = 400,
            Margin = new Thickness(0, 16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(PlatformLook.DialogRadius),
            ClipToBounds = true,
            Background = new SolidColorBrush(PlatformLook.DialogColor),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 8 32 0 #66000000"),
        };
        var cardGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };

        var body = new StackPanel { Spacing = 12, Margin = new Thickness(24, 18, 24, 18) };
        body.Children.Add(_title);

        _language.Items.Add("English");
        _language.Items.Add("Русский");
        _language.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            bool ru = _language.SelectedIndex == 1;
            if (ru == _russian) return;
            ApplyLocalization(ru);
            _onLanguageChanged(ru);
        };
        body.Children.Add(Row(_languageLabel, _language));

        long totalMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
        _memory.Minimum = 2048;
        _memory.Maximum = Math.Clamp((totalMb - 2048) / StepMb * StepMb, 4096, 16384);
        _memory.TickFrequency = StepMb;
        _memory.SmallChange = StepMb;
        _memory.LargeChange = 1024;
        _memory.IsSnapToTickEnabled = true;
        PlatformLook.StyleSlider(_memory);
        _memory.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty) UpdateMemoryText();
        };
        var memory = new StackPanel { Spacing = 0 };
        memory.Children.Add(Row(_memoryLabel, _memoryValue));
        memory.Children.Add(_memory);
        memory.Children.Add(_memoryHint);
        body.Children.Add(memory);

        var jvm = new StackPanel { Spacing = 6 };
        _jvmArgs.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { TryApplyAndClose(); e.Handled = true; }
        };
        jvm.Children.Add(_jvmLabel);
        jvm.Children.Add(_jvmArgs);
        body.Children.Add(jvm);

        // Only Apple Silicon Macs get the choice between native arm64 and Rosetta.
        if (LauncherService.IsAppleSilicon)
        {
            var appleSilicon = new StackPanel { Spacing = 2 };
            appleSilicon.Children.Add(Row(_appleSiliconLabel, _appleSilicon));
            appleSilicon.Children.Add(_appleSiliconHint);
            body.Children.Add(appleSilicon);
        }

        var repairText = new StackPanel { Spacing = 2 };
        repairText.Children.Add(_repairLabel);
        repairText.Children.Add(_repairHint);
        _repair.Click += (_, _) =>
        {
            TryApplyAndClose();
            onRepair();
        };
        body.Children.Add(Row(repairText, _repair));

        _openFolder.Click += (_, _) => onOpenFolder();
        // Only the content scrolls, so Done is always in view.
        cardGrid.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

        _done.Classes.Add("accent");
        _done.Click += (_, _) => TryApplyAndClose();
        // Windows dialogs have a darker footer band; macOS and GNOME keep buttons on the card.
        var footer = PlatformLook.DialogFooterBand
            ? new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(32, 32, 32)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255)),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(24, 16),
                Child = Row(_openFolder, _done),
            }
            : new Border { Padding = new Thickness(24, 4, 24, 20), Child = Row(_openFolder, _done) };
        Grid.SetRow(footer, 1);
        cardGrid.Children.Add(footer);

        card.Child = cardGrid;
        Children.Add(card);
    }

    private static Grid Row(Control label, Control value)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        label.VerticalAlignment = VerticalAlignment.Center;
        value.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(label);
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        return grid;
    }

    public void Open(bool russian, int memoryMb, string jvmArgs, bool appleSiliconNative, bool canRepair)
    {
        _repair.IsEnabled = canRepair;
        _appleSilicon.IsChecked = appleSiliconNative;
        _memory.Value = Math.Clamp(memoryMb > 0 ? memoryMb : _recommendedMb, _memory.Minimum, _memory.Maximum);
        _jvmArgs.Text = jvmArgs;
        ApplyLocalization(russian);
        IsVisible = true;
        _done.Focus();
    }

    public void ApplyLocalization(bool russian)
    {
        _russian = russian;
        _syncing = true;
        _language.SelectedIndex = russian ? 1 : 0;
        _syncing = false;
        _title.Text = Strings.SettingsTitle(russian);
        _languageLabel.Text = Strings.LanguageLabel(russian);
        _memoryLabel.Text = Strings.MemoryLabel(russian);
        _jvmLabel.Text = Strings.JvmArgsLabel(russian);
        _appleSiliconLabel.Text = Strings.AppleSiliconLabel(russian);
        _appleSiliconHint.Text = Strings.AppleSiliconHint(russian);
        _repairLabel.Text = Strings.RepairLabel(russian);
        _repairHint.Text = Strings.RepairHint(russian);
        _repair.Content = Strings.Repair(russian);
        _openFolder.Content = Strings.OpenFolder(russian);
        _done.Content = Strings.Done(russian);
        UpdateMemoryText();
    }

    public bool TryApplyAndClose()
    {
        int mb = (int)_memory.Value;
        // Leaving it on the recommended amount keeps it automatic.
        _onMemoryChanged(mb == _recommendedMb ? 0 : mb);
        _onJvmArgsChanged((_jvmArgs.Text ?? string.Empty).Trim());
        if (LauncherService.IsAppleSilicon) _onAppleSiliconChanged(_appleSilicon.IsChecked == true);
        IsVisible = false;
        _onClosed();
        return true;
    }

    private void UpdateMemoryText()
    {
        int mb = (int)_memory.Value;
        _memoryValue.Text = Strings.FormatGb(mb, _russian);
        _memoryHint.Text = Strings.MemoryRecommended(_recommendedMb, _russian);
        if (mb < 4096) _memoryHint.Foreground = new SolidColorBrush(Color.FromRgb(252, 225, 0));
        else _memoryHint.ClearValue(TextBlock.ForegroundProperty);
    }
}
