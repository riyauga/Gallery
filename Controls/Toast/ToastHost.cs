using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Gallery.Controls;

public enum ToastKind { Info, Success, Pending }

/// <summary>
/// 通知浮层，照搬 galleryold <c>app/ui/toast.py</c>：
/// 宽 348、高度随内容、寿命 5000ms、右下堆叠间距 10、屏幕/窗口边距 18、最多 4 条（新的在最下），
/// 左缘 4px 色带：成功 #3f9d63 / 需处理 #d08a2c / 中性用强调灰；
/// 圆角 12，深 #2b2b2b/边 #4a4a4a，浅 #ffffff/边 #dedede；标题 15px w500，副文 13px muted。
/// </summary>
public sealed class ToastHost : StackPanel
{
    private const int MaxVisible = 4;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMilliseconds(5000);

    public ToastHost()
    {
        Orientation = Orientation.Vertical;
        Spacing = 10;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 18, 18);

    }

    public void Show(string message, ToastKind kind = ToastKind.Info, string? detail = null)
    {
        var card = BuildCard(message, kind, detail);
        card.IsHitTestVisible = false;
        Children.Add(card);
        while (Children.Count > MaxVisible)
            Children.RemoveAt(0);

        var timer = new DispatcherTimer { Interval = Lifetime };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (Children.Contains(card)) Children.Remove(card);
        };
        timer.Start();
    }

    public void ShowModelSettings(Action open)
    {
        var card = BuildCard("尚未配置识别模型，前往 ", ToastKind.Pending, null);
        var grid = (Grid)card.Child;
        var title = (TextBlock)((ContentPresenter)grid.Children[1]).Content;
        var link = new Microsoft.UI.Xaml.Documents.Hyperlink();
        link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "设置" });
        title.Inlines.Add(link);
        var scale = new ScaleTransform();
        var line = new Border { Height = 3, VerticalAlignment = VerticalAlignment.Bottom,
            Background = new SolidColorBrush(ColorFrom("#d08a2c")), RenderTransform = scale, Margin = new Thickness(8,0,8,0) };
        Grid.SetColumn(line, 1);
        grid.Children.Add(line);
        var animation = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 1, To = 0, Duration = TimeSpan.FromSeconds(2) };
        var clock = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, scale);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, "ScaleX");
        clock.Children.Add(animation);
        clock.Completed += (_, _) => Children.Remove(card);
        link.Click += (_, _) => { clock.Stop(); Children.Remove(card); open(); };
        Children.Add(card);
        if (Children.Count > MaxVisible) Children.RemoveAt(0);
        clock.Begin();
    }

    private static Border BuildCard(string message, ToastKind kind, string? detail)
    {
        bool dark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var band = kind switch
        {
            ToastKind.Success => ColorFrom("#3f9d63"),
            ToastKind.Pending => ColorFrom("#d08a2c"),
            _ => ColorFrom(dark ? "#5a5a5a" : "#9a9a9a"),
        };
        var bg = dark ? ColorFrom("#2b2b2b") : ColorFrom("#ffffff");
        var border = dark ? ColorFrom("#4a4a4a") : ColorFrom("#dedede");

        var title = new TextBlock
        {
            Text = message,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = new SolidColorBrush(dark ? ColorFrom("#f3f3f3") : ColorFrom("#1a1a1a")),
        };

        object content = detail is null ? title : new StackPanel
        {
            Spacing = 2,
            Children =
            {
                title,
                new TextBlock
                {
                    Text = detail,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Opacity = 0.65,
                    Foreground = new SolidColorBrush(dark ? ColorFrom("#c9c9c9") : ColorFrom("#555555")),
                },
            }
        };

        return new Border
        {
            Width = 348,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1),
            Child = new Grid
            {
                ColumnSpacing = 0,
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = new GridLength(4) },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                },
                Children =
                {
                    BuildBand(band),
                    BuildBody(content),
                }
            },
        };
    }

    private static Microsoft.UI.Xaml.Shapes.Rectangle BuildBand(Windows.UI.Color color)
        => new() { Fill = new SolidColorBrush(color), RadiusX = 2, RadiusY = 2 };

    private static ContentPresenter BuildBody(object content)
    {
        var presenter = new ContentPresenter
        {
            Margin = new Thickness(12, 10, 12, 10),
            VerticalAlignment = VerticalAlignment.Center,
            Content = content,
        };
        Grid.SetColumn(presenter, 1);
        return presenter;
    }

    private static Windows.UI.Color ColorFrom(string hex)
        => Tags.TagColors.FromHex(hex);
}
