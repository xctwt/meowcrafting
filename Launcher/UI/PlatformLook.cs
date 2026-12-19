using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Meowcrafting;

internal enum Look { Windows, Mac, Gnome }

/// <summary>
/// Makes the stock Fluent controls match the host OS: Windows 11 as-is, macOS (Aqua dark)
/// and GNOME (libadwaita dark) via style overrides. MEOWCRAFTING_LOOK=windows|mac|gnome
/// forces a look, so all three can be previewed on one machine.
/// </summary>
internal static class PlatformLook
{
    public static readonly Look Current = Detect();

    /// <summary>True when the real OS can draw its own backdrop under the window.</summary>
    public static bool NativeChrome =>
        (Current == Look.Windows && OperatingSystem.IsWindows()) || (Current == Look.Mac && OperatingSystem.IsMacOS());

    private static Look Detect()
    {
        switch (Environment.GetEnvironmentVariable("MEOWCRAFTING_LOOK")?.Trim().ToLowerInvariant())
        {
            case "windows": return Look.Windows;
            case "mac": return Look.Mac;
            case "gnome": return Look.Gnome;
        }
        if (OperatingSystem.IsMacOS()) return Look.Mac;
        if (OperatingSystem.IsLinux()) return Look.Gnome;
        return Look.Windows;
    }

    public static Color WindowColor => Current switch
    {
        Look.Mac => Color.FromRgb(30, 30, 30),
        Look.Gnome => Color.FromRgb(36, 36, 36),
        _ => Color.FromRgb(32, 32, 32),
    };

    public static Color DialogColor => Current switch
    {
        Look.Mac => Color.FromRgb(44, 44, 46),
        Look.Gnome => Color.FromRgb(56, 56, 56),
        _ => Color.FromRgb(43, 43, 43),
    };

    public static double DialogRadius => Current == Look.Windows ? 8 : 12;

    /// <summary>Windows dialogs put their buttons on a darker footer band; macOS and GNOME do not.</summary>
    public static bool DialogFooterBand => Current == Look.Windows;

    public static FontFamily? TitleFont => Current switch
    {
        Look.Windows => new FontFamily("Segoe UI Variable Display, Segoe UI"),
        _ => null,
    };

    public static void Apply(Window window)
    {
        if (Current == Look.Mac && OperatingSystem.IsMacOS())
            window.FontFamily = new FontFamily(".AppleSystemUIFont, Helvetica Neue");
        switch (Current)
        {
            case Look.Mac: AddMacStyles(window); break;
            case Look.Gnome: AddGnomeStyles(window); break;
        }
    }

    // ── macOS (Aqua, dark appearance) ────────────────────────────────────────
    private static void AddMacStyles(Window w)
    {
        var s = w.Styles;
        var push = Brush(255, 255, 255, 0.20);
        ButtonBase(s, radius: 6, padding: new Thickness(14, 3), minHeight: 28, weight: FontWeight.Normal);
        Presenter(s, null, null, push, Brushes.White);
        Presenter(s, null, ":pointerover", push, Brushes.White);          // no hover effect on macOS
        Presenter(s, null, ":pressed", Brush(255, 255, 255, 0.32), Brushes.White);
        Presenter(s, "accent", ":pointerover", null, null);               // accent keeps the system colour
        Field(w, radius: 6, minHeight: 28, bg: Brush(255, 255, 255, 0.06), border: Brush(255, 255, 255, 0.16),
            focusBorder: null, borderThickness: 1);
        Segment(s, track: Brush(255, 255, 255, 0.10), selected: Brush(255, 255, 255, 0.28), radius: 6, weight: FontWeight.Normal);
        ComboLike(s, radius: 6, bg: push);
        Add(s, x => x.OfType<HyperlinkButton>(), (TemplatedControl.ForegroundProperty, new SolidColorBrush(Color.FromRgb(65, 156, 255))));
    }

    // ── GNOME (libadwaita, dark style) ───────────────────────────────────────
    private static readonly Color AdwBlue = Color.FromRgb(53, 132, 228);

    private static void AddGnomeStyles(Window w)
    {
        var s = w.Styles;
        ButtonBase(s, radius: 6, padding: new Thickness(14, 5), minHeight: 34, weight: FontWeight.Bold);
        Presenter(s, null, null, Brush(255, 255, 255, 0.10), Brushes.White);
        Presenter(s, null, ":pointerover", Brush(255, 255, 255, 0.15), Brushes.White);
        Presenter(s, null, ":pressed", Brush(255, 255, 255, 0.30), Brushes.White);
        Presenter(s, "accent", null, new SolidColorBrush(AdwBlue), Brushes.White);
        Presenter(s, "accent", ":pointerover", new SolidColorBrush(Color.FromRgb(74, 146, 232)), Brushes.White);
        Presenter(s, "accent", ":pressed", new SolidColorBrush(Color.FromRgb(42, 111, 201)), Brushes.White);
        Field(w, radius: 6, minHeight: 34, bg: Brush(255, 255, 255, 0.08), border: Brushes.Transparent,
            focusBorder: new SolidColorBrush(Color.FromArgb(128, 53, 132, 228)), borderThickness: 2);
        Segment(s, track: Brush(255, 255, 255, 0.08), selected: Brush(255, 255, 255, 0.20), radius: 6, weight: FontWeight.Bold);
        ComboLike(s, radius: 6, bg: Brush(255, 255, 255, 0.10));
        Add(s, x => x.OfType<HyperlinkButton>(), (TemplatedControl.ForegroundProperty, new SolidColorBrush(Color.FromRgb(120, 174, 237))));
    }

    public static void StyleSlider(Slider slider)
    {
        if (Current != Look.Gnome) return;
        var accent = new SolidColorBrush(AdwBlue);
        foreach (var key in new[] { "SliderTrackValueFill", "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed" })
            slider.Resources[key] = accent;
        foreach (var key in new[] { "SliderThumbBackground", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed" })
            slider.Resources[key] = Brushes.White;
    }

    // ── helpers ──────────────────────────────────────────────────────────────
    private static IBrush Brush(byte r, byte g, byte b, double alpha) =>
        new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * 255), r, g, b));

    private static void Add(Styles s, Func<Selector?, Selector> selector, params (AvaloniaProperty Property, object? Value)[] setters)
    {
        var style = new Style(selector);
        foreach (var (p, v) in setters) style.Setters.Add(new Setter(p, v));
        s.Add(style);
    }

    private static void ButtonBase(Styles s, double radius, Thickness padding, double minHeight, FontWeight weight)
    {
        Add(s, x => x.OfType<Button>().Not(y => y.OfType<HyperlinkButton>()),
            (TemplatedControl.CornerRadiusProperty, new CornerRadius(radius)),
            (TemplatedControl.PaddingProperty, padding),
            (Layoutable.MinHeightProperty, minHeight),
            (TemplatedControl.FontWeightProperty, weight),
            (ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center),
            (TemplatedControl.BorderThicknessProperty, new Thickness(0)));
    }

    private static void Presenter(Styles s, string? cls, string? pseudo, IBrush? bg, IBrush? fg)
    {
        Selector Sel(Selector? x)
        {
            var q = x.OfType<Button>().Not(y => y.OfType<HyperlinkButton>()).Not(y => y.Class("subtle"));
            if (cls != null) q = q.Class(cls);
            if (pseudo != null) q = q.Class(pseudo);
            return q.Template().OfType<ContentPresenter>().Name("PART_ContentPresenter");
        }
        var style = new Style(Sel);
        if (bg != null) style.Setters.Add(new Setter(ContentPresenter.BackgroundProperty, bg));
        if (fg != null) style.Setters.Add(new Setter(ContentPresenter.ForegroundProperty, fg));
        style.Setters.Add(new Setter(ContentPresenter.BorderThicknessProperty, new Thickness(0)));
        if (style.Setters.Count > 0) s.Add(style);
    }

    // The Fluent TextBox template states have higher priority than window styles, so fields
    // are restyled through the theme resources the template reads instead.
    private static void Field(Window w, double radius, double minHeight, IBrush bg, IBrush border, IBrush? focusBorder, double borderThickness)
    {
        var r = w.Resources;
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" })
            r[key] = bg;
        r["TextControlBorderBrush"] = border;
        r["TextControlBorderBrushPointerOver"] = border;
        r["TextControlBorderBrushFocused"] = focusBorder ?? border;
        r["TextControlBorderThemeThickness"] = new Thickness(borderThickness);
        r["TextControlBorderThemeThicknessFocused"] = new Thickness(focusBorder != null ? 2 : borderThickness);
        r["TextControlForegroundFocused"] = Brushes.White;
        r["TextControlThemeMinHeight"] = minHeight;
        Add(w.Styles, x => x.OfType<TextBox>(),
            (TemplatedControl.CornerRadiusProperty, new CornerRadius(radius)),
            (Layoutable.MinHeightProperty, minHeight),
            (TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center));
    }

    private static void ComboLike(Styles s, double radius, IBrush bg)
    {
        Add(s, x => x.OfType<ComboBox>(),
            (TemplatedControl.CornerRadiusProperty, new CornerRadius(radius)),
            (TemplatedControl.BackgroundProperty, bg),
            (TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        foreach (var state in new[] { ":pointerover", ":pressed" })
        {
            var st = state;
            Add(s, x => x.OfType<ComboBox>().Class(st).Template().OfType<Border>().Name("Background"),
                (Border.BackgroundProperty, bg),
                (Border.BorderThicknessProperty, new Thickness(0)));
        }
    }

    // Segmented switch used for Nickname / Microsoft on macOS and GNOME.
    private static void Segment(Styles s, IBrush track, IBrush selected, double radius, FontWeight weight)
    {
        Add(s, x => x.OfType<Border>().Class("segment-track"),
            (Border.BackgroundProperty, track),
            (Border.CornerRadiusProperty, new CornerRadius(radius + 1)),
            (Decorator.PaddingProperty, new Thickness(2)));
        Add(s, x => x.OfType<ToggleButton>().Class("segment"),
            (TemplatedControl.CornerRadiusProperty, new CornerRadius(radius)),
            (TemplatedControl.FontWeightProperty, weight),
            (TemplatedControl.PaddingProperty, new Thickness(16, 3)),
            (Layoutable.MinHeightProperty, 26.0));
        foreach (var state in new[] { (string?)null, ":pointerover", ":pressed" })
        {
            var st = state;
            Add(s, x =>
                {
                    var q = x.OfType<ToggleButton>().Class("segment");
                    if (st != null) q = q.Class(st);
                    return q.Template().OfType<ContentPresenter>().Name("PART_ContentPresenter");
                },
                (ContentPresenter.BackgroundProperty, Brushes.Transparent),
                (ContentPresenter.ForegroundProperty, Brushes.White),
                (ContentPresenter.BorderThicknessProperty, new Thickness(0)));
        }
        foreach (var state in new[] { (string?)null, ":pointerover", ":pressed" })
        {
            var st = state;
            Add(s, x =>
                {
                    var q = x.OfType<ToggleButton>().Class("segment").Class(":checked");
                    if (st != null) q = q.Class(st);
                    return q.Template().OfType<ContentPresenter>().Name("PART_ContentPresenter");
                },
                (ContentPresenter.BackgroundProperty, selected),
                (ContentPresenter.ForegroundProperty, Brushes.White));
        }
    }
}

/// <summary>
/// Nickname / Microsoft chooser: a Windows TabStrip (SelectorBar look) on Windows,
/// a segmented control on macOS and GNOME.
/// </summary>
internal sealed class AccountSwitch : ContentControl
{
    private readonly TabStrip? _tabs;
    private readonly TabStripItem? _tabA, _tabB;
    private readonly ToggleButton? _segA, _segB;
    private int _selected;

    public event Action<int>? Changed;

    public AccountSwitch(int selected)
    {
        _selected = selected;
        HorizontalAlignment = HorizontalAlignment.Left;
        if (PlatformLook.Current == Look.Windows)
        {
            _tabA = new TabStripItem { FontSize = 14, MinHeight = 32, Padding = new Thickness(0, 0, 16, 0) };
            _tabB = new TabStripItem { FontSize = 14, MinHeight = 32, Padding = new Thickness(0, 0, 16, 0) };
            _tabs = new TabStrip();
            _tabs.Items.Add(_tabA);
            _tabs.Items.Add(_tabB);
            _tabs.SelectedIndex = selected;
            _tabs.SelectionChanged += (_, _) => Select(_tabs.SelectedIndex);
            Content = _tabs;
        }
        else
        {
            _segA = new ToggleButton { IsChecked = selected == 0 };
            _segB = new ToggleButton { IsChecked = selected == 1 };
            _segA.Classes.Add("segment");
            _segB.Classes.Add("segment");
            _segA.Click += (_, _) => Select(0);
            _segB.Click += (_, _) => Select(1);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            row.Children.Add(_segA);
            row.Children.Add(_segB);
            var track = new Border { Child = row };
            track.Classes.Add("segment-track");
            Content = track;
        }
    }

    public void SetLabels(string first, string second)
    {
        if (_tabA != null) { _tabA.Content = first; _tabB!.Content = second; }
        if (_segA != null) { _segA.Content = first; _segB!.Content = second; }
    }

    private void Select(int index)
    {
        if (index < 0) return;
        if (_segA != null)
        {
            // Segments behave like radio buttons: clicking the selected one keeps it selected.
            _segA.IsChecked = index == 0;
            _segB!.IsChecked = index == 1;
        }
        if (index == _selected) return;
        _selected = index;
        Changed?.Invoke(index);
    }
}
