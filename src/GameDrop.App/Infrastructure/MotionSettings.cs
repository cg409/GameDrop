using System;
using System.ComponentModel;
using System.Windows;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Binding source for XAML storyboard triggers. WPF cannot query
    /// <see cref="SystemParameters.ClientAreaAnimation"/> directly from a
    /// trigger, so this singleton mirrors the Windows "Animation effects"
    /// setting and raises PropertyChanged when it flips. Code-driven motion
    /// keeps using <see cref="HoverMotion.AnimationsEnabled"/> directly.
    /// </summary>
    public sealed class MotionSettings : INotifyPropertyChanged
    {
        public static MotionSettings Current { get; } = new MotionSettings();

        private MotionSettings()
        {
            SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        }

        public bool AnimationsEnabled
        {
            get { return HoverMotion.AnimationsEnabled; }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnSystemParametersChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || string.Equals(e.PropertyName, "ClientAreaAnimation", StringComparison.Ordinal))
            {
                var handler = PropertyChanged;
                if (handler != null)
                {
                    handler(this, new PropertyChangedEventArgs("AnimationsEnabled"));
                }
            }
        }
    }
}
