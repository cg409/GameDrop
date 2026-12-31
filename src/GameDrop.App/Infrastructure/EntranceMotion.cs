using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Plays a short fade-and-rise the first time a section is loaded. Used for
    /// page entrance and for the stacked rows on Home and the library. It leaves
    /// the element untouched when Windows asks for reduced motion.
    /// </summary>
    public static class EntranceMotion
    {
        // Weak keys: a plain HashSet kept every animated element (tiles,
        // rows, cards) alive for the life of the process. The weak table
        // still remembers "already played" for as long as the element
        // lives, without pinning discarded elements in memory.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, object> Played =
            new System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, object>();

        private static bool HasPlayed(FrameworkElement element)
        {
            object marker;
            return Played.TryGetValue(element, out marker);
        }

        private static void MarkPlayed(FrameworkElement element)
        {
            if (!HasPlayed(element))
            {
                Played.Add(element, new object());
            }
        }

        public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
            "Enabled", typeof(bool), typeof(EntranceMotion), new PropertyMetadata(false, OnEnabledChanged));

        public static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached(
            "Offset", typeof(double), typeof(EntranceMotion), new PropertyMetadata(16d));

        public static readonly DependencyProperty DurationProperty = DependencyProperty.RegisterAttached(
            "Duration", typeof(int), typeof(EntranceMotion), new PropertyMetadata(320));

        public static readonly DependencyProperty DelayProperty = DependencyProperty.RegisterAttached(
            "Delay", typeof(int), typeof(EntranceMotion), new PropertyMetadata(0));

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

            element.Loaded -= OnLoaded;
            Played.Remove(element);

            if ((bool)e.NewValue)
            {
                element.Loaded += OnLoaded;
                if (element.IsLoaded)
                {
                    Play(element);
                }
            }
        }

        private static void OnLoaded(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            if (element == null || HasPlayed(element))
            {
                return;
            }

            Play(element);
        }

        private static void Play(FrameworkElement element)
        {
            if (!HoverMotion.AnimationsEnabled || HasPlayed(element))
            {
                return;
            }

            MarkPlayed(element);

            // Shared with HoverMotion: one translate slot per element, found
            // by type instead of by fragile child index.
            var translate = MotionTransformCache.Get(element).Translate;
            var offset = GetOffset(element);
            var duration = Math.Max(1, GetDuration(element));
            var delay = Math.Max(0, GetDelay(element));
            translate.Y = offset;
            element.Opacity = 0;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var slide = new DoubleAnimation(offset, 0, TimeSpan.FromMilliseconds(duration))
            {
                BeginTime = TimeSpan.FromMilliseconds(delay),
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            slide.Completed += (sender, args) =>
            {
                // Settle the local values at the end state before dropping
                // the animation, so clearing the animation later can never
                // snap the element back to its offset start pose.
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            };
            translate.BeginAnimation(
                TranslateTransform.YProperty,
                slide,
                HandoffBehavior.SnapshotAndReplace);

            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(duration))
            {
                BeginTime = TimeSpan.FromMilliseconds(delay),
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            fade.Completed += (sender, args) =>
            {
                element.BeginAnimation(UIElement.OpacityProperty, null);
                element.Opacity = 1;
            };
            element.BeginAnimation(
                UIElement.OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
        }
    }
}
