using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Tweens a determinate ProgressBar's value toward each new bound
    /// value instead of jumping in steps. Download and scan progress
    /// updates arrive in chunks; chasing the target with a short
    /// ease-out makes the indicator glide. Large jumps (resets, first
    /// values) and reduced-motion users are applied instantly. The
    /// binding remains the source of truth: when a tween ends, the
    /// bound value takes over again.
    /// </summary>
    public static class SmoothProgress
    {
        private sealed class State
        {
            public EventHandler ValueHandler;
            public bool Animating;
            public bool Suppress;
            public double LastValue;
            public DoubleAnimation Tween;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProgressBar, State> States =
            new System.Runtime.CompilerServices.ConditionalWeakTable<ProgressBar, State>();

        public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
            "Enabled", typeof(bool), typeof(SmoothProgress), new PropertyMetadata(false, OnEnabledChanged));

        public static readonly DependencyProperty DurationProperty = DependencyProperty.RegisterAttached(
            "Duration", typeof(int), typeof(SmoothProgress), new PropertyMetadata(350));

        public static bool GetEnabled(DependencyObject element) { return (bool)element.GetValue(EnabledProperty); }
        public static void SetEnabled(DependencyObject element, bool value) { element.SetValue(EnabledProperty, value); }
        public static int GetDuration(DependencyObject element) { return (int)element.GetValue(DurationProperty); }
        public static void SetDuration(DependencyObject element, int value) { element.SetValue(DurationProperty, value); }

        private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var bar = d as ProgressBar;
            if (bar == null)
            {
                return;
            }

            State state;
            if (!States.TryGetValue(bar, out state))
            {
                state = new State();
                States.Add(bar, state);
            }

            if ((bool)e.NewValue)
            {
                if (state.ValueHandler == null)
                {
                    var target = bar;
                    state.LastValue = bar.Value;
                    state.ValueHandler = (sender, args) => OnValueChanged(target, state);
                    DependencyPropertyDescriptor
                        .FromProperty(ProgressBar.ValueProperty, typeof(ProgressBar))
                        .AddValueChanged(bar, state.ValueHandler);
                }
            }
            else
            {
                if (state.ValueHandler != null)
                {
                    DependencyPropertyDescriptor
                        .FromProperty(ProgressBar.ValueProperty, typeof(ProgressBar))
                        .RemoveValueChanged(bar, state.ValueHandler);
                    state.ValueHandler = null;
                }

                state.Animating = false;
                state.Tween = null;
                state.LastValue = bar.Value;
                bar.BeginAnimation(ProgressBar.ValueProperty, null);
            }
        }

        private static void OnValueChanged(ProgressBar bar, State state)
        {
            if (bar == null || state.Suppress)
            {
                return;
            }

            var to = bar.Value;
            if (state.Animating)
            {
                // The tween itself (or a binding update under it) is moving the
                // property. The completion handler re-reads the bound value and
                // retargets from there, so the tween always finishes on the latest
                // target instead of freezing at a stale one.
                return;
            }

            var from = state.LastValue;
            state.LastValue = to;
            if (bar.IsIndeterminate || !HoverMotion.AnimationsEnabled)
            {
                return;
            }

            TryStartTween(bar, state, from, to);
        }

        private static void TryStartTween(ProgressBar bar, State state, double from, double to)
        {
            if (double.IsNaN(from) || double.IsNaN(to))
            {
                return;
            }

            var delta = Math.Abs(to - from);
            if (delta < 0.01 || delta > 50 || state.Animating)
            {
                return;
            }

            var tween = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(Math.Max(1, GetDuration(bar))))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                // Stop holding the property when the tween ends so the bound value
                // takes over again. HoldEnd kept the finished clock's final value in
                // front of the binding forever, which froze the bar while the labels
                // kept counting up.
                FillBehavior = FillBehavior.Stop
            };
            state.Animating = true;
            state.Tween = tween;
            state.LastValue = to;
            tween.Completed += (sender, args) => OnTweenCompleted(bar, state, tween, to);
            bar.BeginAnimation(ProgressBar.ValueProperty, tween, HandoffBehavior.SnapshotAndReplace);
        }

        private static void OnTweenCompleted(ProgressBar bar, State state, DoubleAnimation tween, double to)
        {
            if (!ReferenceEquals(state.Tween, tween))
            {
                return;
            }

            state.Tween = null;
            state.Animating = false;
            state.Suppress = true;
            try
            {
                // Detach the finished clock completely; the local/bound value is
                // visible again as soon as the animation is removed.
                bar.BeginAnimation(ProgressBar.ValueProperty, null);
            }
            finally
            {
                state.Suppress = false;
            }

            var bound = bar.Value;
            state.LastValue = bound;
            if (Math.Abs(bound - to) >= 0.01 && !bar.IsIndeterminate && HoverMotion.AnimationsEnabled)
            {
                // Values that arrived while the tween was running are picked up now.
                TryStartTween(bar, state, to, bound);
            }
        }
    }
}
