using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Fades and rises a panel when its <em>own</em> Visibility flips to
    /// Visible. Watching the element's own property (rather than
    /// IsVisible) means ancestor changes such as tab switches do not
    /// replay it, while bound banners, empty states and notices animate
    /// in instead of snapping. Exit stays instant because a bound
    /// Collapsed cannot be deferred safely; the enter is where the eye
    /// lands. Reduced-motion users get the instant show.
    /// </summary>
    public static class RevealMotion
    {
        private sealed class State
        {
            public EventHandler VisibilityHandler;
            public int Generation;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, State> States =
            new System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, State>();

        public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
            "Enabled", typeof(bool), typeof(RevealMotion), new PropertyMetadata(false, OnEnabledChanged));

        public static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached(
            "Offset", typeof(double), typeof(RevealMotion), new PropertyMetadata(10d));

        public static readonly DependencyProperty DurationProperty = DependencyProperty.RegisterAttached(
            "Duration", typeof(int), typeof(RevealMotion), new PropertyMetadata(240));

        public static readonly DependencyProperty DelayProperty = DependencyProperty.RegisterAttached(
            "Delay", typeof(int), typeof(RevealMotion), new PropertyMetadata(0));

        public static bool GetEnabled(DependencyObject element) { return (bool)element.GetValue(EnabledProperty); }
        public static void SetEnabled(DependencyObject element, bool value) { element.SetValue(EnabledProperty, value); }
        public static double GetOffset(DependencyObject element) { return (double)element.GetValue(OffsetProperty); }
        public static void SetOffset(DependencyObject element, double value) { element.SetValue(OffsetProperty, value); }
        public static int GetDuration(DependencyObject element) { return (int)element.GetValue(DurationProperty); }
        public static void SetDuration(DependencyObject element, int value) { element.SetValue(DurationProperty, value); }
        public static int GetDelay(DependencyObject element) { return (int)element.GetValue(DelayProperty); }
        public static void SetDelay(DependencyObject element, int value) { element.SetValue(DelayProperty, value); }

        private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var element = d as FrameworkElement;
            if (element == null)
            {
                return;
            }

            State state;
            if (!States.TryGetValue(element, out state))
            {
                state = new State();
                States.Add(element, state);
            }

            if ((bool)e.NewValue)
            {
                if (state.VisibilityHandler == null)
                {
                    var target = element;
                    state.VisibilityHandler = (sender, args) =>
                    {
                        if (target.Visibility == Visibility.Visible)
                        {
                            Play(target);
                        }
                    };
                    DependencyPropertyDescriptor
                        .FromProperty(UIElement.VisibilityProperty, typeof(FrameworkElement))
                        .AddValueChanged(element, state.VisibilityHandler);
                }
            }
            else
            {
                if (state.VisibilityHandler != null)
                {
                    DependencyPropertyDescriptor
                        .FromProperty(UIElement.VisibilityProperty, typeof(FrameworkElement))
                        .RemoveValueChanged(element, state.VisibilityHandler);
                    state.VisibilityHandler = null;
                }

                state.Generation++;
                Reset(element);
            }
        }

        private static void Play(FrameworkElement element)
        {
            State state;
            if (!States.TryGetValue(element, out state))
            {
                return;
            }

            var generation = ++state.Generation;

            if (!HoverMotion.AnimationsEnabled)
            {
                Reset(element);
                return;
            }

            var translate = MotionTransformCache.Get(element).Translate;
            var offset = GetOffset(element);
            var duration = Math.Max(1, GetDuration(element));
            var delay = Math.Max(0, GetDelay(element));
            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };

            translate.Y = offset;
            element.Opacity = 0;

            var slide = new DoubleAnimation(offset, 0, TimeSpan.FromMilliseconds(duration))
            {
                BeginTime = TimeSpan.FromMilliseconds(delay),
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            slide.Completed += (sender, args) =>
            {
                State current;
                if (States.TryGetValue(element, out current) && current.Generation == generation)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0;
                }
            };
            translate.BeginAnimation(
                TranslateTransform.YProperty,
                slide,
                HandoffBehavior.SnapshotAndReplace);

            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(Math.Max(1, (int)(duration * 0.85))))
            {
                BeginTime = TimeSpan.FromMilliseconds(delay),
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            fade.Completed += (sender, args) =>
            {
                State current;
                if (States.TryGetValue(element, out current) && current.Generation == generation)
                {
                    element.BeginAnimation(UIElement.OpacityProperty, null);
                    element.Opacity = 1;
                }
            };
            element.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        }

        private static void Reset(FrameworkElement element)
        {
            var translate = MotionTransformCache.Get(element).Translate;
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
        }
    }
}
