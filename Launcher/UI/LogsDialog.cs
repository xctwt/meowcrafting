using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Meowcrafting;

/// <summary>Launcher and game output, with Copy and Open folder. Same dialog style as Settings.</summary>
internal sealed class LogsDialog : Grid
{
    private readonly TextBlock _title = new() { FontSize = 20, FontWeight = FontWeight.SemiBold };
    private readonly TextBox _text = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
        FontSize = 11,
        VerticalContentAlignment = VerticalAlignment.Top,
    };
    private readonly Button _copy = new() { MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly Button _openFolder = new();
    private readonly Button _close = new() { MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _copied = new() { FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Action _onClosed;
    private bool _dirty;
    private bool _russian;

    public LogsDialog(Action onClosed)
    {
        _onClosed = onClosed;
        IsVisible = false;

        var smoke = new Border { Background = new SolidColorBrush(Color.FromArgb(0x4D, 0, 0, 0)) };
        smoke.PointerPressed += (_, _) => Close();
        Children.Add(smoke);

        var card = new Border
        {
            Margin = new Thickness(24, 20),
            CornerRadius = new CornerRadius(PlatformLook.DialogRadius),
            ClipToBounds = true,
            Background = new SolidColorBrush(PlatformLook.DialogColor),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 8 32 0 #66000000"),
        };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(20, 16, 20, 16) };
        _title.Margin = new Thickness(0, 0, 0, 10);
        grid.Children.Add(_title);
        Grid.SetRow(_text, 1);
        grid.Children.Add(_text);

        _copy.Classes.Add("accent");
        _copy.Click += async (_, _) => await CopyAsync();
        _openFolder.Click += (_, _) =>
        {
            try { LauncherService.OpenFolderPath(System.IO.Path.GetDirectoryName(GameLog.FilePath)!); }
            catch (Exception) { }
        };
        _close.Click += (_, _) => Close();
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,8,Auto,8,*,Auto"), Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(_copy);
        Grid.SetColumn(_openFolder, 2);
        buttons.Children.Add(_openFolder);
        Grid.SetColumn(_copied, 4);
        _copied.Margin = new Thickness(12, 0, 0, 0);
        buttons.Children.Add(_copied);
        Grid.SetColumn(_close, 5);
        buttons.Children.Add(_close);
        Grid.SetRow(buttons, 2);
        grid.Children.Add(buttons);
        card.Child = grid;
        Children.Add(card);

        GameLog.LineAdded += _ => _dirty = true;
        _refresh.Tick += (_, _) =>
        {
            if (!_dirty || !IsVisible) return;
            _dirty = false;
            ShowText();
        };
    }

    public void Open(bool russian)
    {
        ApplyLocalization(russian);
        _copied.Text = "";
        ShowText();
        IsVisible = true;
        _refresh.Start();
        _close.Focus();
    }

    public void Close()
    {
        if (!IsVisible) return;
        IsVisible = false;
        _refresh.Stop();
        _onClosed();
    }

    public void ApplyLocalization(bool russian)
    {
        _russian = russian;
        _title.Text = Strings.LogsTitle(russian);
        _copy.Content = Strings.CopyLog(russian);
        _openFolder.Content = Strings.OpenFolder(russian);
        _close.Content = Strings.Close(russian);
    }

    private void ShowText()
    {
        var text = GameLog.IsEmpty ? Strings.LogsEmpty(_russian) : GameLog.Text();
        _text.Text = text;
        _text.CaretIndex = text.Length; // keep the newest lines in view
    }

    private async System.Threading.Tasks.Task CopyAsync()
    {
        _copied.Text = await CopyLogAsync(this) ? Strings.LogCopied(_russian) : "";
    }

    /// <summary>Copies the whole log to the clipboard. Returns false if the clipboard is unavailable.</summary>
    public static async System.Threading.Tasks.Task<bool> CopyLogAsync(Visual anchor)
    {
        try
        {
            if (TopLevel.GetTopLevel(anchor)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(GameLog.Text());
                return true;
            }
        }
        catch (Exception)
        {
        }
        return false;
    }
}
