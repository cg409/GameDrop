using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Adds the launcher's shared hover language: a small scale, a soft lift,
    /// an optional shadow bloom and an optional reveal layer. Only
    /// RenderTransform/Opacity are animated, so the layout never reflows.
    /// The behaviour snaps instead of animating when Windows asks for reduced
    /// motion, and it pauses when the element is unloaded.
    /// </summary>
    public static class HoverMotion
    {
        private sealed class State
        {
            public ScaleTransform Scale;
            public TranslateTransform Translate;
            public double BaseShadowOpacity;
            public int BaseZIndex;
            public bool ZIndexStored;
            public UIElement ZIndexContainer;
            public bool IsHovered;
            public DispatcherTimer ZIndexTimer;
        }

        private static readonly Dictionary<FrameworkElement, State> States =
            new Dictionary<FrameworkElement, State>();

        public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
            "Enabled", typeof(bool), typeof(HoverMotion), new PropertyMetadata(false, OnEnabledChanged));

        public static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
            "Scale", typeof(double), typeof(HoverMotion), new PropertyMetadata(1.04));

        public static readonly DependencyProperty LiftProperty = DependencyProperty.RegisterAttached(
            "Lift", typeof(double), typeof(HoverMotion), new PropertyMetadata(-4d));

        public static readonly DependencyProperty DurationProperty = DependencyProperty.RegisterAttached(
            "Duration", typeof(int), typeof(HoverMotion), new PropertyMetadata(240));

        public static readonly DependencyProperty ShadowOpacityProperty = DependencyProperty.RegisterAttached(
            "ShadowOpacity", typeof(double), typeof(HoverMotion), new PropertyMetadata(0.55));

        public static readonly DependencyProperty RevealTargetProperty = DependencyProperty.RegisterAttached(
            "RevealTarget", typeof(UIElement), typeof(HoverMotion), new PropertyMetadata(null));

        public static readonly DependencyProperty RevealOpacityProperty = DependencyProperty.RegisterAttached(
            "RevealOpacity", typeof(double), typeof(HoverMotion), new PropertyMetadata(1d));

        /// <summary>
        /// A second layer that fades and slides while the element is hovered.
        /// Used by the rail to reveal a one-line description without changing
        /// any row height, so the items below never reflow.
        /// </summary>
        public static readonly DependencyProperty SecondaryRevealTargetProperty = DependencyProperty.RegisterAttached(
            "SecondaryRevealTarget", typeof(UIElement), typeof(HoverMotion), new PropertyMetadata(null));

        public static readonly DependencyProperty SecondaryRevealOpacityProperty = DependencyProperty.RegisterAttached(
            "SecondaryRevealOpacity", typeof(double), typeof(HoverMotion), new PropertyMetadata(1d));

        public static readonly DependencyProperty SecondaryRevealLiftProperty = DependencyProperty.RegisterAttached(
            "SecondaryRevealLift", typeof(double), typeof(HoverMotion), new PropertyMetadata(4d));

        /// <summary>
        /// Shape of the ease-out curve. 3 is the original cubic feel; larger
        /// values settle later, which reads as heavier and more premium.
        /// </summary>
        public static readonly DependencyProperty EasePowerProperty = DependencyProperty.RegisterAttached(
            "EasePower", typeof(double), typeof(HoverMotion), new PropertyMetadata(3d));

        public static readonly DependencyProperty PressScaleProperty = DependencyProperty.RegisterAttached(
            "PressScale", typeof(double), typeof(HoverMotion), new PropertyMetadata(0.985));

        public static readonly DependencyProperty ZoomTargetProperty = DependencyProperty.RegisterAttached(
            "ZoomTarget", typeof(ScaleTransform), typeof(HoverMotion), new PropertyMetadata(null));

        public static readonly DependencyProperty ZoomScaleProperty = DependencyProperty.RegisterAttached(
            "ZoomScale", typeof(double), typeof(HoverMotion), new PropertyMetadata(1.07));

        public static bool GetEnabled(DependencyObject element) { return (bool)element.GetValue(EnabledProperty); }
        public static void SetEnabled(DependencyObject element, bool value) { element.SetValue(EnabledProperty, value); }
        public static double GetScale(DependencyObject element) { return (double)element.GetValue(ScaleProperty); }
        public static void SetScale(DependencyObject element, double value) { element.SetValue(ScaleProperty, value); }
        public static double GetLift(DependencyObject element) { return (double)element.GetValue(LiftProperty); }
        public static void SetLift(DependencyObject element, double value) { element.SetValue(LiftProperty, value); }
        public static int GetDuration(DependencyObject element) { return (int)element.GetValue(DurationProperty); }
        public static void SetDuration(DependencyObject element, int value) { element.SetValue(DurationProperty, value); }
        public static double GetShadowOpacity(DependencyObject element) { return (double)element.GetValue(ShadowOpacityProperty); }
        public static void SetShadowOpacity(DependencyObject element, double value) { element.SetValue(ShadowOpacityProperty, value); }
        public static UIElement GetRevealTarget(DependencyObject element) { return (UIElement)element.GetValue(RevealTargetProperty); }
        public static void SetRevealTarget(DependencyObject element, UIElement value) { element.SetValue(RevealTargetProperty, value); }
        public static double GetRevealOpacity(DependencyObject element) { return (double)element.GetValue(RevealOpacityProperty); }
        public static void SetRevealOpacity(DependencyObject element, double value) { element.SetValue(RevealOpacityProperty, value); }
        public static UIElement GetSecondaryRevealTarget(DependencyObject element) { return (UIElement)element.GetValue(SecondaryRevealTargetProperty); }
        public static void SetSecondaryRevealTarget(DependencyObject element, UIElement value) { element.SetValue(SecondaryRevealTargetProperty, value); }
        public static double GetSecondaryRevealOpacity(DependencyObject element) { return (double)element.GetValue(SecondaryRevealOpacityProperty); }
        public static void SetSecondaryRevealOpacity(DependencyObject element, double value) { element.SetValue(SecondaryRevealOpacityProperty, value); }
        public static double GetSecondaryRevealLift(DependencyObject element) { return (double)element.GetValue(SecondaryRevealLiftProperty); }
        public static void SetSecondaryRevealLift(DependencyObject element, double value) { element.SetValue(SecondaryRevealLiftProperty, value); }
        public static double GetEasePower(DependencyObject element) { return (double)element.GetValue(EasePowerProperty); }
        public static void SetEasePower(DependencyObject element, double value) { element.SetValue(EasePowerProperty, value); }
        public static double GetPressScale(DependencyObject element) { return (double)element.GetValue(PressScaleProperty); }
        public static void SetPressScale(DependencyObject element, double value) { element.SetValue(PressScaleProperty, value); }
        public static ScaleTransform GetZoomTarget(DependencyObject element) { return (ScaleTransform)element.GetValue(ZoomTargetProperty); }
        public static void SetZoomTarget(DependencyObject element, ScaleTransform value) { element.SetValue(ZoomTargetProperty, value); }
        public static double GetZoomScale(DependencyObject element) { return (double)element.GetValue(ZoomScaleProperty); }
        public static void SetZoomScale(DependencyObject element, double value) { element.SetValue(ZoomScaleProperty, value); }

        /// <summary>
        /// Windows' accessibility "Animation effects" switch is the reduced-motion
        /// signal. Respect it for every hover, entrance and carousel animation.
        /// </summary>
        public static bool AnimationsEnabled
        {
            get { return SystemParameters.ClientAreaAnimation; }
        }

        private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var element = d as FrameworkElement;
            if (element == null)
            {
                return;
            }

            Detach(element);
            if ((bool)e.NewValue)
            {
                Attach(element);
            }
        }

        private static void Attach(FrameworkElement element)
        {
            var state = new State();
            EnsureTransform(element, state);
            States[element] = state;
            element.Loaded += OnLoaded;
            element.Unloaded += OnUnloaded;
            element.MouseEnter += OnMouseEnter;
            element.MouseLeave += OnMouseLeave;
            element.PreviewMouseLeftButtonDown += OnMouseDown;
            element.PreviewMouseLeftButtonUp += OnMouseUp;
            if (element.IsLoaded)
            {
                CaptureShadow(element, state);
            }
        }

        private static void Detach(FrameworkElement element)
        {
            element.Loaded -= OnLoaded;
            element.Unloaded -= OnUnloaded;
            element.MouseEnter -= OnMouseEnter;
            element.MouseLeave -= OnMouseLeave;
            element.PreviewMouseLeftButtonDown -= OnMouseDown;
            element.PreviewMouseLeftButtonUp -= OnMouseUp;
            State state;
            if (States.TryGetValue(element, out state))
            {
                if (state.ZIndexTimer != null)
                {
                    state.ZIndexTimer.Stop();
                }

                ResetVisuals(element, state);
                RestoreZIndex(element, state);
            }

            States.Remove(element);
        }

        private static void EnsureTransform(FrameworkElement element, State state)
        {
            var shared = MotionTransformCache.Get(element);
            state.Scale = shared.Scale;
            state.Translate = shared.Translate;
        }

        private static void OnLoaded(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            if (element == null)
            {
                return;
            }

            State state;
            if (!States.TryGetValue(element, out state))
            {
                // Recycled elements (virtualized lists, page swaps) unload and
                // load again; rebuild the state instead of trusting a stale
                // one, and drop any hover pose left over from the last use so
                // a reused tile never appears stuck scaled up.
                state = new State();
                EnsureTransform(element, state);
                States[element] = state;
            }

            CaptureShadow(element, state);
            ResetVisuals(element, state);
        }

        private static void ResetVisuals(FrameworkElement element, State state)
        {
            state.IsHovered = false;

            if (state.Scale != null)
            {
                state.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                state.Scale.ScaleX = 1;
                state.Scale.ScaleY = 1;
            }

            if (state.Translate != null)
            {
                state.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                state.Translate.Y = 0;
            }

            var zoom = GetZoomTarget(element);
            if (zoom != null)
            {
                zoom.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                zoom.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                zoom.ScaleX = 1;
                zoom.ScaleY = 1;
            }

            var shadow = GetAnimatableShadow(element);
            if (shadow != null)
            {
                shadow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
                shadow.Opacity = state.BaseShadowOpacity;
            }

            var reveal = GetRevealTarget(element);
            if (reveal != null)
            {
                reveal.BeginAnimation(UIElement.OpacityProperty, null);
                reveal.Opacity = 0;
            }

            var secondary = GetSecondaryRevealTarget(element);
            if (secondary != null)
            {
                var translation = GetTranslation(secondary);
                secondary.BeginAnimation(UIElement.OpacityProperty, null);
                translation.BeginAnimation(TranslateTransform.YProperty, null);
                secondary.Opacity = 0;
                translation.Y = GetSecondaryRevealLift(element);
            }
        }

        private static void CaptureShadow(FrameworkElement element, State state)
        {
            var shadow = GetAnimatableShadow(element);
            state.BaseShadowOpacity = shadow == null ? 0d : shadow.Opacity;
        }

        /// <summary>
        /// Templates can freeze the DropShadowEffect they declare, and a frozen
        /// Freezable cannot be animated. Keep a local, unfrozen clone on the
        /// element before touching its opacity.
        /// </summary>
        private static DropShadowEffect GetAnimatableShadow(FrameworkElement element)
        {
            var shadow = element.Effect as DropShadowEffect;
            if (shadow == null)
            {
                return null;
            }

            if (shadow.IsFrozen)
            {
                var clone = shadow.Clone();
                element.Effect = clone;
                return clone;
            }

            return shadow;
        }

        private static void OnUnloaded(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            State state;
            if (element == null || !States.TryGetValue(element, out state))
            {
                return;
            }

            state.IsHovered = false;
            if (state.ZIndexTimer != null)
            {
                state.ZIndexTimer.Stop();
            }

            ResetVisuals(element, state);
            RestoreZIndex(element, state);

            // The element is leaving the tree (or being recycled). Drop the
            // strong reference so discarded tiles cannot leak; OnLoaded
            // recreates the state if this instance is ever reused.
            States.Remove(element);
        }

        private static void OnMouseEnter(object sender, MouseEventArgs e)
        {
            var element = sender as FrameworkElement;
            State state;
            if (element == null || !States.TryGetValue(element, out state))
            {
                return;
            }

            state.IsHovered = true;
            if (state.ZIndexTimer != null)
            {
                state.ZIndexTimer.Stop();
            }

            LiftAboveNeighbours(element, state);
            Apply(element, state, GetScale(element), GetLift(element), true);
        }

        private static void OnMouseLeave(object sender, MouseEventArgs e)
        {
            var element = sender as FrameworkElement;
            State state;
            if (element == null || !States.TryGetValue(element, out state))
            {
                return;
            }

            state.IsHovered = false;
            Apply(element, state, 1d, 0d, false);
            ScheduleZIndexRestore(element, state);
        }

        private static void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            var element = sender as FrameworkElement;
            State state;
            if (element == null || !States.TryGetValue(element, out state))
            {
                return;
            }

            Apply(element, state, GetScale(element) * GetPressScale(element), GetLift(element), false);
        }

        private static void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            var element = sender as FrameworkElement;
            State state;
            if (element == null || !States.TryGetValue(element, out state))
            {
                return;
            }

            if (state.IsHovered)
            {
                Apply(element, state, GetScale(element), GetLift(element), true);
            }
            else
            {
                Apply(element, state, 1d, 0d, false);
            }
        }

        private static void Apply(FrameworkElement element, State state, double scale, double lift, bool entering)
        {
            var duration = Math.Max(0, GetDuration(element));
            var shadow = GetAnimatableShadow(element);
            var reveal = GetRevealTarget(element);
            var targetShadow = entering ? Math.Max(state.BaseShadowOpacity, GetShadowOpacity(element)) : state.BaseShadowOpacity;
            var targetReveal = entering ? GetRevealOpacity(element) : 0d;
            var zoom = GetZoomTarget(element);
            var targetZoom = entering ? GetZoomScale(element) : 1d;
            var secondary = GetSecondaryRevealTarget(element);
            var targetSecondary = entering ? GetSecondaryRevealOpacity(element) : 0d;
            var secondaryLift = GetSecondaryRevealLift(element);

            // Never let the hover pose reach past the nearest clipping
            // ancestor (scroll viewport, clipped host, page host). A scaled
            // or lifted element sliced flat by that boundary is the classic
            // "cut-off edge" glitch on tiles and buttons at screen edges;
            // clamping the pose to the clip rect keeps the motion but
            // stops at the edge instead of through it.
            ClampToClip(element, ref scale, ref lift);

            if (!AnimationsEnabled)
            {
                state.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                state.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                state.Scale.ScaleX = scale;
                state.Scale.ScaleY = scale;
                state.Translate.Y = lift;
                if (zoom != null)
                {
                    zoom.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    zoom.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    zoom.ScaleX = targetZoom;
                    zoom.ScaleY = targetZoom;
                }

                if (shadow != null)
                {
                    shadow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
                    shadow.Opacity = targetShadow;
                }

                if (reveal != null)
                {
                    reveal.BeginAnimation(UIElement.OpacityProperty, null);
                    reveal.Opacity = targetReveal;
                }

                if (secondary != null)
                {
                    var translation = GetTranslation(secondary);
                    secondary.BeginAnimation(UIElement.OpacityProperty, null);
                    translation.BeginAnimation(TranslateTransform.YProperty, null);
                    secondary.Opacity = targetSecondary;
                    translation.Y = entering ? 0d : secondaryLift;
                }

                return;
            }

            var ms = entering ? duration : (int)(duration * 0.82);
            IEasingFunction ease = new PowerEase
            {
                Power = Math.Max(0.1, GetEasePower(element)),
                EasingMode = entering ? EasingMode.EaseOut : EasingMode.EaseInOut
            };
            var time = TimeSpan.FromMilliseconds(Math.Max(1, ms));

            var scaleX = new DoubleAnimation(scale, time) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
            var scaleY = new DoubleAnimation(scale, time) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
            var translateY = new DoubleAnimation(lift, time) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
            state.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX, HandoffBehavior.SnapshotAndReplace);
            state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY, HandoffBehavior.SnapshotAndReplace);
            state.Translate.BeginAnimation(TranslateTransform.YProperty, translateY, HandoffBehavior.SnapshotAndReplace);

            if (zoom != null)
            {
                zoom.BeginAnimation(
                    ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(targetZoom, time) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd },
                    HandoffBehavior.SnapshotAndReplace);
                zoom.BeginAnimation(
                    ScaleTransform.ScaleYProperty,
                    new DoubleAnimation(targetZoom, time) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd },
                    HandoffBehavior.SnapshotAndReplace);
            }

            if (shadow != null)
            {
                shadow.BeginAnimation(
                    DropShadowEffect.OpacityProperty,
                    new DoubleAnimation(targetShadow, time) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd },
                    HandoffBehavior.SnapshotAndReplace);
            }

            if (reveal != null)
            {
                reveal.BeginAnimation(
                    UIElement.OpacityProperty,
                    new DoubleAnimation(targetReveal, time) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd },
                    HandoffBehavior.SnapshotAndReplace);
            }

            if (secondary != null)
            {
                var translation = GetTranslation(secondary);
                translation.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(entering ? 0d : secondaryLift, time)
                    {
                        EasingFunction = ease,
                        FillBehavior = FillBehavior.HoldEnd
                    },
                    HandoffBehavior.SnapshotAndReplace);
                secondary.BeginAnimation(
                    UIElement.OpacityProperty,
                    new DoubleAnimation(targetSecondary, time) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd },
                    HandoffBehavior.SnapshotAndReplace);
            }
        }

        /// <summary>
        /// Shrinks the requested hover scale/lift so the transformed layout
        /// slot stays inside the nearest ancestor that would clip it: a
        /// ScrollViewer viewport, any ClipToBounds host, or the page host.
        /// Elements in the middle of the page are unaffected; only poses
        /// that would be sliced at an edge change.
        /// </summary>
        private static void ClampToClip(FrameworkElement element, ref double scale, ref double lift)
        {
            if (scale <= 1d && lift == 0d)
            {
                return;
            }

            var clipAncestor = FindClipAncestor(element);
            if (clipAncestor == null)
            {
                return;
            }

            try
            {
                var transform = element.TransformToAncestor(clipAncestor);
                var bounds = transform.TransformBounds(
                    new Rect(0, 0, element.RenderSize.Width, element.RenderSize.Height));

                // RenderSize excludes margin; the full layout slot is what
                // must remain inside the clip.
                bounds = new Rect(
                    bounds.Left - element.Margin.Left,
                    bounds.Top - element.Margin.Top,
                    bounds.Width + element.Margin.Left + element.Margin.Right,
                    bounds.Height + element.Margin.Top + element.Margin.Bottom);

                // The clip is the ancestor's full bounds: for a ScrollViewer
                // that is the viewport (padding is part of the scrollable
                // surface an overflowing pose may paint into), for a
                // ClipToBounds host it is the host itself.
                var clip = new Rect(0, 0, clipAncestor.RenderSize.Width, clipAncestor.RenderSize.Height);

                if (bounds.Width <= 0 || bounds.Height <= 0 || clip.Width <= 0 || clip.Height <= 0)
                {
                    return;
                }

                var originX = bounds.Left + (bounds.Width * element.RenderTransformOrigin.X);
                var originY = bounds.Top + (bounds.Height * element.RenderTransformOrigin.Y);
                var allowed = double.MaxValue;
                if (originX > bounds.Left)
                {
                    allowed = Math.Min(allowed, (originX - clip.Left) / (originX - bounds.Left));
                }

                if (bounds.Right > originX)
                {
                    allowed = Math.Min(allowed, (clip.Right - originX) / (bounds.Right - originX));
                }

                // Scale and lift combine: the scaled top edge lands at
                // originY - (originY - bounds.Top) * scale + lift, so the
                // lift must be spent from the same budget as the scale or
                // the pair can still overshoot the clip by the lift amount.
                if (originY > bounds.Top)
                {
                    allowed = Math.Min(allowed, (originY + Math.Min(0d, lift) - clip.Top) / (originY - bounds.Top));
                }

                if (bounds.Bottom > originY)
                {
                    allowed = Math.Min(allowed, (clip.Bottom - originY - Math.Max(0d, lift)) / (bounds.Bottom - originY));
                }

                if (allowed < scale)
                {
                    scale = Math.Max(1d, allowed);
                }

                // Only clamp lift when the element starts fully inside the
                // clip on that side. An element already partially scrolled
                // out of view is clipped by the scroll position itself;
                // forcing it back inside would teleport it on hover.
                if (lift < 0 && bounds.Top >= clip.Top)
                {
                    lift = Math.Max(lift, clip.Top - bounds.Top);
                }
                else if (lift > 0 && bounds.Bottom <= clip.Bottom)
                {
                    lift = Math.Min(lift, clip.Bottom - bounds.Bottom);
                }
            }
            catch (Exception)
            {
                // The visual tree is in flux (unload/recycle); fall back to
                // the unclamped pose rather than failing the hover.
            }
        }

        private static FrameworkElement FindClipAncestor(FrameworkElement element)
        {
            var parent = VisualTreeHelper.GetParent(element);
            while (parent != null)
            {
                var ancestor = parent as FrameworkElement;
                if (ancestor is ScrollViewer || (ancestor != null && ancestor.ClipToBounds))
                {
                    return ancestor;
                }

                // Fall back to the window frame itself so chrome outside
                // any clipped host (title bar buttons, fullscreen top bar)
                // also stops at the glass instead of slicing through it.
                if (parent is Window)
                {
                    return ancestor;
                }

                parent = VisualTreeHelper.GetParent(parent);
            }

            return null;
        }

        /// <summary>
        /// Returns (and if needed creates) the element's translate transform so
        /// a reveal can slide without touching layout.
        /// </summary>
        private static TranslateTransform GetTranslation(UIElement element)
        {
            var translate = element.RenderTransform as TranslateTransform;
            if (translate != null)
            {
                return translate;
            }

            var group = element.RenderTransform as TransformGroup;
            if (group != null)
            {
                foreach (var child in group.Children)
                {
                    translate = child as TranslateTransform;
                    if (translate != null)
                    {
                        return translate;
                    }
                }

                translate = new TranslateTransform();
                group.Children.Add(translate);
                return translate;
            }

            translate = new TranslateTransform();
            element.RenderTransform = translate;
            return translate;
        }

        private static void LiftAboveNeighbours(FrameworkElement element, State state)
        {
            var container = FindContainer(element);
            if (container == null)
            {
                return;
            }

            if (!state.ZIndexStored)
            {
                state.BaseZIndex = Panel.GetZIndex(container);
                state.ZIndexStored = true;
            }

            state.ZIndexContainer = container;
            Panel.SetZIndex(container, state.BaseZIndex + 40);
        }

        /// <summary>
        /// The card must stay above its neighbours while it shrinks back, not
        /// drop behind them the moment the pointer leaves. Hold the raised
        /// z-order until the leave animation has finished, and cancel the
        /// restore if the pointer comes straight back.
        /// </summary>
        private static void ScheduleZIndexRestore(FrameworkElement element, State state)
        {
            if (!AnimationsEnabled)
            {
                RestoreZIndex(element, state);
                return;
            }

            if (state.ZIndexTimer == null)
            {
                state.ZIndexTimer = new DispatcherTimer(DispatcherPriority.Background);
                state.ZIndexTimer.Tick += delegate
                {
                    state.ZIndexTimer.Stop();
                    if (!state.IsHovered)
                    {
                        RestoreZIndex(element, state);
                    }
                };
            }

            state.ZIndexTimer.Stop();
            var delay = (int)(Math.Max(0, GetDuration(element)) * 0.82) + 80;
            state.ZIndexTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delay));
            state.ZIndexTimer.Start();
        }

        private static void RestoreZIndex(FrameworkElement element, State state)
        {
            if (!state.ZIndexStored)
            {
                return;
            }

            var container = state.ZIndexContainer ?? FindContainer(element);
            if (container != null)
            {
                Panel.SetZIndex(container, state.BaseZIndex);
            }

            state.ZIndexContainer = null;
            state.ZIndexStored = false;
        }

        private static UIElement FindContainer(FrameworkElement element)
        {
            var parent = VisualTreeHelper.GetParent(element);
            while (parent != null)
            {
                if (parent is ContentPresenter)
                {
                    return parent as UIElement;
                }

                if (parent is Panel)
                {
                    return null;
                }

                parent = VisualTreeHelper.GetParent(parent);
            }

            return null;
        }
    }

    internal sealed class SharedMotionTransform
    {
        public TransformGroup Group;
        public ScaleTransform Scale;
        public TranslateTransform Translate;
    }

    /// <summary>
    /// One shared scale+translate slot per element for every motion
    /// behaviour. Hover, entrance and future behaviours used to each assume
    /// "child 0 is the scale, child 1 is the translate" of whatever
    /// TransformGroup happened to be there, which crashed on single-child
    /// groups and silently animated the wrong transform when another
    /// behaviour owned a slot. The cache looks transforms up by type,
    /// wraps (never discards) an existing RenderTransform, and is keyed
    /// weakly so recycled elements do not leak.
    /// </summary>
    internal static class MotionTransformCache
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, SharedMotionTransform> Cache =
            new System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, SharedMotionTransform>();

        public static SharedMotionTransform Get(FrameworkElement element)
        {
            SharedMotionTransform shared;
            if (Cache.TryGetValue(element, out shared)
                && ReferenceEquals(element.RenderTransform, shared.Group)
                && shared.Group.Children.Contains(shared.Scale)
                && shared.Group.Children.Contains(shared.Translate))
            {
                return shared;
            }

            shared = Create(element);
            Cache.Remove(element);
            Cache.Add(element, shared);
            return shared;
        }

        private static SharedMotionTransform Create(FrameworkElement element)
        {
            var group = element.RenderTransform as TransformGroup;
            ScaleTransform scale = null;
            TranslateTransform translate = null;

            if (group == null)
            {
                group = new TransformGroup();
                var existing = element.RenderTransform;
                scale = existing as ScaleTransform;
                translate = existing as TranslateTransform;

                if (scale == null)
                {
                    scale = new ScaleTransform(1, 1);
                }

                if (translate == null)
                {
                    translate = new TranslateTransform(0, 0);
                }

                if (existing != null && !ReferenceEquals(existing, scale) && !ReferenceEquals(existing, translate))
                {
                    group.Children.Add(existing);
                }

                group.Children.Add(scale);
                group.Children.Add(translate);
                element.RenderTransform = group;
            }
            else
            {
                foreach (var child in group.Children)
                {
                    if (scale == null)
                    {
                        scale = child as ScaleTransform;
                    }

                    if (translate == null)
                    {
                        translate = child as TranslateTransform;
                    }
                }

                if (scale == null)
                {
                    scale = new ScaleTransform(1, 1);
                    group.Children.Insert(0, scale);
                }

                if (translate == null)
                {
                    translate = new TranslateTransform(0, 0);
                    group.Children.Add(translate);
                }
            }

            if (element.RenderTransformOrigin.X == 0 && element.RenderTransformOrigin.Y == 0)
            {
                element.RenderTransformOrigin = new Point(0.5, 0.5);
            }

            return new SharedMotionTransform
            {
                Group = group,
                Scale = scale,
                Translate = translate
            };
        }
    }
}
