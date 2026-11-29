using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Gallery.Controls.Viewer;

/// <summary>两个视频查看入口共用的快捷键和临时三倍速状态。</summary>
internal sealed class VideoPlaybackInput
{
    private readonly VideoViewer _video;
    private readonly Action _fullscreen;
    private readonly Action<int> _navigate;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _clickTimer = new() { Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime()) };
    private VirtualKey? _seekKey;
    private bool _boosting, _wasPlaying, _tapPending, _tapWasPlaying;
    private double _originalRate;

    internal VideoPlaybackInput(VideoViewer video, FrameworkElement root, Action fullscreen, Action<int> navigate)
    {
        _video = video;
        _fullscreen = fullscreen;
        _navigate = navigate;
        _clickTimer.Tick += (_, _) =>
        {
            _clickTimer.Stop();
            _tapPending = false;
        };
        video.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, e) => { OnTap(); e.Handled = true; }), true);
        video.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, e) => { OnDoubleTap(); e.Handled = true; }), true);
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            _originalRate = video.PlaybackRate;
            _wasPlaying = video.IsPlaying;
            _boosting = true;
            video.PlaybackRate = 3;
            video.SetTemporaryRateFeedback(true);
            if (!_wasPlaying) video.TogglePlayPause();
        };
        root.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, e) =>
        {
            if (_seekKey != e.Key) return;
            bool seek = !_boosting;
            Cancel();
            if (seek) Seek(e.Key == VirtualKey.Left ? -5 : 5);
            e.Handled = true;
        }), true);
        root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            if (video.Visibility != Visibility.Visible) return;
            for (var node = e.OriginalSource as DependencyObject; node is not null;
                node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
                if (node is Microsoft.UI.Xaml.Controls.Slider)
                {
                    video.Focus(FocusState.Pointer);
                    break;
                }
        }), true);
        root.LostFocus += (_, _) => Cancel();
        root.Unloaded += (_, _) => Cancel();
        video.SourceChanging += Cancel;
    }

    private void OnTap()
    {
        Cancel();
        _video.Focus(FocusState.Pointer);
        _tapWasPlaying = _video.IsPlaying;
        _video.TogglePlayPause();
        _tapPending = true;
        _clickTimer.Start();
    }

    private void OnDoubleTap()
    {
        bool restore = _tapPending;
        bool wasPlaying = _tapWasPlaying;
        Cancel();
        if (restore) _video.SetPlaying(wasPlaying);
        _fullscreen();
    }

    internal bool HandleKeyDown(VirtualKey key, bool shift, bool repeat)
    {
        if (shift)
        {
            if (key is not (VirtualKey.P or VirtualKey.N)) return false;
            Cancel();
            if (!repeat) _navigate(key == VirtualKey.P ? -1 : 1);
            return true;
        }
        if (key is VirtualKey.Left or VirtualKey.Right)
        {
            if (_seekKey is null && !repeat)
            {
                _seekKey = key;
                _timer.Start();
            }
            return true;
        }
        switch (key)
        {
            case VirtualKey.Space:
                Cancel();
                if (!repeat) _video.TogglePlayPause();
                return true;
            case VirtualKey.Up: _video.Volume += 0.05; return true;
            case VirtualKey.Down: _video.Volume -= 0.05; return true;
            case VirtualKey.M:
                if (!repeat) _video.ToggleMute();
                return true;
            case VirtualKey.F:
                Cancel();
                if (!repeat) _fullscreen();
                return true;
            default: return false;
        }
    }

    private void Seek(double seconds)
        => _video.Position = TimeSpan.FromSeconds(Math.Clamp(_video.Position.TotalSeconds + seconds, 0, _video.Duration.TotalSeconds));

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDoubleClickTime();

    internal void Cancel()
    {
        _clickTimer.Stop();
        _tapPending = false;
        _timer.Stop();
        _seekKey = null;
        if (!_boosting) return;
        _boosting = false;
        _video.PlaybackRate = _originalRate;
        if (!_wasPlaying) _video.Pause();
        _video.SetTemporaryRateFeedback(false);
    }
}
