using System.Windows;
using System.Windows.Media;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Clips a framework element to a rounded rectangle. WPF's Border.CornerRadius
    /// rounds the border itself but does not clip child content, which lets cover
    /// art and gradient overlays bleed past the corners. This keeps those layers
    /// inside the same rounded silhouette.
    /// </summary>
    public static class RoundedClip
    {
        public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
            "Radius",
            typeof(double),
            typeof(RoundedClip),
            new PropertyMetadata(0d, OnRadiusChanged));

        public static double GetRadius(DependencyObject element)
        {
            return (double)element.GetValue(RadiusProperty);
        }

        public static void SetRadius(DependencyObject element, double value)
        {
            element.SetValue(RadiusProperty, value);
        }

        private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is FrameworkElement element))
            {
                return;
            }

            element.SizeChanged -= OnSizeChanged;

            if ((double)e.NewValue > 0)
            {
                element.SizeChanged += OnSizeChanged;
                UpdateClip(element);
            }
            else
            {
                element.Clip = null;
            }
        }

        private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is FrameworkElement element)
            {
                UpdateClip(element);
            }
        }

        private static void UpdateClip(FrameworkElement element)
        {
            var radius = GetRadius(element);
            if (radius <= 0 || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            {
                element.Clip = null;
                return;
            }

            element.Clip = new RectangleGeometry(
                new Rect(0, 0, element.ActualWidth, element.ActualHeight),
                radius,
                radius);
        }
    }
}
