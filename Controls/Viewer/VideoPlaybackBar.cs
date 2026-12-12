using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Gallery.Controls.Viewer;

/// <summary>
/// 视频传输条：进度与时间在上，播放和音量等操作在下，与详情页布局一致。
/// 只操作传入的播放面，不访问图库。
/// </summary>
public sealed class VideoPlaybackBar : Grid
{
    private readonly Border _chrome;
    private readonly VideoViewer _video;
    private readonly Button _play;
    private readonly Button _next;
    private readonly Button _volumeButton;
    private readonly Slider _volume;
    private bool _syncingVolume;
    private readonly Slider _seek = new() { Minimum = 0, StepFrequency = 0.1, ThumbToolTipValueConverter = new VideoTimeConverter() };
    private readonly TextBlock _current = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _duration = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private bool _syncing, _seeking, _detached;

    public VideoPlaybackBar(VideoViewer video, Action cast, Action next, Action fullscreen)
    {
        _video = video;
        VideoSeekPreview.Attach(_seek, video);
        VerticalAlignment = VerticalAlignment.Bottom;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Margin = new Thickness(12, 0, 12, 10);
        _chrome = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            BorderThickness = new Thickness(1),
        };

        _play = BarButton("\uE769", "播放/暂停（空格）");
        _play.Click += (_, _) => video.TogglePlayPause();

        _next = BarButton("\uE893", "下一个视频（Shift+N）");
        _next.Click += (_, _) => next();
        var settings = BarButton("\uE713", "设置");
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top };
        var aspect = new MenuFlyoutSubItem { Text = "画面比例" };
        foreach (var (text, stretch) in new[] { ("适应窗口", Stretch.Uniform), ("填满窗口", Stretch.UniformToFill) })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "ViewerVideoAspect", IsChecked = video.Stretch == stretch };
            item.Click += (_, _) => video.Stretch = stretch;
            aspect.Items.Add(item);
        }
        menu.Items.Add(aspect);
        var speed = new MenuFlyoutSubItem { Text = "播放速度" };
        foreach (double rate in new[] { 0.5, 0.75, 1, 1.25, 1.5, 2 })
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = rate.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + "×",
                GroupName = "ViewerVideoSpeed", IsChecked = rate == 1,
            };
            item.Click += (_, _) => video.PlaybackRate = rate;
            speed.Items.Add(item);
        }
        menu.Items.Add(speed);
        menu.Items.Add(new MenuFlyoutSeparator());
        var castItem = new MenuFlyoutItem { Text = "投放到设备", Icon = new FontIcon { Glyph = "\uEC15" } };
        castItem.Click += (_, _) => cast();
        menu.Items.Add(castItem);
        settings.Flyout = menu;
        var fullscreenButton = _fullscreenButton = BarButton("\uE740", "全屏（F / 双击画面）");
        fullscreenButton.Click += (_, _) => fullscreen();

        var volumeButton = _volumeButton = BarButton("\uE767", "音量");
        var volume = _volume = new Slider
        {
            Width = 34,
            Height = 220,
            Orientation = Orientation.Vertical,
            Minimum = 0,
            Maximum = 100,
            Value = video.Volume * 100,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        ToolTipService.SetToolTip(volume, "音量");
        volume.ValueChanged += (_, _) =>
        {
            if (_syncingVolume) return;
            video.Volume = volume.Value / 100;
            UpdateVolumeIcon();
        };
        var volumePanel = new StackPanel { Width = 34, Spacing = 8 };
        volumePanel.Children.Add(new TextBlock
        {
            Text = "音量", FontSize = 13, Margin = new Thickness(0, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        volumePanel.Children.Add(volume);
        var volumeFlyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top, Content = volumePanel, FlyoutPresenterStyle = (Style)Application.Current.Resources["VideoVolumeFlyoutPresenterStyle"],
        };
        volumeFlyout.Opened += (_, _) => SyncVolume();
        volumeButton.Flyout = volumeFlyout;

        var grid = new Grid { RowSpacing = 2 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var progress = new Grid { ColumnSpacing = 8, Margin = new Thickness(10, 0, 10, 0) };
        progress.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        progress.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        progress.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _current.TextAlignment = TextAlignment.Left;
        _seek.VerticalAlignment = VerticalAlignment.Center;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_seek, "播放进度");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(volume, "音量");
        Grid.SetColumn(_seek, 1);
        Grid.SetColumn(_duration, 2);
        progress.Children.Add(_current);
        progress.Children.Add(_seek);
        progress.Children.Add(_duration);
        grid.Children.Add(progress);

        var actions = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        var leftActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Spacing = 2 };
        leftActions.Children.Add(_play);
        leftActions.Children.Add(_next);
        actions.Children.Add(leftActions);
        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 2,
        };
        rightActions.Children.Add(volumeButton);
        rightActions.Children.Add(settings);
        rightActions.Children.Add(fullscreenButton);
        actions.Children.Add(rightActions);
        Grid.SetRow(actions, 1);
        grid.Children.Add(actions);
        _chrome.Child = grid;
        Children.Add(_chrome);

        _seek.ValueChanged += (_, _) =>
        {
            if (!_syncing && _video.Duration.TotalSeconds > 0)
            {
                _video.Position = TimeSpan.FromSeconds(_seek.Value);
                _current.Text = Time(TimeSpan.FromSeconds(_seek.Value));
            }
        };
        _seek.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _seeking = true), true);
        _seek.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => { _seeking = false; Refresh(); }), true);
        _seek.PointerCaptureLost += (_, _) => { _seeking = false; Refresh(); };
        video.VolumeChanged += SyncVolume;
        video.PlaybackStateChanged += Refresh;
        video.PositionChanged += Refresh;
        video.DurationChanged += Refresh;
        ApplyTheme(ActualTheme);
        ActualThemeChanged += (_, _) => ApplyTheme(ActualTheme);
        Refresh();
    }

    private readonly Button _fullscreenButton;
    public void SetFullscreen(bool full)
    {
        ((FontIcon)_fullscreenButton.Content).Glyph = full ? "\uE73F" : "\uE740";
        string label = full ? "退出全屏" : "全屏";
        ToolTipService.SetToolTip(_fullscreenButton, label + (full ? "（F / Esc）" : "（F / 双击画面）"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_fullscreenButton, label);
    }

    private static Button BarButton(string glyph, string label)
    {
        var button = new Button
        {
            Width = 38, Height = 34, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), UseSystemFocusVisuals = true,
            Content = new FontIcon { Glyph = glyph, FontSize = 18 },
        };
        ToolTipService.SetToolTip(button, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        return button;
    }

    public void SetNextAvailable(bool available)
    {
        _next.IsEnabled = available;
        _next.Opacity = available ? 1 : 0.35;
    }

    private void SyncVolume()
    {
        _syncingVolume = true;
        _volume.Value = _video.Volume * 100;
        _syncingVolume = false;
        UpdateVolumeIcon();
    }

    private void UpdateVolumeIcon()
    {
        ((FontIcon)_volumeButton.Content).Glyph = _video.Volume <= 0.001 ? "\uE74F" : "\uE767";
        ToolTipService.SetToolTip(_volumeButton, _video.Volume <= 0.001 ? "已静音" : $"音量 {_video.Volume * 100:0}%");
    }

    public void ApplyTheme(ElementTheme theme)
    {
        _chrome.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0x1C, 0x1C, 0x1C));
        _chrome.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x33, 255, 255, 255));
        _current.Foreground = _duration.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB3, 255, 255, 255));
    }

    private static string Time(TimeSpan time) => VideoTimeConverter.Format(time);

    public void Refresh()
    {
        if (_detached) return;
        ((FontIcon)_play.Content).Glyph = _video.IsPlaying ? "\uE769" : "\uE768";
        ToolTipService.SetToolTip(_play, _video.IsPlaying ? "暂停（空格）" : "播放（空格）");
        UpdateVolumeIcon();
        _syncing = true;
        _seek.Maximum = Math.Max(1, _video.Duration.TotalSeconds);
        if (!_seeking) _seek.Value = Math.Clamp(_video.Position.TotalSeconds, 0, _seek.Maximum);
        _current.Text = Time(_video.Position);
        _duration.Text = Time(_video.Duration);
        _syncing = false;
    }

    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _video.VolumeChanged -= SyncVolume;
        _video.PlaybackStateChanged -= Refresh;
        _video.PositionChanged -= Refresh;
        _video.DurationChanged -= Refresh;
    }
}
