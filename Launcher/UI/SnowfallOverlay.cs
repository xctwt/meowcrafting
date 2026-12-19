using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Meowcrafting;

/// <summary>
/// Renders crisp integer-snapped animated pixel snowfall, subtle twinkling stars,
/// and gentle warm lantern halos harmonized with winter-dusk.png.
/// </summary>
internal sealed class SnowfallOverlay : Control
{
    private const double PixelScale = 2.0;
    private const int FlakeCount = 74;
    private const int StarCount = 12;

    /// <summary>Lantern halos and stars tuned to the old background picture; off by default.</summary>
    public bool DrawScenery { get; set; }

    private struct Flake
    {
        public double X;        // normalized 0..1
        public double Y;        // normalized 0..1
        public double SpeedY;   // fraction of height per second
        public double Drift;    // horizontal wind drift
        public double Phase;    // sine sway phase
        public double Amp;      // sway amplitude
        public double Size;     // pixel units (2, 3, or 4)
        public byte Alpha;
        public byte Layer;      // 0 far, 1 mid, 2 near
    }

    private struct TwinkleStar
    {
        public double X;
        public double Y;
        public double Phase;
        public double Speed;
    }

    private readonly Flake[] _flakes = new Flake[FlakeCount];
    private readonly TwinkleStar[] _stars = new TwinkleStar[StarCount];
    private readonly DispatcherTimer _timer;
    private readonly SolidColorBrush[] _flakeBrushes;
    private readonly SolidColorBrush _starBrush = new(Color.FromRgb(255, 248, 224));
    private readonly RadialGradientBrush _cabinGlow;
    private readonly RadialGradientBrush _fenceGlow;

    private double _elapsed;
    private DateTime _lastTick;
    private bool _running;

    public SnowfallOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;

        var rng = new Random(20261225);

        // Pre-allocate brushes so per-frame Render() generates zero GC pressure
        _flakeBrushes = new[]
        {
            new SolidColorBrush(Color.FromArgb(115, 210, 226, 248)),
            new SolidColorBrush(Color.FromArgb(175, 232, 242, 255)),
            new SolidColorBrush(Color.FromArgb(228, 248, 252, 255)),
        };

        for (var i = 0; i < FlakeCount; i++)
        {
            var layer = i < 36 ? (byte)0 : (i < 62 ? (byte)1 : (byte)2);
            _flakes[i] = new Flake
            {
                X = rng.NextDouble(),
                Y = rng.NextDouble(),
                SpeedY = layer switch
                {
                    0 => 0.022 + rng.NextDouble() * 0.018,
                    1 => 0.044 + rng.NextDouble() * 0.028,
                    _ => 0.072 + rng.NextDouble() * 0.036,
                },
                Drift = 0.008 + rng.NextDouble() * 0.014,
                Phase = rng.NextDouble() * Math.PI * 2,
                Amp = layer switch
                {
                    0 => 0.006 + rng.NextDouble() * 0.008,
                    1 => 0.010 + rng.NextDouble() * 0.014,
                    _ => 0.014 + rng.NextDouble() * 0.018,
                },
                Size = layer == 0 ? 2.0 : (layer == 1 ? 2.0 : 4.0),
                Alpha = layer switch { 0 => 115, 1 => 175, _ => 228 },
                Layer = layer,
            };
        }

        // Subtle stars in upper twilight sky clear of moon & hero logo core
        var starCoords = new (double X, double Y)[]
        {
            (0.05, 0.08), (0.23, 0.06), (0.37, 0.11), (0.52, 0.07),
            (0.66, 0.09), (0.79, 0.06), (0.91, 0.12), (0.85, 0.24),
            (0.11, 0.29), (0.44, 0.16), (0.72, 0.18), (0.95, 0.30),
        };
        for (var i = 0; i < StarCount; i++)
        {
            _stars[i] = new TwinkleStar
            {
                X = starCoords[i].X,
                Y = starCoords[i].Y,
                Phase = rng.NextDouble() * Math.PI * 2,
                Speed = 1.4 + rng.NextDouble() * 1.8,
            };
        }

        _cabinGlow = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(46, 255, 206, 118), 0),
                new GradientStop(Color.FromArgb(0, 255, 180, 88), 1),
            }
        };

        _fenceGlow = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(52, 255, 200, 108), 0),
                new GradientStop(Color.FromArgb(0, 255, 174, 80), 1),
            }
        };

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33), // ~30 FPS crisp cozy pixel motion
        };
        _timer.Tick += OnTick;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _lastTick = DateTime.UtcNow;
        _timer.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _timer.Stop();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = (now - _lastTick).TotalSeconds;
        _lastTick = now;
        if (dt <= 0 || dt > 0.25) dt = 0.033;

        _elapsed += dt;
        var windPulse = Math.Sin(_elapsed * 0.28) * 0.008;

        for (var i = 0; i < FlakeCount; i++)
        {
            ref var f = ref _flakes[i];
            f.Y += f.SpeedY * dt;
            f.X += (f.Drift + windPulse) * dt;

            if (f.Y > 1.03)
            {
                f.Y = -0.02;
                // Spread wrap deterministically to avoid visible clumping
                f.X = (f.X + 0.371 + (i * 0.017)) % 1.0;
            }
            if (f.X > 1.03) f.X -= 1.06;
            else if (f.X < -0.03) f.X += 1.06;
        }

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        // Snow only: the lantern halos and stars belonged to the old background picture.
        if (DrawScenery)
        {
        // 1. Gentle warm pulsing lantern halos over winter-dusk.png landmarks
        var pulseA = 0.65 + 0.35 * Math.Sin(_elapsed * 2.1);
        var pulseB = 0.60 + 0.40 * Math.Sin(_elapsed * 2.7 + 1.4);

        using (context.PushOpacity(pulseA))
        {
            // Cabin lantern & windows (~x=330/430, y=162/260)
            context.DrawEllipse(_cabinGlow, null, new Point(w * 0.77, h * 0.62), w * 0.085, h * 0.11);
        }
        using (context.PushOpacity(pulseB))
        {
            // Fence lantern (~x=94/430, y=200/260)
            context.DrawEllipse(_fenceGlow, null, new Point(w * 0.219, h * 0.768), w * 0.048, h * 0.072);
        }

        // 2. Twinkling pixel stars
        for (var i = 0; i < StarCount; i++)
        {
            ref var s = ref _stars[i];
            var twinkle = 0.25 + 0.75 * Math.Max(0, Math.Sin(_elapsed * s.Speed + s.Phase));
            if (twinkle < 0.35) continue;

            var sx = Snap(s.X * w);
            var sy = Snap(s.Y * h);
            using (context.PushOpacity(twinkle * 0.85))
            {
                context.FillRectangle(_starBrush, new Rect(sx, sy, PixelScale, PixelScale));
                if (twinkle > 0.78)
                {
                    using (context.PushOpacity(0.5))
                    {
                        context.FillRectangle(_starBrush, new Rect(sx - PixelScale, sy, PixelScale, PixelScale));
                        context.FillRectangle(_starBrush, new Rect(sx + PixelScale, sy, PixelScale, PixelScale));
                        context.FillRectangle(_starBrush, new Rect(sx, sy - PixelScale, PixelScale, PixelScale));
                        context.FillRectangle(_starBrush, new Rect(sx, sy + PixelScale, PixelScale, PixelScale));
                    }
                }
            }
        }

        }

        // 3. Crisp integer-snapped layered pixel snowfall
        for (var i = 0; i < FlakeCount; i++)
        {
            ref var f = ref _flakes[i];
            var sway = Math.Sin(_elapsed * (0.9 + f.Layer * 0.35) + f.Phase) * f.Amp;
            var fx = Snap((f.X + sway) * w);
            var fy = Snap(f.Y * h);
            var brush = _flakeBrushes[f.Layer];

            if (f.Layer == 2)
            {
                // Charming tiny pixel snowflake plus-shape for closest flakes
                context.FillRectangle(brush, new Rect(fx, fy, 2, 2));
                using (context.PushOpacity(0.58))
                {
                    context.FillRectangle(brush, new Rect(fx - 2, fy, 2, 2));
                    context.FillRectangle(brush, new Rect(fx + 2, fy, 2, 2));
                    context.FillRectangle(brush, new Rect(fx, fy - 2, 2, 2));
                    context.FillRectangle(brush, new Rect(fx, fy + 2, 2, 2));
                }
            }
            else
            {
                context.FillRectangle(brush, new Rect(fx, fy, f.Size, f.Size));
            }
        }
    }

    private static double Snap(double value) => Math.Floor(value / PixelScale) * PixelScale;
}
