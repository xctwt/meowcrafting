using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Meowcrafting;

/// <summary>
/// Pixel-framed progress bar supporting determinate (0..1) and smooth
/// indeterminate shimmer states harmonized with Lantern.png colors.
/// </summary>
internal sealed class PixelProgressBar : Control
{
    private readonly DispatcherTimer _timer;
    private readonly SolidColorBrush _trackBg = new(Color.FromArgb(230, 8, 13, 26));
    private readonly Pen _borderPen = new(new SolidColorBrush(UiTheme.BorderSubtle), 1);
    private readonly Pen _innerHighlightPen = new(new SolidColorBrush(Color.FromArgb(35, 255, 255, 255)), 1);
    private readonly SolidColorBrush _highlightBar = new(Color.FromArgb(95, 255, 246, 204));
    private readonly SolidColorBrush _segmentDivider = new(Color.FromArgb(65, 8, 14, 28));
    private readonly LinearGradientBrush _fillBrush;

    private double? _fraction;
    private bool _active;
    private double _indeterminatePhase;

    public PixelProgressBar()
    {
        Height = 10;
        ClipToBounds = true;

        _fillBrush = UiTheme.HorizontalGradient(
            Color.FromRgb(48, 174, 122),
            Color.FromRgb(245, 190, 86));

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _timer.Tick += (_, _) =>
        {
            _indeterminatePhase = (_indeterminatePhase + 0.022) % 1.0;
            InvalidateVisual();
        };
    }

    public void SetState(bool active, double? fraction)
    {
        _active = active;
        _fraction = fraction.HasValue ? Math.Clamp(fraction.Value, 0.0, 1.0) : null;

        var needsAnim = _active && !_fraction.HasValue;
        if (needsAnim && !_timer.IsEnabled)
            _timer.Start();
        else if (!needsAnim && _timer.IsEnabled)
            _timer.Stop();

        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 4 || h <= 4) return;

        // Track background + crisp 1px pixel frame
        var trackRect = new Rect(0.5, 0.5, w - 1, h - 1);
        context.DrawRectangle(_trackBg, _borderPen, trackRect);

        var innerX = 2.0;
        var innerY = 2.0;
        var innerW = Math.Max(0, w - 4.0);
        var innerH = Math.Max(0, h - 4.0);

        if (_active && innerW > 2)
        {
            if (_fraction.HasValue)
            {
                var fillW = Math.Round(innerW * _fraction.Value);
                if (fillW > 0)
                {
                    var fillRect = new Rect(innerX, innerY, fillW, innerH);
                    context.FillRectangle(_fillBrush, fillRect);
                    // Crisp top pixel gloss
                    context.FillRectangle(_highlightBar, new Rect(innerX, innerY, fillW, Math.Min(2, innerH)));
                }
            }
            else
            {
                // Smooth sliding festive block for indeterminate mode
                var segW = Math.Max(36, Math.Round(innerW * 0.30));
                var travel = innerW + segW;
                var startX = innerX + _indeterminatePhase * travel - segW;
                var clampedLeft = Math.Max(innerX, startX);
                var clampedRight = Math.Min(innerX + innerW, startX + segW);
                var drawW = clampedRight - clampedLeft;
                if (drawW > 0)
                {
                    context.FillRectangle(_fillBrush, new Rect(clampedLeft, innerY, drawW, innerH));
                    context.FillRectangle(_highlightBar, new Rect(clampedLeft, innerY, drawW, Math.Min(2, innerH)));
                }
            }
        }

        // Subtle pixel notches dividing the bar into game-like blocks
        const double step = 12.0;
        for (var x = innerX + step; x < innerX + innerW - 2; x += step)
        {
            context.FillRectangle(_segmentDivider, new Rect(Math.Floor(x), innerY, 1, innerH));
        }

        // Subtle bottom lip sheen
        context.DrawLine(_innerHighlightPen, new Point(2, h - 2), new Point(w - 2, h - 2));
    }
}
