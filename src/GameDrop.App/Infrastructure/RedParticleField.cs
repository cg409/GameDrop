using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Which corner of the backdrop feeds the ember field.
    /// </summary>
    public enum ParticleCorner
    {
        BottomLeft,
        TopRight
    }

    /// <summary>
    /// A small ember/fire emitter for the fullscreen backdrop. The
    /// bottom-left corner - where the artwork's red LED-like glow sits -
    /// gets the full stream; the top-right corner gets a quarter-strength
    /// accent.
    ///
    /// Every ember follows its own curved path: two oscillators shape the
    /// sideways wander, a vertical bob softens the climb, and a fast
    /// flicker modulates brightness, so no two sparks travel in the same
    /// straight line.
    ///
    /// It is built for low-end machines as well as fast ones:
    ///  * each field only covers its corner, so WPF never repaints the
    ///    whole screen for a few sparks;
    ///  * all particles are drawn by one <see cref="OnRender"/> pass, and a
    ///    single shared low-rate clock drives every field;
    ///  * frozen brushes and a cached glow sprite keep allocations at zero;
    ///  * count and tick rate scale with the WPF render tier;
    ///  * the clock stops while the window is inactive/minimized or the
    ///    view is hidden, and the layer is skipped entirely when Windows
    ///    animations are disabled.
    /// </summary>
    public sealed class RedParticleField : FrameworkElement
    {
        private const double MaxEmitterWidth = 500;

        private sealed class Ember
        {
            public double StartX;
            public double StartY;
            public double Travel;
            public double DriftX;
            public double Size;
            public double DurationMs;
            public double AgeMs;
            public double PeakOpacity;
            public double Sway1Amp;
            public double Sway1Turns;
            public double Sway1Phase;
            public double Sway2Amp;
            public double Sway2Turns;
            public double Sway2Phase;
            public double BobAmp;
            public double BobTurns;
            public double BobPhase;
            public double FlickerHz;
            public double FlickerPhase;
            public double FlickerDepth;
            public bool Falls;
            public Brush Brush;
        }

        private readonly List<Ember> _embers = new List<Ember>();
        private Window _window;
        private ImageSource _glowSprite;
        private long _lastTick;
        private bool _loaded;
        private bool _playing;

        public static readonly DependencyProperty CornerProperty =
            DependencyProperty.Register(
                "Corner",
                typeof(ParticleCorner),
                typeof(RedParticleField),
                new FrameworkPropertyMetadata(
                    ParticleCorner.BottomLeft,
                    FrameworkPropertyMetadataOptions.AffectsRender,
                    OnCornerChanged));

        public ParticleCorner Corner
        {
            get { return (ParticleCorner)GetValue(CornerProperty); }
            set { SetValue(CornerProperty, value); }
        }

        private static void OnCornerChanged(
            DependencyObject d,
            DependencyPropertyChangedEventArgs e)
        {
            var field = d as RedParticleField;
            if (field != null && field._loaded)
            {
                field.Seed();
            }
        }

        public RedParticleField()
        {
            IsHitTestVisible = false;
            ClipToBounds = true;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.LowQuality);
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += OnIsVisibleChanged;
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            if (_loaded && (sizeInfo.WidthChanged || sizeInfo.HeightChanged))
            {
                Seed();
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _loaded = true;
            AttachWindow();
            Seed();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _loaded = false;
            DetachWindow();
            Stop();
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue && _loaded && _embers.Count == 0 && ActualWidth > 2)
            {
                Seed();
            }
            else
            {
                UpdatePlayback();
            }
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            UpdatePlayback();
        }

        private void AttachWindow()
        {
            var window = Window.GetWindow(this);
            if (ReferenceEquals(window, _window))
            {
                return;
            }

            DetachWindow();
            _window = window;
            if (_window != null)
            {
                _window.Activated += OnWindowStateChanged;
                _window.Deactivated += OnWindowStateChanged;
                _window.StateChanged += OnWindowStateChanged;
            }
        }

        private void DetachWindow()
        {
            if (_window == null)
            {
                return;
            }

            _window.Activated -= OnWindowStateChanged;
            _window.Deactivated -= OnWindowStateChanged;
            _window.StateChanged -= OnWindowStateChanged;
            _window = null;
        }

        private bool CanAnimate
        {
            get
            {
                if (!IsVisible)
                {
                    return false;
                }

                return _window == null
                    || (_window.IsActive && _window.WindowState != WindowState.Minimized);
            }
        }

        private void UpdatePlayback()
        {
            if (_embers.Count == 0)
            {
                if (_playing)
                {
                    SharedClock.Leave(this);
                    _playing = false;
                }

                return;
            }

            if (CanAnimate)
            {
                if (!_playing)
                {
                    _lastTick = Stopwatch.GetTimestamp();
                    _playing = true;
                    SharedClock.Join(this);
                }
            }
            else if (_playing)
            {
                SharedClock.Leave(this);
                _playing = false;
            }
        }

        private void Stop()
        {
            if (_playing)
            {
                SharedClock.Leave(this);
                _playing = false;
            }

            _embers.Clear();
            InvalidateVisual();
        }

        private void Advance()
        {
            if (_embers.Count == 0)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - _lastTick) * 1000.0 / Stopwatch.Frequency;
            _lastTick = now;

            // After a long stall, don't teleport the whole field forward.
            if (elapsed > 180)
            {
                elapsed = 180;
            }

            for (var i = 0; i < _embers.Count; i++)
            {
                var ember = _embers[i];
                ember.AgeMs += elapsed;
                while (ember.AgeMs >= ember.DurationMs)
                {
                    ember.AgeMs -= ember.DurationMs;
                }
            }

            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);

            if (_embers.Count == 0)
            {
                return;
            }

            for (var i = 0; i < _embers.Count; i++)
            {
                var ember = _embers[i];
                var t = ember.AgeMs / ember.DurationMs;

                // Smoothstep: gentle launch, gentle coast, no frame jumps.
                var travel = t * t * (3 - 2 * t);

                var x = ember.StartX
                    + ember.DriftX * t
                    + ember.Sway1Amp * Math.Sin(
                        ember.Sway1Phase + t * Math.PI * 2 * ember.Sway1Turns)
                    + ember.Sway2Amp * Math.Sin(
                        ember.Sway2Phase + t * Math.PI * 2 * ember.Sway2Turns);

                var y = ember.Falls
                    ? ember.StartY + ember.Travel * travel
                    : ember.StartY - ember.Travel * travel;
                y += ember.BobAmp * Math.Sin(
                    ember.BobPhase + t * Math.PI * 2 * ember.BobTurns);

                var fadeIn = Math.Min(1, t / 0.12);
                var fadeOut = 1 - t * t;
                var flicker = 1 - ember.FlickerDepth * (0.5 + 0.5 * Math.Sin(
                    ember.FlickerPhase
                    + ember.AgeMs / 1000.0 * ember.FlickerHz * Math.PI * 2));
                var opacity = ember.PeakOpacity * fadeIn * fadeOut * flicker;

                if (opacity < 0.004)
                {
                    continue;
                }

                // Sparks cool and shrink; glows spread a little as they
                // drift, which keeps the field from looking stamped.
                var size = ember.Brush == null
                    ? ember.Size * (1 + 0.25 * t)
                    : ember.Size * (1 - 0.35 * t);

                drawingContext.PushOpacity(opacity);
                if (ember.Brush == null)
                {
                    var glow = _glowSprite;
                    if (glow != null)
                    {
                        drawingContext.DrawImage(
                            glow,
                            new Rect(
                                x - size / 2,
                                y - size / 2,
                                size,
                                size));
                    }
                }
                else
                {
                    var radius = Math.Max(0.5, size / 2);
                    drawingContext.DrawEllipse(
                        ember.Brush,
                        null,
                        new Point(x, y),
                        radius,
                        radius);
                }

                drawingContext.Pop();
            }
        }

        private void Seed()
        {
            Stop();

            // Reduced motion: the backdrop art already contains static
            // sparks, so skipping this layer keeps the scene complete.
            if (!HoverMotion.AnimationsEnabled)
            {
                return;
            }

            var width = ActualWidth;
            var height = ActualHeight;
            if (width < 2 || height < 2)
            {
                return;
            }

            // Scale the effect to the machine. Tier 2 gets the full ember
            // stream; software-rendered Tier 0 gets a handful of sparks at
            // a lower cadence so integrated/remote GPUs stay quiet.
            var tier = RenderCapability.Tier >> 16;
            int specks;
            int glows;
            int frameRate;
            if (tier >= 2)
            {
                specks = 10;
                glows = 2;
                frameRate = 30;
            }
            else if (tier == 1)
            {
                specks = 7;
                glows = 1;
                frameRate = 24;
            }
            else
            {
                specks = 4;
                glows = 1;
                frameRate = 18;
            }

            var bottom = Corner == ParticleCorner.BottomLeft;
            if (bottom)
            {
                if (width < 500)
                {
                    specks = Math.Max(4, (specks * 2) / 3);
                    glows = Math.Max(1, (glows * 2) / 3);
                }
            }
            else
            {
                // A quarter-strength accent in the opposite corner.
                specks = Math.Max(1, (int)Math.Round(specks * 0.25));
                glows = Math.Max(0, glows / 2);
            }

            SharedClock.SetRate(frameRate);

            var random = new Random(Environment.TickCount + (bottom ? 0 : 9973));
            var emitterWidth = bottom
                ? Math.Min(width * 0.9, MaxEmitterWidth)
                : Math.Min(width * 0.72, 340);
            var maxTravel = bottom
                ? Math.Min(height * 0.8, 512)
                : Math.Min(height * 0.62, 300);

            if (glows > 0)
            {
                GetGlowSprite();
            }

            for (var i = 0; i < specks; i++)
            {
                var size = bottom
                    ? 1.3 + random.NextDouble() * 2.1
                    : 1.1 + random.NextDouble() * 1.6;
                var roll = random.NextDouble();
                var color = roll < 0.18
                    ? Color.FromRgb(255, 214, 148)
                    : roll < 0.62
                        ? Color.FromRgb(255, 142, 62)
                        : Color.FromRgb(255, 66, 52);
                var brush = new SolidColorBrush(color);
                brush.Freeze();

                _embers.Add(CreateEmber(random, brush, false, bottom, emitterWidth, maxTravel));
            }

            for (var i = 0; i < glows; i++)
            {
                _embers.Add(CreateEmber(random, null, true, bottom, emitterWidth, maxTravel));
            }

            InvalidateVisual();
            UpdatePlayback();
        }

        private Ember CreateEmber(
            Random random,
            Brush brush,
            bool isGlow,
            bool bottom,
            double emitterWidth,
            double maxTravel)
        {
            var depthBias = Math.Pow(random.NextDouble(), bottom ? 1.9 : 1.6);
            var startX = bottom
                ? depthBias * emitterWidth
                : ActualWidth - 8 - depthBias * emitterWidth;

            var duration = bottom
                ? 4200 + random.Next(3600)
                : 5200 + random.Next(3800);

            var ember = new Ember
            {
                StartX = startX,
                StartY = bottom
                    ? ActualHeight - 2 - random.NextDouble() * 24
                    : 2 + random.NextDouble() * 18,
                Travel = isGlow
                    ? maxTravel * (0.35 + random.NextDouble() * 0.35)
                    : 140 + random.NextDouble() * (maxTravel - 140),
                DriftX = (bottom ? 1 : -1) * (6 + random.NextDouble() * 26),
                Size = isGlow
                    ? (bottom ? 16 + random.NextDouble() * 28 : 12 + random.NextDouble() * 18)
                    : (bottom ? 1.3 + random.NextDouble() * 2.1 : 1.1 + random.NextDouble() * 1.6),
                DurationMs = duration,
                AgeMs = random.Next(duration),
                PeakOpacity = isGlow
                    ? (bottom ? 0.10 + random.NextDouble() * 0.10 : 0.05 + random.NextDouble() * 0.06)
                    : (bottom ? 0.42 + random.NextDouble() * 0.36 : 0.22 + random.NextDouble() * 0.20),
                Sway1Amp = (bottom ? 10 : 6) + random.NextDouble() * (bottom ? 26 : 16),
                Sway1Turns = 0.5 + random.NextDouble() * 1.1,
                Sway1Phase = random.NextDouble() * Math.PI * 2,
                Sway2Amp = 2 + random.NextDouble() * (bottom ? 9 : 6),
                Sway2Turns = 2 + random.NextDouble() * 2.5,
                Sway2Phase = random.NextDouble() * Math.PI * 2,
                BobAmp = 1.5 + random.NextDouble() * (bottom ? 6 : 4),
                BobTurns = 0.8 + random.NextDouble() * 1.8,
                BobPhase = random.NextDouble() * Math.PI * 2,
                FlickerHz = 1.5 + random.NextDouble() * 4,
                FlickerPhase = random.NextDouble() * Math.PI * 2,
                FlickerDepth = isGlow
                    ? 0.08 + random.NextDouble() * 0.08
                    : 0.14 + random.NextDouble() * 0.22,
                Falls = !bottom,
                Brush = isGlow ? null : brush
            };

            return ember;
        }

        private ImageSource GetGlowSprite()
        {
            if (_glowSprite != null)
            {
                return _glowSprite;
            }

            const int size = 64;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var brush = new RadialGradientBrush
                {
                    Center = new Point(0.5, 0.5),
                    GradientOrigin = new Point(0.5, 0.5),
                    RadiusX = 0.5,
                    RadiusY = 0.5
                };
                brush.GradientStops.Add(new GradientStop(
                    Color.FromArgb(0x99, 0xFF, 0x8A, 0x4A), 0));
                brush.GradientStops.Add(new GradientStop(
                    Color.FromArgb(0x44, 0xFF, 0x3A, 0x28), 0.42));
                brush.GradientStops.Add(new GradientStop(
                    Color.FromArgb(0x00, 0xFF, 0x2A, 0x22), 1));
                brush.Freeze();
                dc.DrawEllipse(
                    brush,
                    null,
                    new Point(size / 2.0, size / 2.0),
                    size / 2.0,
                    size / 2.0);
            }

            var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            _glowSprite = bitmap;
            return bitmap;
        }

        /// <summary>
        /// One dispatcher timer drives every live field, so two corners
        /// still cost one render pass per tick instead of two.
        /// </summary>
        private static class SharedClock
        {
            private static readonly List<RedParticleField> Fields =
                new List<RedParticleField>();

            private static DispatcherTimer _timer;
            private static int _rate;

            public static void SetRate(int rate)
            {
                if (rate < 8)
                {
                    rate = 8;
                }
                else if (rate > 60)
                {
                    rate = 60;
                }

                if (rate == _rate)
                {
                    return;
                }

                _rate = rate;
                if (_timer != null)
                {
                    _timer.Interval = TimeSpan.FromMilliseconds(1000.0 / rate);
                }
            }

            public static void Join(RedParticleField field)
            {
                if (!Fields.Contains(field))
                {
                    Fields.Add(field);
                }

                if (_timer == null)
                {
                    _timer = new DispatcherTimer(DispatcherPriority.Render)
                    {
                        Interval = TimeSpan.FromMilliseconds(1000.0 / (_rate == 0 ? 30 : _rate))
                    };
                    _timer.Tick += OnTick;
                }

                if (!_timer.IsEnabled)
                {
                    _timer.Start();
                }
            }

            public static void Leave(RedParticleField field)
            {
                Fields.Remove(field);
                if (Fields.Count == 0 && _timer != null)
                {
                    _timer.Stop();
                }
            }

            private static void OnTick(object sender, EventArgs e)
            {
                for (var i = Fields.Count - 1; i >= 0; i--)
                {
                    if (i < Fields.Count)
                    {
                        Fields[i].Advance();
                    }
                }
            }
        }
    }
}
