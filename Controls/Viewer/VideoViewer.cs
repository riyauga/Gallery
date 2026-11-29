using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Gallery.Models;
using Windows.Media.Casting;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace Gallery.Controls.Viewer;

/// <summary>
/// 全屏查看器里的视频播放面：MediaPlayerElement 只负责画面，播放条由 PreviewOverlay 自绘。
/// 只负责播放与释放；图片/视频的互斥、翻页和键盘在 PreviewOverlay 里协调。
/// </summary>
public sealed class VideoViewer : Grid
{
    private readonly MediaPlayerElement _element;
    private readonly MediaPlayer _player;
    private MediaSource? _source;
    private int _version;
    private readonly Border _feedback;
    private readonly TextBlock _feedbackText;
    private readonly SymbolIcon _feedbackIcon;
    private readonly DispatcherTimer _feedbackTimer = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    private Storyboard? _feedbackAnimation;
    private bool _temporaryRate;


    public event Action<bool>? LoadingChanged;
    public event Action<string>? Failed;
    public event Action? PlaybackStateChanged;
    public event Action? PositionChanged;
    public event Action? DurationChanged;
    public event Action? VolumeChanged;
    internal event Action? SourceChanging;

    public VideoViewer()
    {
        IsTabStop = true;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _player = new MediaPlayer
        {
            AutoPlay = true,
            Volume = 1,
        };
        _player.MediaOpened += (_, _) => RaiseOnUi(() => LoadingChanged?.Invoke(false));
        _player.MediaFailed += (_, args) =>
        {
            RaiseOnUi(() =>
            {
                LoadingChanged?.Invoke(false);
                Failed?.Invoke(string.IsNullOrWhiteSpace(args.ErrorMessage) ? "系统解码器无法打开这个文件" : args.ErrorMessage);
            });
        };
        _player.PlaybackSession.PlaybackStateChanged += (_, _) => RaiseOnUi(PlaybackStateChanged);
        _player.PlaybackSession.PositionChanged += (_, _) => RaiseOnUi(PositionChanged);
        _player.PlaybackSession.NaturalDurationChanged += (_, _) => RaiseOnUi(DurationChanged);
        _player.MediaEnded += (_, _) => RaiseOnUi(PlaybackStateChanged);
        _element = new MediaPlayerElement
        {
            // 播放条在 PreviewOverlay 里自绘；系统条的 Cast 等按钮也一并收起。
            AreTransportControlsEnabled = false,
            AutoPlay = true,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _element.SetMediaPlayer(_player);
        Children.Add(_element);
        _feedbackText = new TextBlock { Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontSize = 16 };
        _feedbackIcon = new SymbolIcon { Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), VerticalAlignment = VerticalAlignment.Center };
        var feedbackContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        feedbackContent.Children.Add(_feedbackIcon);
        feedbackContent.Children.Add(_feedbackText);
        _feedback = new Border
        {
            Child = feedbackContent,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(210, 24, 24, 24)),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 10, 16, 10),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 28, 0, 0), IsHitTestVisible = false, Opacity = 0,
        };
        Children.Add(_feedback);
        _feedbackTimer.Tick += (_, _) =>
        {
            _feedbackTimer.Stop();
            _feedbackAnimation = new Storyboard();
            var fade = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(180) };
            Storyboard.SetTarget(fade, _feedback);
            Storyboard.SetTargetProperty(fade, "Opacity");
            _feedbackAnimation.Children.Add(fade);
            _feedbackAnimation.Begin();
        };
    }

    public bool IsPlaying => _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    public TimeSpan Position
    {
        get
        {
            try { return _player.PlaybackSession.Position; }
            catch (ObjectDisposedException) { return TimeSpan.Zero; }
        }
        set
        {
            try { _player.PlaybackSession.Position = value < TimeSpan.Zero ? TimeSpan.Zero : value; }
            catch (InvalidOperationException) { }
        }
    }

    public TimeSpan Duration
    {
        get
        {
            try { return _player.PlaybackSession.NaturalDuration; }
            catch (ObjectDisposedException) { return TimeSpan.Zero; }
        }
    }

    public double Volume
    {
        get => _player.IsMuted ? 0 : _player.Volume;
        set
        {
            _player.Volume = Math.Clamp(value, 0, 1);
            _player.IsMuted = false;
            VolumeChanged?.Invoke();
        }
    }

    public void ToggleMute()
    {
        _player.IsMuted = !_player.IsMuted;
        VolumeChanged?.Invoke();
    }

    /// <summary>解码后的画面尺寸；未打开时为 0。用于查看器底部的文件信息。</summary>
    public uint NaturalVideoWidth
    {
        get
        {
            try { return _player.PlaybackSession.NaturalVideoWidth; }
            catch (ObjectDisposedException) { return 0; }
        }
    }

    public uint NaturalVideoHeight
    {
        get
        {
            try { return _player.PlaybackSession.NaturalVideoHeight; }
            catch (ObjectDisposedException) { return 0; }
        }
    }

    public Stretch Stretch
    {
        get => _element.Stretch;
        set => _element.Stretch = value;
    }

    public double PlaybackRate
    {        get
        {
            try { return _player.PlaybackSession.PlaybackRate; }
            catch (ObjectDisposedException) { return 1; }
        }
        set
        {
            try
            {
                _player.PlaybackSession.PlaybackRate = value;
                ShowFeedback($"▶▶  {value:0.##}× 播放", _temporaryRate);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
    }

    internal void SetTemporaryRateFeedback(bool active)
    {
        _temporaryRate = active;
        if (active) ShowFeedback("▶▶▶  3× 倍速播放中", true);
        else HideFeedback();
    }

    private void ShowFeedback(string text, bool persistent = false, Symbol? icon = null)
    {
        _feedbackTimer.Stop();
        _feedbackAnimation?.Stop();
        _feedbackText.Text = text;
        _feedbackIcon.Visibility = icon.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (icon.HasValue) _feedbackIcon.Symbol = icon.Value;
        _feedback.Opacity = 1;
        if (!persistent) _feedbackTimer.Start();
        else
        {
            _feedbackAnimation = new Storyboard();
            var pulse = new DoubleAnimation
            {
                From = 1, To = 0.55, AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever, Duration = TimeSpan.FromMilliseconds(450),
            };
            Storyboard.SetTarget(pulse, _feedback);
            Storyboard.SetTargetProperty(pulse, "Opacity");
            _feedbackAnimation.Children.Add(pulse);
            _feedbackAnimation.Begin();
        }
    }

    private void HideFeedback()
    {
        _feedbackTimer.Stop();
        _feedbackAnimation?.Stop();
        _feedback.Opacity = 0;
    }

    public CastingSource GetAsCastingSource() => _player.GetAsCastingSource();

    private void RaiseOnUi(Action? action)
    {
        if (action is null) return;
        if (DispatcherQueue.HasThreadAccess) action();
        else DispatcherQueue.TryEnqueue(() => action());
    }

    public async void SetSource(PhotoItem item)
    {
        Clear();
        int version = ++_version;
        LoadingChanged?.Invoke(true);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(item.FullPath);
            if (version != _version) return;
            var source = MediaSource.CreateFromStorageFile(file);
            _source = source;
            _element.Source = source;
            _player.Play();
            // 个别文件不会触发 MediaOpened；媒体失败会由 MediaFailed 收尾。
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            if (version != _version) return;
            LoadingChanged?.Invoke(false);
            Failed?.Invoke(ex.Message);
        }
    }

    internal void SetPlaying(bool playing)
    {
        if (playing) _player.Play();
        else _player.Pause();
    }

    public void Pause()
    {
        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) _player.Pause();
    }

    public void TogglePlayPause()
    {
        bool pause = IsPlaying;
        if (pause) _player.Pause();
        else _player.Play();
        if (!_temporaryRate) ShowFeedback(pause ? "暂停" : "播放", icon: pause ? Symbol.Pause : Symbol.Play);
    }

    /// <summary>暂停并释放文件句柄；删除/重命名/切页/关闭前调用。</summary>
    public void Clear()
    {
        SourceChanging?.Invoke();
        HideFeedback();
        _version++;
        try { _player.Pause(); } catch (InvalidOperationException) { }
        _element.Source = null;
        try { _player.Source = null; } catch (InvalidOperationException) { }
        _source?.Dispose();
        _source = null;
        LoadingChanged?.Invoke(false);
    }
    public void DisposePlayer()
    {
        Clear();
        _element.SetMediaPlayer(null);
        _player.Dispose();
    }

}
