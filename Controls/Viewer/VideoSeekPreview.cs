using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Gallery.Controls.Viewer;

/// <summary>进度轨道悬停时间，仅提示，不改变播放位置；两处播放栏共用。</summary>
internal static class VideoSeekPreview
{
    internal static void Attach(Slider slider, VideoViewer video)
    {
        var label = new TextBlock();
        var bubble = new Border
        {
            Child = label, Padding = new Thickness(10, 6, 10, 6),
            Background = (Brush)Application.Current.Resources["ToolTipBackground"],
            BorderBrush = (Brush)Application.Current.Resources["ToolTipBorderBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["OverlayCornerRadius"],
            IsHitTestVisible = false,
        };
        label.Foreground = (Brush)Application.Current.Resources["ToolTipForeground"];
        var tip = new Popup { Child = bubble, IsHitTestVisible = false, IsLightDismissEnabled = false };
        void Update(double x, bool pressed)
        {
            if (video.Duration <= TimeSpan.Zero || pressed)
            {
                tip.IsOpen = false;
                return;
            }
            // Slider 的有效取值范围位于滑块中心的两个端点之间。
            var thumb = FindThumb(slider);
            double inset = (thumb?.ActualWidth ?? 0) / 2;
            double width = slider.ActualWidth - slider.Padding.Left - slider.Padding.Right - inset * 2;
            if (width <= 0) return;
            double fraction = Math.Clamp((x - slider.Padding.Left - inset) / width, 0, 1);
            label.Text = VideoTimeConverter.Format(TimeSpan.FromSeconds(video.Duration.TotalSeconds * fraction));
            bubble.RequestedTheme = slider.ActualTheme;
            bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var origin = slider.TransformToVisual(slider.XamlRoot.Content).TransformPoint(new Point(x, 0));
            tip.XamlRoot = slider.XamlRoot;
            tip.HorizontalOffset = Math.Clamp(origin.X - bubble.DesiredSize.Width / 2, 0,
                Math.Max(0, slider.XamlRoot.Size.Width - bubble.DesiredSize.Width));
            tip.VerticalOffset = Math.Max(0, origin.Y - bubble.DesiredSize.Height - 8);
            tip.IsOpen = true;
        }
        slider.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            var point = e.GetCurrentPoint(slider);
            Update(point.Position.X, point.Properties.IsLeftButtonPressed);
        }), true);
        video.SourceChanging += () => tip.IsOpen = false;
        slider.PointerExited += (_, _) => tip.IsOpen = false;
        slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => tip.IsOpen = false), true);
        slider.Unloaded += (_, _) => tip.IsOpen = false;
    }

    private static Thumb? FindThumb(DependencyObject node)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is Thumb thumb && thumb.ActualWidth > 0) return thumb;
            if (FindThumb(child) is { } found) return found;
        }
        return null;
    }
}
