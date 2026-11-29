using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Gallery.Controls.Viewer;

/// <summary>视频播放栏的共用空闲显隐；窗口和全屏统一等待两秒。</summary>
internal sealed class VideoBarVisibility
{
    private readonly FrameworkElement _bar;
    private readonly VideoViewer _video;
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _enabled, _pointerInside, _pressed, _popupOpen, _hooked;

    internal VideoBarVisibility(FrameworkElement surface, FrameworkElement bar, VideoViewer video)
    {
        _bar = bar;
        _video = video;
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!KeepVisible())
            {
                _bar.Opacity = 0;
                _bar.IsHitTestVisible = false;
            }
        };
        video.PlaybackStateChanged += Update;
        surface.Unloaded += (_, _) => _hideTimer.Stop();
        surface.Loaded += (_, _) => Update();
        surface.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            var point = e.GetCurrentPoint(bar).Position;
            _pointerInside = point.X >= 0 && point.X <= bar.ActualWidth && point.Y >= 0 && point.Y <= bar.ActualHeight;
            Update();
        }), true);
        surface.PointerExited += (_, e) =>
        {
            var point = e.GetCurrentPoint(bar).Position;
            _pointerInside = point.X >= 0 && point.X <= bar.ActualWidth && point.Y >= 0 && point.Y <= bar.ActualHeight;
            Update();
        };
        surface.PreviewKeyDown += (_, e) =>
        {
            if (_enabled && e.Key == VirtualKey.Tab) Update();
        };
        bar.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => { _pressed = true; Update(); }), true);
        bar.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { _pressed = false; Update(); }), true);
        bar.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => { _pressed = false; Update(); }), true);
        bar.GotFocus += (_, _) => Update();
        bar.LostFocus += (_, _) => bar.DispatcherQueue.TryEnqueue(Update);
        bar.Loaded += (_, _) =>
        {
            if (_hooked) return;
            _hooked = true;
            HookFlyouts(bar);
        };
    }

    private void HookFlyouts(DependencyObject node)
    {
        if (node is Button { Flyout: { } flyout })
        {
            flyout.Opened += (_, _) => { _popupOpen = true; Update(); };
            flyout.Closed += (_, _) => { _popupOpen = false; Update(); };
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            HookFlyouts(VisualTreeHelper.GetChild(node, i));
    }

    internal void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        _pressed = false;
        Update();
    }

    private bool KeepVisible()
    {
        bool keyboardFocus = false;
        if (_bar.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control { FocusState: FocusState.Keyboard } focused)
        {
            for (DependencyObject? node = focused; node is not null; node = VisualTreeHelper.GetParent(node))
                if (ReferenceEquals(node, _bar)) { keyboardFocus = true; break; }
        }
        return !_enabled || !_video.IsPlaying || _pointerInside || _pressed || _popupOpen || keyboardFocus;
    }

    private void Update()
    {
        _hideTimer.Stop();
        _bar.Opacity = 1;
        _bar.IsHitTestVisible = true;
        if (!KeepVisible()) _hideTimer.Start();
    }
}
