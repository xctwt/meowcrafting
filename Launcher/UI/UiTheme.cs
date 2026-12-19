using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Meowcrafting;

internal static class UiTheme
{
    public const string AssetBase = "avares://Meowcrafting/UI/Assets/";

    // Font family: Inter (provided by Avalonia.Fonts.Inter) with crisp Latin/Cyrillic fallbacks
    public static readonly FontFamily UiFont = new("Inter, Segoe UI, Noto Sans, sans-serif");

    // Palette harmonized directly with Lantern.png and the winter dusk landscape
    public static readonly Color DeepNight = Color.FromRgb(10, 16, 32);
    public static readonly Color DockSurface = Color.FromArgb(220, 12, 20, 38);
    public static readonly Color ModalSurface = Color.FromArgb(246, 13, 21, 40);
    public static readonly Color ModalBackdrop = Color.FromArgb(156, 6, 10, 22);

    public static readonly Color BorderSubtle = Color.FromArgb(145, 88, 114, 156);
    public static readonly Color BorderLight = Color.FromArgb(190, 138, 166, 210);
    public static readonly Color InputBg = Color.FromArgb(232, 8, 14, 28);

    // Lantern crimson (matches "MEOWCRAFTING" 3D letters)
    public static readonly Color CrimsonTop = Color.FromRgb(210, 66, 56);
    public static readonly Color CrimsonBase = Color.FromRgb(176, 38, 36);
    public static readonly Color CrimsonHover = Color.FromRgb(206, 52, 46);
    public static readonly Color CrimsonPressed = Color.FromRgb(142, 28, 28);
    public static readonly Color CrimsonShadow = Color.FromRgb(96, 18, 20);
    public static readonly Color CrimsonHighlight = Color.FromRgb(244, 136, 108);

    // Festive amber gold (matches "CHRISTMAS EDITION" and fairy lights)
    public static readonly Color Gold = Color.FromRgb(245, 186, 84);
    public static readonly Color GoldSoft = Color.FromArgb(210, 245, 198, 112);

    // Aurora emerald (matches the jade-green "7")
    public static readonly Color Emerald = Color.FromRgb(68, 198, 142);
    public static readonly Color EmeraldDark = Color.FromRgb(34, 122, 86);

    // Crisp snowy typography
    public static readonly Color TextPrimary = Color.FromRgb(244, 248, 254);
    public static readonly Color TextSecondary = Color.FromRgb(182, 198, 224);
    public static readonly Color TextMuted = Color.FromRgb(132, 150, 182);

    // Error banner
    public static readonly Color ErrorBg = Color.FromArgb(240, 74, 18, 24);
    public static readonly Color ErrorBorder = Color.FromRgb(224, 82, 74);
    public static readonly Color ErrorText = Color.FromRgb(255, 226, 222);

    // Control fills
    public static readonly Color GhostBg = Color.FromArgb(124, 14, 24, 46);
    public static readonly Color GhostHover = Color.FromArgb(196, 34, 52, 84);
    public static readonly Color GhostPressed = Color.FromArgb(230, 22, 34, 58);

    public static readonly Color ToggleInactiveBg = Color.FromArgb(110, 10, 18, 34);

    public static SolidColorBrush Brush(Color c) => new(c);

    public static Bitmap? LoadBitmap(string assetName)
    {
        try
        {
            var uri = new Uri(AssetBase + assetName);
            if (!AssetLoader.Exists(uri))
                return null;
            using var stream = AssetLoader.Open(uri);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    public static LinearGradientBrush VerticalGradient(Color top, Color bottom) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(top, 0),
            new GradientStop(bottom, 1),
        }
    };

    public static LinearGradientBrush HorizontalGradient(Color left, Color right) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(left, 0),
            new GradientStop(right, 1),
        }
    };

    /// <summary>
    /// Creates a pixel-styled button with reactive TemplateBindings so live
    /// Content updates (RU/EN switches), active classes, hover, pressed, and
    /// disabled states all update cleanly with zero FluentTheme wash.
    /// </summary>
    public static Button CreateStyledButton(
        string styleClass,
        Thickness padding,
        double fontSize,
        FontWeight fontWeight,
        Color fg,
        HorizontalAlignment hAlign = HorizontalAlignment.Center,
        VerticalAlignment vAlign = VerticalAlignment.Center)
    {
        var btn = new Button
        {
            Padding = padding,
            FontSize = fontSize,
            FontWeight = fontWeight,
            FontFamily = UiFont,
            Foreground = Brush(fg),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = hAlign,
            VerticalAlignment = vAlign,
            CornerRadius = new CornerRadius(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            FocusAdorner = null,
            Template = new FuncControlTemplate<Button>((control, _) =>
            {
                var presenter = new ContentPresenter
                {
                    Name = "PART_ContentPresenter",
                    [~ContentPresenter.ContentProperty] = control[~Button.ContentProperty],
                    [~ContentPresenter.ContentTemplateProperty] = control[~Button.ContentTemplateProperty],
                    [~ContentPresenter.HorizontalContentAlignmentProperty] = control[~Button.HorizontalContentAlignmentProperty],
                    [~ContentPresenter.VerticalContentAlignmentProperty] = control[~Button.VerticalContentAlignmentProperty],
                    [~ContentPresenter.ForegroundProperty] = control[~Button.ForegroundProperty],
                    [~ContentPresenter.FontFamilyProperty] = control[~Button.FontFamilyProperty],
                    [~ContentPresenter.FontSizeProperty] = control[~Button.FontSizeProperty],
                    [~ContentPresenter.FontWeightProperty] = control[~Button.FontWeightProperty],
                    [~ContentPresenter.PaddingProperty] = control[~Button.PaddingProperty],
                    RecognizesAccessKey = false,
                };

                var border = new Border
                {
                    Name = "PART_Border",
                    [~Border.BackgroundProperty] = control[~Button.BackgroundProperty],
                    [~Border.BorderBrushProperty] = control[~Button.BorderBrushProperty],
                    [~Border.BorderThicknessProperty] = control[~Button.BorderThicknessProperty],
                    [~Border.CornerRadiusProperty] = control[~Button.CornerRadiusProperty],
                    Child = presenter,
                };

                return border;
            })
        };

        btn.Classes.Add(styleClass);
        return btn;
    }

    /// <summary>
    /// Registers deterministic pixel button, toggle, and input styles on the Window.
    /// Styles target the Button itself (never overriding local template bindings),
    /// so hover/pressed/active/disabled states transition cleanly every time.
    /// </summary>
    public static void InstallWindowStyles(Window window)
    {
        window.Resources["ControlCornerRadius"] = new CornerRadius(0);
        window.Resources["OverlayCornerRadius"] = new CornerRadius(0);
        // One flat system: solid fills, no borders, no gradients, 4px corners.
        var clear = Brush(Colors.Transparent);
        var none = new Thickness(0);
        var dim = Brush(Color.FromArgb(185, 214, 222, 238));
        var hoverWash = Brush(Color.FromArgb(28, 255, 255, 255));
        var pressWash = Brush(Color.FromArgb(18, 255, 255, 255));
        var activeFill = Brush(Color.FromArgb(46, 255, 255, 255));
        var mutedFg = Brush(Color.FromArgb(120, 214, 222, 238));

        window.Styles.Add(MakeButtonStyle("play-btn", Brush(Color.FromRgb(196, 48, 44)), clear, none, Brush(TextPrimary)));
        window.Styles.Add(MakeButtonPseudoStyle("play-btn", ":pointerover", bg: Brush(Color.FromRgb(214, 60, 54))));
        window.Styles.Add(MakeButtonPseudoStyle("play-btn", ":pressed", bg: Brush(Color.FromRgb(164, 38, 36))));
        window.Styles.Add(MakeButtonPseudoStyle("play-btn", ":disabled", bg: Brush(Color.FromArgb(150, 96, 40, 40)), fg: mutedFg));

        window.Styles.Add(MakeButtonStyle("cancel-btn", Brush(Color.FromArgb(225, 36, 44, 64)), clear, none, Brush(TextPrimary)));
        window.Styles.Add(MakeButtonPseudoStyle("cancel-btn", ":pointerover", bg: Brush(Color.FromArgb(235, 52, 62, 86))));
        window.Styles.Add(MakeButtonPseudoStyle("cancel-btn", ":disabled", fg: mutedFg));

        // Neutral filled button (e.g. Open folder)
        window.Styles.Add(MakeButtonStyle("sec-btn", Brush(Color.FromArgb(30, 255, 255, 255)), clear, none, Brush(TextPrimary)));
        window.Styles.Add(MakeButtonPseudoStyle("sec-btn", ":pointerover", bg: Brush(Color.FromArgb(48, 255, 255, 255))));
        window.Styles.Add(MakeButtonPseudoStyle("sec-btn", ":pressed", bg: pressWash));

        // Segmented control segments: only the active one gets a fill
        window.Styles.Add(MakeButtonStyle("seg-btn", clear, clear, none, dim));
        window.Styles.Add(MakeButtonPseudoStyle("seg-btn", ":pointerover", bg: hoverWash, fg: Brush(TextPrimary)));
        window.Styles.Add(MakeButtonClassStyle("seg-btn", "active", bg: activeFill, fg: Brush(TextPrimary)));
        window.Styles.Add(MakeButtonPseudoStyle("seg-btn", ":disabled", fg: mutedFg));

        // Text-only and icon-only buttons
        window.Styles.Add(MakeButtonStyle("link-btn", clear, clear, none, dim));
        window.Styles.Add(MakeButtonPseudoStyle("link-btn", ":pointerover", fg: Brush(TextPrimary)));
        window.Styles.Add(MakeButtonStyle("icon-btn", clear, clear, none, dim));
        window.Styles.Add(MakeButtonPseudoStyle("icon-btn", ":pointerover", bg: hoverWash, fg: Brush(TextPrimary)));
        window.Styles.Add(MakeButtonPseudoStyle("icon-btn", ":disabled", fg: mutedFg));
        window.Styles.Add(MakeButtonStyle("toast-close", clear, clear, none, Brush(ErrorText)));
        window.Styles.Add(MakeButtonPseudoStyle("toast-close", ":pointerover", bg: hoverWash));

        // Crisp dark TextBox styling without harsh FluentTheme white glow
        var tbStyle = new Style(x => x.OfType<TextBox>().Class("pixel-input"));
        tbStyle.Setters.Add(new Setter(TextBox.FontFamilyProperty, UiFont));
        tbStyle.Setters.Add(new Setter(TextBox.BackgroundProperty, Brush(InputBg)));
        tbStyle.Setters.Add(new Setter(TextBox.ForegroundProperty, Brush(TextPrimary)));
        tbStyle.Setters.Add(new Setter(TextBox.CaretBrushProperty, Brush(Gold)));
        tbStyle.Setters.Add(new Setter(TextBox.SelectionBrushProperty, Brush(Color.FromArgb(145, 76, 114, 178))));
        tbStyle.Setters.Add(new Setter(TextBox.SelectionForegroundBrushProperty, Brush(TextPrimary)));
        tbStyle.Setters.Add(new Setter(TextBox.BorderBrushProperty, Brush(BorderSubtle)));
        tbStyle.Setters.Add(new Setter(TextBox.BorderThicknessProperty, new Thickness(0)));
        tbStyle.Setters.Add(new Setter(TextBox.CornerRadiusProperty, new CornerRadius(0)));
        window.Styles.Add(tbStyle);

        var tbHover = new Style(x => x.OfType<TextBox>().Class("pixel-input").Class(":pointerover")
            .Template().OfType<Border>().Name("PART_BorderElement"));
        tbHover.Setters.Add(new Setter(Border.BackgroundProperty, Brush(Color.FromArgb(245, 12, 20, 38))));
        tbHover.Setters.Add(new Setter(Border.BorderBrushProperty, Brush(BorderLight)));
        window.Styles.Add(tbHover);

        var tbFocus = new Style(x => x.OfType<TextBox>().Class("pixel-input").Class(":focus")
            .Template().OfType<Border>().Name("PART_BorderElement"));
        tbFocus.Setters.Add(new Setter(Border.BackgroundProperty, Brush(Color.FromArgb(250, 12, 20, 38))));
        tbFocus.Setters.Add(new Setter(Border.BorderBrushProperty, Brush(Color.FromArgb(0, 0, 0, 0))));
        window.Styles.Add(tbFocus);
    }

    /// <summary>A quiet pill-shaped track holding "seg-btn" segments.</summary>
    public static Border Segmented(params Button[] segments)
    {
        var grid = new Grid();
        for (int i = 0; i < segments.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            segments[i].HorizontalAlignment = HorizontalAlignment.Stretch;
            segments[i].HorizontalContentAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(segments[i], i);
            grid.Children.Add(segments[i]);
        }
        return new Border
        {
            Background = Brush(Color.FromArgb(150, 6, 10, 20)),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(2),
            Child = grid,
        };
    }

    public static void StyleSlider(Slider slider)
    {
        var fill = Brush(Color.FromRgb(196, 48, 44));
        var track = Brush(Color.FromArgb(50, 255, 255, 255));
        var thumb = Brush(TextPrimary);
        foreach (var key in new[] { "SliderTrackValueFill", "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed" })
            slider.Resources[key] = fill;
        foreach (var key in new[] { "SliderTrackFill", "SliderTrackFillPointerOver", "SliderTrackFillPressed" })
            slider.Resources[key] = track;
        foreach (var key in new[] { "SliderThumbBackground", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed" })
            slider.Resources[key] = thumb;
        slider.Resources["SliderThumbCornerRadius"] = new CornerRadius(0);
        slider.Resources["ControlCornerRadius"] = new CornerRadius(0);
        slider.Resources["SliderHorizontalThumbWidth"] = 12.0;
        slider.Resources["SliderHorizontalThumbHeight"] = 20.0;
    }

    public static void AddActiveTextStyles(Window window)
    {
        // Foreground states are handled directly in MakeButtonPseudoStyle / MakeButtonClassStyle.
    }

    private static Style MakeButtonStyle(string cls, IBrush bg, IBrush border, Thickness thickness, IBrush fg)
    {
        var style = new Style(x => x.OfType<Button>().Class(cls));
        style.Setters.Add(new Setter(Button.BackgroundProperty, bg));
        style.Setters.Add(new Setter(Button.BorderBrushProperty, border));
        style.Setters.Add(new Setter(Button.BorderThicknessProperty, thickness));
        style.Setters.Add(new Setter(Button.ForegroundProperty, fg));
        return style;
    }

    private static Style MakeButtonPseudoStyle(
        string cls,
        string pseudo,
        IBrush? bg = null,
        IBrush? border = null,
        IBrush? fg = null,
        double translateY = 0)
    {
        var style = new Style(x => x.OfType<Button>().Class(cls).Class(pseudo));
        if (bg != null) style.Setters.Add(new Setter(Button.BackgroundProperty, bg));
        if (border != null) style.Setters.Add(new Setter(Button.BorderBrushProperty, border));
        if (fg != null) style.Setters.Add(new Setter(Button.ForegroundProperty, fg));
        if (translateY != 0)
            style.Setters.Add(new Setter(Visual.RenderTransformProperty, new TranslateTransform(0, translateY)));
        return style;
    }

    private static Style MakeButtonClassStyle(
        string cls,
        string activeClass,
        IBrush? bg = null,
        IBrush? border = null,
        IBrush? fg = null)
    {
        var style = new Style(x => x.OfType<Button>().Class(cls).Class(activeClass));
        if (bg != null) style.Setters.Add(new Setter(Button.BackgroundProperty, bg));
        if (border != null) style.Setters.Add(new Setter(Button.BorderBrushProperty, border));
        if (fg != null) style.Setters.Add(new Setter(Button.ForegroundProperty, fg));
        return style;
    }

    /// <summary>
    /// Crisp pixel-style decorative golden corner pixels for framed panels.
    /// </summary>
    public static void AddCornerAccents(Panel host, double size = 3, Color? color = null)
    {
        var c = color ?? Gold;
        var alignments = new[]
        {
            (HorizontalAlignment.Left, VerticalAlignment.Top),
            (HorizontalAlignment.Right, VerticalAlignment.Top),
            (HorizontalAlignment.Left, VerticalAlignment.Bottom),
            (HorizontalAlignment.Right, VerticalAlignment.Bottom),
        };
        foreach (var (ha, va) in alignments)
        {
            host.Children.Add(new Border
            {
                Width = size,
                Height = size,
                Background = Brush(c),
                HorizontalAlignment = ha,
                VerticalAlignment = va,
                IsHitTestVisible = false,
                Margin = new Thickness(2),
                Opacity = 0.72,
            });
        }
    }
}
