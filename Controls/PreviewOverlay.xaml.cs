using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Gallery.Models;
using Gallery.Views;
using Gallery.Controls.Viewer;
using Gallery.Services;
using Windows.Foundation;
using Windows.Media.Casting;
using Windows.System;

namespace Gallery.Controls;

/// <summary>
/// 单图查看器：照搬 galleryold preview.py 的行为（容器与美术按 photos 规范）。
/// 宽 ≥900 DIP：左图 + 右详情 360 DIP；窄窗隐藏详情。
/// 缩放/平移/翻页在 ImageViewer；详情在 DetailPanel；
/// 打开使用 300ms 飞入／渐入；关闭立即收起，不保留关闭动画和命中遮罩。
/// </summary>
public sealed partial class PreviewOverlay : Grid
{
    private IReadOnlyList<PhotoItem> _items = Array.Empty<PhotoItem>();
    private int _index;
    private readonly VideoBarVisibility _videoBarVisibility;
    private readonly VideoPlaybackInput _videoInput;

    public event Action<string>? ToastRequested;
    public event Action<Gallery.Models.PhotoItem>? TagsEdited;
    public event Action? ReturnFocusRequested;
    /// <summary>详情面板右键「按此标签进行筛选」：分类 + 标签原名，宿主负责关预览并筛选图库。</summary>
    public event Action<string, string>? TagFilterRequested;

    /// <summary>宿主注入菜单构建器（GalleryPage.BuildContextMenu 不含「打开」变体）。</summary>
    public Func<PhotoItem, MenuFlyout>? ContextMenuBuilder { get; set; }
    public Func<IReadOnlyCollection<int>, Task>? DeleteRequested { get; set; }
    public Func<PhotoItem, WallpaperTarget, Task>? SetWallpaperRequested { get; set; }
    public Func<PhotoItem, Task>? RenameRequested { get; set; }
    public Func<PhotoItem, bool, Task<bool>>? FavoriteRequested { get; set; }

    public PreviewOverlay()
    {
        InitializeComponent();
        VideoSeekPreview.Attach(VideoSeekSlider, VideoPlayer);
        _videoBarVisibility = new VideoBarVisibility(PhotoArea, VideoBar, VideoPlayer);
        // 图片底部缩放条：空闲 2 秒自动隐藏，非全屏/全屏统一。
        _zoomIdleTimer.Tick += (_, _) =>
        {
            _zoomIdleTimer.Stop();
            // 全屏布局变化后静止指针可能没有补发进入事件。
            _zoomPointerInside = MainWindow.Instance?.IsCursorOver(ZoomBarHost) == true;
            if (KeepZoomBarVisible) return;
            HideZoomBar();
        };
        Unloaded += (_, _) => _zoomIdleTimer.Stop();
        _videoInput = new VideoPlaybackInput(VideoPlayer, this, () => SetFullscreen(!_fullscreen), direction =>
        {
            int next = FindAdjacentVideoIndex(direction);
            if (next >= 0) { _index = next; ShowCurrent(); }
        });
        VideoPlayer.VolumeChanged += SyncVideoVolume;
        PreviewKeyDown += (_, e) =>
        {
            if (!e.Handled && _items.Count > 0 && _items[_index].IsVideo
                && TryHandleKey(e.Key, e.KeyStatus.WasKeyDown)) e.Handled = true;
        };
        // ImageViewer 平移时会吃掉 PointerMoved（Handled=true），边缘唤醒必须用 handledEventsToo 订阅
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnOverlayPointerMoved), true);
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Tab || HasInputPopup()) return;
            _keyboardChrome = true;
            if (_items.Count > 0 && !_items[_index].IsVideo) ShowZoomBar();
            if (_fullscreen) { ShowTopBar(); ShowEdgeArrows(_pointerX); }
        };
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            _keyboardChrome = false;
            if (args.GetCurrentPoint(this).Properties.IsLeftButtonPressed && args.OriginalSource is DependencyObject source
                && source is not TextBlock { IsTextSelectionEnabled: true }
                && source is not Control && source is not Image)
                Detail.ClearTagTextSelection();
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshZoomIdle();
                if (_fullscreen && !_topBarHovered) HideTopBar();
            });
        }), true);
        ZoomBar.GotFocus += (_, _) => { if (_keyboardChrome) ShowZoomBar(); };
        ZoomSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => DispatcherQueue.TryEnqueue(RefreshZoomIdle)), true);
        ZoomBar.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(RefreshZoomIdle);
        TopBar.GotFocus += (_, _) => { if (_fullscreen) ShowTopBar(); };
        TopBar.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_fullscreen && !_topBarHovered) HideTopBar();
        });
        // 详情面板的贴纸显示中文名（词库补出来的），点开/编辑仍然用原名
        Detail.DisplayName = name => _tagDisplay.TryGetValue(name, out var shown) ? shown : name;
        Detail.RatingTooltip = BuildRatingTooltip;
        Detail.TagFilterRequested += (category, name) => TagFilterRequested?.Invoke(category, name);
        Detail.TagCopied += text => ToastRequested?.Invoke("已复制标签：" + text);
        Detail.FavoriteRequested = async (item, favorite) =>
        {
            var result = FavoriteRequested is null
                ? item.Favorite
                : await FavoriteRequested(item, favorite);
            Detail.SetFavorite(result);
            return result;
        };
        Viewer.ZoomChanged += SyncZoomControls;
        Viewer.LoadingChanged += loading =>
        {
            LoadingText.Text = "正在加载图片…";
            LoadingText.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        };
        Viewer.DragRejected += message => ToastRequested?.Invoke(message);
        Viewer.LoadFailed += message =>
        {
            LoadingText.Text = "无法显示图片";
            LoadingText.Visibility = Visibility.Visible;
            ToastRequested?.Invoke("图片加载失败：" + message);
        };
        VideoPlayer.LoadingChanged += loading =>
        {
            if (loading)
            {
                LoadingText.Text = "正在打开视频…";
                LoadingText.Visibility = Visibility.Visible;
            }
            else LoadingText.Visibility = Visibility.Collapsed;
        };
        VideoPlayer.Failed += message =>
        {
            LoadingText.Text = "无法播放这个视频";
            LoadingText.Visibility = Visibility.Visible;
            ToastRequested?.Invoke("视频播放失败：" + message);
        };
        VideoPlayer.PlaybackStateChanged += UpdateVideoPlayPause;
        VideoPlayer.PositionChanged += UpdateVideoProgress;
        VideoPlayer.DurationChanged += UpdateVideoDuration;
        if (VideoVolumeButton.Flyout is Flyout volumeFlyout)
            volumeFlyout.Opened += (_, _) => SyncVideoVolume();
        Detail.EditTagsRequested += async item =>
        {
            if (XamlRoot is null) return;
            var saved = await Gallery.Controls.Tags.TagEditorDialog.ShowAsync(XamlRoot, [item],
                (message, _, _) => ToastRequested?.Invoke(message));
            if (!saved || AppService.Store is null) return;
            ToastRequested?.Invoke("标签已保存");
            Detail.SetTags(LoadTagPairs(item.ImageId));
            Detail.SetSource(item.PageUrl, item.SourceUrl);
            TagsEdited?.Invoke(item);
        };
        Detail.OpenExternalRequested += item =>
            FileActions.OpenImage(item.FullPath,
                AppService.Settings.Settings.open_mode,
                AppService.Settings.Settings.open_custom_exe);

        // 百分比下拉（Photos 缩放条）：预设档位，当前缩放以占位文本显示
        foreach (var percent in new[] { "25%", "50%", "75%", "100%", "125%", "150%", "200%", "300%", "400%" })
            ZoomPercentBox.Items.Add(percent);

        // 下拉展开期间不收起缩放条（指针会移到弹出层里）
        ZoomPercentBox.DropDownOpened += (_, _) => ShowZoomBar();
        ZoomPercentBox.DropDownClosed += (_, _) => RefreshZoomIdle();
    }

    private bool _keyboardChrome, _topBarHovered;
    private bool _syncingZoom;
    private Storyboard? _zoomBarAnimation;
    // 底部缩放条的空闲计时隐藏（照 VideoBarVisibility 的全屏/窗口统一模式）：
    // 鼠标停在缩放条区域内保持可见，离开后 2 秒隐藏。不依赖 PointerExited，
    // 因为全屏布局跳变或边缘感应带遮挡时它可能不触发。
    private readonly DispatcherTimer _zoomIdleTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _zoomPointerInside;
    private bool _syncingSeek;
    private bool _seeking;
    private bool _syncingVolume;
    private CastingConnection? _castingConnection;
    private bool _fullscreen;
    private bool _infoInFullscreen;
    private double _pointerX;
    private Storyboard? _topBarAnimation;

    /// <summary>WinUI 3 的 UIElement.PointerCaptures 在无捕获时可能返回 null，别直接取 Count。</summary>
    private bool HasPointerCapture() => ZoomSlider.PointerCaptures is { Count: > 0 };

    private void ZoomBarHost_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _zoomPointerInside = true;
        ShowZoomBar();
    }

    private void ZoomBarHost_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _zoomPointerInside = false;
        // 移出后不立即隐藏，交给空闲计时器（2 秒），与非全屏/全屏一致。
        RefreshZoomIdle();
    }

    private bool HasFocusWithin(DependencyObject element)
    {
        if (XamlRoot is null) return false;
        for (var current = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
             current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, element)) return true;
        return false;
    }

    /// <summary>浮出底部缩放条：鼠标悬停或键盘 Tab 进入时显示，持有焦点时不隐藏。</summary>
    private void ShowZoomBar()
    {
        _zoomIdleTimer.Stop();
        _zoomBarAnimation?.Stop();
        ZoomBarHost.IsHitTestVisible = true;
        ZoomBar.Visibility = Visibility.Visible;
        var fade = new DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(120) };
        Storyboard.SetTarget(fade, ZoomBar);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(fade);
        _zoomBarAnimation = sb;
        sb.Begin();
        RefreshZoomIdle();
    }

    private bool KeepZoomBarVisible => _zoomPointerInside || ZoomPercentBox.IsDropDownOpen || HasPointerCapture() ||
        (_keyboardChrome && HasFocusWithin(ZoomBar));

    /// <summary>淡出终点留 0.01：本项目合成层在 Opacity 归零后会停绘制（见 MEMORY 的已知坑）。</summary>
    private void HideZoomBar()
    {
        if (ZoomBar.Visibility != Visibility.Visible) return;
        _zoomBarAnimation?.Stop();
        var fade = new DoubleAnimation { To = 0.01, Duration = TimeSpan.FromMilliseconds(120) };
        Storyboard.SetTarget(fade, ZoomBar);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(fade);
        sb.Completed += (_, _) =>
        {
            if (_zoomBarAnimation != sb || KeepZoomBarVisible) return;
            ZoomBarHost.IsHitTestVisible = false;
            ZoomBar.Visibility = Visibility.Collapsed;
            ZoomBar.Opacity = 1;
        };
        _zoomBarAnimation = sb;
        sb.Begin();
    }

    /// <summary>把查看器当前缩放同步到滑块与百分比下拉（避免回环触发）。</summary>
    private void SyncZoomControls(double percent)
    {
        _syncingZoom = true;
        ZoomPercentBox.SelectedIndex = -1;
        ZoomPercentBox.PlaceholderText = $"{percent:0}%";
        ZoomSlider.Value = Math.Clamp(percent, ZoomSlider.Minimum, ZoomSlider.Maximum);
        _syncingZoom = false;
    }

    private void ZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingZoom) return;
        Viewer.ZoomTo(e.NewValue);
    }

    private void ZoomPercent_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingZoom || ZoomPercentBox.SelectedItem is not string text) return;
        if (double.TryParse(text.TrimEnd('%'), out double percent)) Viewer.ZoomTo(percent);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Viewer.ZoomBy(1 / 1.25);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Viewer.ZoomBy(1.25);

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => SetFullscreen(!_fullscreen);

    private bool IsFullscreen =>
        GetAppWindow()?.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen;

    private void SetFullscreen(bool full)
    {
        if (MainWindow.Instance is not { } window || !IsOpen || _fullscreen == full) return;
        _animation?.Stop();
        _animation = null;
        Viewer.IsAnimating = false;
        Opacity = 1;
        FlightTransform.ScaleX = FlightTransform.ScaleY = 1;
        FlightTransform.TranslateX = FlightTransform.TranslateY = 0;
        // 不隐藏内容、不插入黑帧：窗口 presenter 与布局在一次同步操作内切换。
        window.SetViewerFullscreen(full, () =>
        {
            _fullscreen = full;
            _infoInFullscreen = false;
            Background = new SolidColorBrush(full
                ? Microsoft.UI.Colors.Black
                : Microsoft.UI.ColorHelper.FromArgb(0xCC, 0, 0, 0));
            ContentArea.Margin = full ? new Thickness(0) : new Thickness(16, 52, 16, 16);
            FullscreenIcon.Glyph = full ? "\uE73F" : "\uE740";
            CloseButton.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
            UpdateFullscreenLabels(full);
            TopBar.Visibility = Visibility.Collapsed;
            TopBar.Opacity = 0;
            ApplyFullscreenLayout();
            if (!_items[_index].IsVideo)
            {
                _zoomPointerInside = false;
                ShowZoomBar();
            }
            UpdateVideoBar();
        });
    }

    /// <summary>
    /// 全屏布局：收起右侧详情栏（顶栏 ⓘ 可临时唤回），图片铺满，翻页箭头改成边缘唤醒。
    /// 退出全屏时恢复窗口态（详情栏按窗口宽度显示、箭头常显）。
    /// </summary>
    private void ApplyFullscreenLayout()
    {
        if (!_fullscreen)
        {
            TopBarHost.IsHitTestVisible = false;
            LeftEdgeHost.IsHitTestVisible = false;
            RightEdgeHost.IsHitTestVisible = false;
            TopBar.Visibility = Visibility.Collapsed;
            Detail.Visibility = Visibility.Visible;
            Relayout();
            PrevButton.Visibility = _index > 0 ? Visibility.Visible : Visibility.Collapsed;
            NextButton.Visibility = _index < _items.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        PhotoArea.Margin = new Thickness(0);
        TopBarHost.IsHitTestVisible = true;
        LeftEdgeHost.IsHitTestVisible = true;
        RightEdgeHost.IsHitTestVisible = true;
        Detail.Visibility = _infoInFullscreen ? Visibility.Visible : Visibility.Collapsed;
        if (_infoInFullscreen)
        {
            Detail.HorizontalAlignment = HorizontalAlignment.Right;
            Detail.VerticalAlignment = VerticalAlignment.Stretch;
            Detail.Width = 360;
            Detail.Height = double.NaN;
            Detail.Margin = new Thickness(0, 0, 16, 16);
        }

        ShowEdgeArrows(_pointerX);
    }

    /// <summary>全屏时左右翻页箭头只在指针贴到对应边缘 96 DIP 内出现。</summary>
    private void ShowEdgeArrows(double x)
    {
        const double edge = 96;
        bool left = _index > 0 && (_keyboardChrome || HasFocusWithin(PrevButton) || x <= edge);
        bool right = _index < _items.Count - 1 && (_keyboardChrome || HasFocusWithin(NextButton) || x >= ActualWidth - edge);
        PrevButton.Visibility = left ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Visibility = right ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOverlayPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // 图片时底部缩放条按指针是否在悬停区内刷新空闲计时（非全屏/全屏统一）。
        if (_items.Count > 0 && !_items[_index].IsVideo)
        {
            var barPoint = e.GetCurrentPoint(ZoomBarHost).Position;
            bool inside = ZoomBarHost.Visibility == Visibility.Visible &&
                barPoint.X >= 0 && barPoint.X <= ZoomBarHost.ActualWidth &&
                barPoint.Y >= 0 && barPoint.Y <= ZoomBarHost.ActualHeight;
            if (inside != _zoomPointerInside)
            {
                _zoomPointerInside = inside;
                if (inside) ShowZoomBar();
                else RefreshZoomIdle();
            }
        }
        if (!_fullscreen) return;
        var position = e.GetCurrentPoint(this).Position;
        _pointerX = position.X;
        ShowEdgeArrows(position.X);
    }

    /// <summary>
    /// 底部缩放条空闲显隐：唯一判据是指针是否在 ZoomBarHost 容器范围内。
    /// 移出即开始 2 秒计时（区外继续移动不重置），到期隐藏；移入则显示并停计时。
    /// </summary>
    private void RefreshZoomIdle()
    {
        if (!IsOpen || ZoomBarHost.Visibility != Visibility.Visible || ZoomBar.Visibility != Visibility.Visible) { _zoomIdleTimer.Stop(); return; }
        if (KeepZoomBarVisible)
        {
            _zoomIdleTimer.Stop();
            return;
        }
        if (!_zoomIdleTimer.IsEnabled) _zoomIdleTimer.Start();
    }

    private void LeftEdgeHost_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_fullscreen) return;
        PrevButton.Visibility = _index > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LeftEdgeHost_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_fullscreen) return;
        if (!_keyboardChrome && !HasFocusWithin(PrevButton)) PrevButton.Visibility = Visibility.Collapsed;
    }

    private void RightEdgeHost_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_fullscreen) return;
        NextButton.Visibility = _index < _items.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RightEdgeHost_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_fullscreen) return;
        if (!_keyboardChrome && !HasFocusWithin(NextButton)) NextButton.Visibility = Visibility.Collapsed;
    }

    private void TopBarHost_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_fullscreen) return;
        _topBarHovered = true;
        ShowTopBar();
    }

    private void TopBarHost_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_fullscreen) return;
        _topBarHovered = false;
        HideTopBar();
    }

    /// <summary>顶栏淡入（150ms），退场淡到 0.01 再收起（合成层归零会停绘，见 MEMORY）。</summary>
    private void ShowTopBar()
    {
        _topBarAnimation?.Stop();
        TopBar.Visibility = Visibility.Visible;
        var fade = new DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(150) };
        Storyboard.SetTarget(fade, TopBar);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        _topBarAnimation = storyboard;
        storyboard.Begin();
    }

    private void HideTopBar()
    {
        if (_keyboardChrome || HasFocusWithin(TopBar) || TopBar.Visibility != Visibility.Visible) return;
        _topBarAnimation?.Stop();
        var fade = new DoubleAnimation { To = 0.01, Duration = TimeSpan.FromMilliseconds(150) };
        Storyboard.SetTarget(fade, TopBar);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            if (_keyboardChrome || _topBarHovered || HasFocusWithin(TopBar)) return;
            TopBar.Visibility = Visibility.Collapsed;
            TopBar.Opacity = 1;
        };
        _topBarAnimation = storyboard;
        storyboard.Begin();
    }

    private void TopInfo_Click(object sender, RoutedEventArgs e)
    {
        if (!_fullscreen) return;
        _infoInFullscreen = !_infoInFullscreen;
        ApplyFullscreenLayout();
    }

    private async void TopDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var item = _items[_index];
        if (item.ImageId <= 0 || DeleteRequested is null) return;
        await DeleteRequested(new[] { item.ImageId });
    }

    private void TopMore_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var menu = ContextMenuBuilder?.Invoke(_items[_index]);
        menu?.ShowAt(TopMoreButton);
    }

    private void TopMinimize_Click(object sender, RoutedEventArgs e)
    {
        var appWindow = GetAppWindow();
        if (appWindow is null) return;
        if (_fullscreen) SetFullscreen(false);
        if (appWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.Minimize();
    }

    private void TopExitFullscreen_Click(object sender, RoutedEventArgs e) => SetFullscreen(false);

    private static Microsoft.UI.Windowing.AppWindow? GetAppWindow()
    {
        var hwnd = AppService.MainWindowHandle;
        if (hwnd == IntPtr.Zero) return null;
        var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        return Microsoft.UI.Windowing.AppWindow.GetFromWindowId(id);
    }

    private void UpdateFullscreenLabels(bool full)
    {
        string label = full ? "退出全屏" : "全屏";
        ToolTipService.SetToolTip(FullscreenButton, label + (full ? "（F / Esc）" : "（F）"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FullscreenButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(VideoFullscreenButton, label);
    }

    private void RestoreChrome()
    {
        if (IsFullscreen) MainWindow.Instance?.SetViewerFullscreen(false, () => _fullscreen = false);
        else MainWindow.Instance?.SetTitleBarHidden(false);
        Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xCC, 0, 0, 0));
        ContentArea.Margin = new Thickness(16, 52, 16, 16);
        FullscreenIcon.Glyph = "\uE740";
        _fullscreen = false;
        UpdateFullscreenLabels(false);
        _infoInFullscreen = false;
        TopBar.Visibility = Visibility.Collapsed;
        TopBar.Opacity = 0;
        TopBarHost.IsHitTestVisible = false;
        CloseButton.Visibility = Visibility.Visible;
        Detail.Visibility = Visibility.Visible;
        UpdateVideoBar();
    }

    private GalleryPage.PreviewRequest? _request;
    private Storyboard? _animation;
    private string? _shownPath;

    public void Open(GalleryPage.PreviewRequest request)
    {
        _animation?.Stop();
        _keyboardChrome = _topBarHovered = false;
        _zoomPointerInside = false;
        RefreshTagDisplay();
        RestoreChrome();
        Viewer.IsAnimating = true;
        FlightTransform.ScaleX = FlightTransform.ScaleY = 1;
        FlightTransform.TranslateX = FlightTransform.TranslateY = 0;
        _request = request;
        _index = FindItemIndex(request.Items, request.Item);
        _items = _index >= 0 ? request.Items : [request.Item];
        if (_index < 0) _index = 0;
        _shownPath = null;

        Visibility = Visibility.Visible;
        Opacity = 0;
        Relayout();
        UpdateLayout();

        ShowCurrent(request.Thumbnail);
        if (!_items[_index].IsVideo) ShowZoomBar();
        Focus(FocusState.Programmatic);
        if (_items[_index].IsVideo)
            DispatcherQueue.TryEnqueue(() => { if (IsOpen) VideoPlayer.Focus(FocusState.Programmatic); });

        // 动画统一飞入（用户裁决：抛弃淡入淡出）；遮罩同步渐入 300ms
        double srcX = request.SourceRect.X - 16;
        double srcY = request.SourceRect.Y - 52;
        double hostW = PhotoArea.ActualWidth, hostH = PhotoArea.ActualHeight;
        var sb = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(300),
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, this);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);

        if (hostW > 0 && hostH > 0 && request.SourceRect.Width > 0 && !request.Item.IsVideo)
        {
            FlightTransform.ScaleX = request.SourceRect.Width / hostW;
            FlightTransform.ScaleY = request.SourceRect.Height / hostH;
            FlightTransform.TranslateX = srcX;
            FlightTransform.TranslateY = srcY;
            foreach (var prop in new[] { "ScaleX", "ScaleY", "TranslateX", "TranslateY" })
            {
                var kf = new SplineDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(300) };
                kf.KeySpline = new KeySpline { ControlPoint1 = new Point(0.215, 0.61), ControlPoint2 = new Point(0.355, 1) };
                kf.Value = prop.StartsWith("Scale") ? 1 : 0;
                var anim = new DoubleAnimationUsingKeyFrames();
                anim.KeyFrames.Add(kf);
                Storyboard.SetTarget(anim, FlightTransform);
                Storyboard.SetTargetProperty(anim, prop);
                sb.Children.Add(anim);
            }
        }
        sb.Completed += (_, _) => Viewer.IsAnimating = false;
        _animation = sb;
        sb.Begin();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // 在测量子控件前确定图片区，避免 SizeChanged 后改 Margin 引发第二轮适应／回弹。
        Relayout(availableSize.Width, availableSize.Height);
        return base.MeasureOverride(availableSize);
    }

    private void Relayout() => Relayout(ActualWidth, ActualHeight);

    private void Relayout(double areaW, double areaH)
    {
        if (areaW <= 0) return;
        if (_fullscreen)
        {
            PhotoArea.Margin = new Thickness(0);
            return;
        }
        bool showDetails = areaW >= 900;
        Detail.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;
        PhotoArea.Margin = showDetails ? new Thickness(0, 0, 380, 0) : new Thickness(0);
        Detail.HorizontalAlignment = HorizontalAlignment.Right;
        Detail.VerticalAlignment = VerticalAlignment.Stretch;
        Detail.Margin = new Thickness(0);
        Detail.Width = 360;
        Detail.Height = double.NaN;
    }

    /// <summary>分级标签的悬停说明：有分级依据就给四级+来源+概率，否则明确说不知道。</summary>
    private string? BuildRatingTooltip(string tagName)
    {
        var item = _items.Count == 0 ? null : _items[Math.Clamp(_index, 0, _items.Count - 1)];
        if (item is null || Services.AppService.Store is not { } store) return null;
        var score = store.NsfwScoreFor(item.ImageId);
        if (score is null)
            return $"{tagName} · 手动标记";

        var level = Services.RatingText.Level(score.Rating);
        var source = score.Source switch
        {
            "danbooru" => "来源网站",
            "model" => "自动识别",
            "manual" => "手动标记",
            _ => score.Source,
        };
        var parts = new List<string> { $"{tagName} · {level}", source };
        if (score.Source == "model")
        {
            parts.Add($"可信度 {score.Confidence:0.00}");
        }
        return string.Join(" · ", parts);
    }

    private void ShowCurrent(Microsoft.UI.Xaml.Media.ImageSource? thumbnail = null)
    {
        var item = _items[_index];
        bool video = item.IsVideo;
        // 收藏/标签刷新会重复调到这里；同一段视频不能因此从头播。
        bool restart = _shownPath != item.FullPath;
        _shownPath = item.FullPath;

        Detail.SetItem(item);
        TopFileName.Text = System.IO.Path.GetFileName(item.FullPath);
        Viewer.Visibility = video ? Visibility.Collapsed : Visibility.Visible;
        VideoPlayer.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        ZoomBarHost.Visibility = video ? Visibility.Collapsed : Visibility.Visible;

        if (video)
        {
            _zoomIdleTimer.Stop();
            _zoomPointerInside = false;
            ZoomBarHost.IsHitTestVisible = false;
            ZoomBar.Visibility = Visibility.Collapsed;
            if (restart)
            {
                _ = StopCastingAsync();
                Viewer.Clear();
                Viewer.IsAnimating = false;
                ResetVideoProgress(item);
                VideoPlayer.SetSource(item);
            }
        }
        else
        {
            VideoPlayer.Clear();
            Viewer.SetSource(item, thumbnail);
        }
        UpdateVideoBar();

        if (_fullscreen)
        {
            ShowEdgeArrows(_pointerX);
        }
        else
        {
            PrevButton.Visibility = _index > 0 ? Visibility.Visible : Visibility.Collapsed;
            NextButton.Visibility = _index < _items.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        // 切图后底部条按当前指针位置重新进入空闲计时（图片才显示缩放条）。
        if (!video) RefreshZoomIdle();
    }

    /// <summary>视频条只在当前项是视频时显示；下一个视频按当前预览列表向后找，找不到就置灰。</summary>
    private void UpdateVideoBar()
    {
        bool video = _items.Count > 0 && _items[_index].IsVideo;
        VideoBar.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        _videoBarVisibility.SetEnabled(video);
        if (!video)
        {
            _seeking = false;
            return;
        }

        UpdateVideoPlayPause();
        UpdateVideoNext();
        SyncVideoVolume();
        UpdateVideoFullscreen();
    }

    private int FindAdjacentVideoIndex(int direction)
    {
        for (int i = _index + direction; i >= 0 && i < _items.Count; i += direction)
            if (_items[i].IsVideo) return i;
        return -1;
    }

    public void CancelVideoShortcut() => _videoInput.Cancel();

    private int FindNextVideoIndex()
    {
        for (int i = _index + 1; i < _items.Count; i++)
            if (_items[i].IsVideo) return i;
        return -1;
    }

    private void UpdateVideoNext()
    {
        bool hasNext = FindNextVideoIndex() >= 0;
        VideoNextButton.IsEnabled = hasNext;
        VideoNextButton.Opacity = hasNext ? 1 : 0.35;
    }

    private void UpdateVideoPlayPause()
    {
        if (_items.Count == 0 || !_items[_index].IsVideo) return;
        bool playing = VideoPlayer.IsPlaying;
        VideoPlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
        ToolTipService.SetToolTip(VideoPlayPauseButton, playing ? "暂停（空格）" : "播放（空格）");
    }

    private void UpdateVideoFullscreen()
    {
        VideoFullscreenIcon.Glyph = _fullscreen ? "\uE73F" : "\uE740";
        ToolTipService.SetToolTip(VideoFullscreenButton, _fullscreen ? "退出全屏（F / 双击画面）" : "全屏（F / 双击画面）");
    }

    private void SyncVideoVolume()
    {
        _syncingVolume = true;
        VideoVolumeSlider.Value = Math.Clamp(VideoPlayer.Volume * 100, 0, 100);
        _syncingVolume = false;
        UpdateVideoVolumeIcon();
    }

    private void UpdateVideoVolumeIcon()
    {
        double volume = VideoPlayer.Volume;
        VideoVolumeIcon.Glyph = volume <= 0.001 ? "\uE74F" : "\uE767";
        ToolTipService.SetToolTip(VideoVolumeButton, volume <= 0.001 ? "已静音" : $"音量 {volume * 100:0}%");
    }

    private void ResetVideoProgress(PhotoItem item)
    {
        double seconds = Math.Max(0, item.DurationSeconds ?? 0);
        _seeking = false;
        _syncingSeek = true;
        VideoSeekSlider.Maximum = Math.Max(1, seconds);
        VideoSeekSlider.Value = 0;
        _syncingSeek = false;
        VideoElapsedText.Text = "0:00";
        VideoDurationText.Text = FormatTime(TimeSpan.FromSeconds(seconds));
    }

    private void UpdateVideoProgress()
    {
        if (_items.Count == 0 || !_items[_index].IsVideo || _seeking) return;
        var position = VideoPlayer.Position;
        _syncingSeek = true;
        VideoSeekSlider.Value = Math.Clamp(position.TotalSeconds, 0, VideoSeekSlider.Maximum);
        _syncingSeek = false;
        VideoElapsedText.Text = FormatTime(position);
    }

    private void UpdateVideoDuration()
    {
        if (_items.Count == 0 || !_items[_index].IsVideo) return;
        double seconds = VideoPlayer.Duration.TotalSeconds;
        if (seconds <= 0) seconds = _items[_index].DurationSeconds ?? 0;
        _syncingSeek = true;
        VideoSeekSlider.Maximum = Math.Max(1, seconds);
        _syncingSeek = false;
        VideoDurationText.Text = FormatTime(TimeSpan.FromSeconds(seconds));
    }

    private static string FormatTime(TimeSpan value) => VideoTimeConverter.Format(value);

    private void VideoPlayPause_Click(object sender, RoutedEventArgs e) => VideoPlayer.TogglePlayPause();

    private void VideoNext_Click(object sender, RoutedEventArgs e)
    {
        int next = FindNextVideoIndex();
        if (next < 0) return;
        _index = next;
        ShowCurrent();
    }

    private void VideoFullscreen_Click(object sender, RoutedEventArgs e) => SetFullscreen(!_fullscreen);

    private void VideoSeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingSeek) return;
        VideoElapsedText.Text = FormatTime(TimeSpan.FromSeconds(e.NewValue));
        VideoPlayer.Position = TimeSpan.FromSeconds(e.NewValue);
    }

    private void VideoSeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e) => _seeking = true;

    private void VideoSeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e) => _seeking = false;

    private void VideoSeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _seeking = false;

    private void VideoVolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingVolume) return;
        VideoPlayer.Volume = e.NewValue / 100.0;
        UpdateVideoVolumeIcon();
    }

    private void VideoFit_Click(object sender, RoutedEventArgs e) => VideoPlayer.Stretch = Stretch.Uniform;

    private void VideoFill_Click(object sender, RoutedEventArgs e) => VideoPlayer.Stretch = Stretch.UniformToFill;

    private void VideoSpeed_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioMenuFlyoutItem { Tag: string tag }) return;
        if (double.TryParse(tag, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double rate))
            VideoPlayer.PlaybackRate = rate;
    }

    private void VideoBar_RightTapped(object sender, RightTappedRoutedEventArgs e) => e.Handled = true;

    private async void VideoCast_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0 || !_items[_index].IsVideo || XamlRoot is null) return;
        try
        {
            var device = await VideoCastingDialog.ShowAsync(XamlRoot);
            if (device is null || !IsOpen) return;
            await StopCastingAsync();
            var connection = device.CreateCastingConnection();
            connection.ErrorOccurred += (_, errorArgs) => DispatcherQueue.TryEnqueue(
                () => ToastRequested?.Invoke("投屏失败：" + errorArgs.ErrorStatus));
            _castingConnection = connection;
            var result = await connection.RequestStartCastingAsync(VideoPlayer.GetAsCastingSource());
            ToastRequested?.Invoke(result == CastingConnectionErrorStatus.Succeeded
                ? "已开始投放到 " + device.FriendlyName : "投屏失败：" + result);
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("投屏失败：" + ex.Message);
        }
    }

    private async Task StopCastingAsync()
    {
        var connection = _castingConnection;
        _castingConnection = null;
        if (connection is null) return;
        try { await connection.DisconnectAsync(); }
        catch (Exception) { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Prev_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => Move(1);
    private void ZoomFit_Click(object sender, RoutedEventArgs e) => Viewer.ZoomFit();
    private void Zoom100_Click(object sender, RoutedEventArgs e) => Viewer.Zoom100();

    private void Move(int delta)
    {
        if (_items.Count == 0) return;
        int next = Math.Clamp(_index + delta, 0, _items.Count - 1);
        if (next == _index) return;
        _index = next;
        ShowCurrent();
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    /// <summary>文件操作或查询更新后按图片 ID 保持当前位置；删末图时退至前一张。</summary>
    /// <summary>标签改完后重新读库刷新详情面板（页面刷新会用旧 PhotoItem.Tags 覆盖，所以要在之后调用）。</summary>
    public void RefreshCurrentTags()
    {
        if (!IsOpen || _items.Count == 0) return;
        RefreshTagDisplay();
        Detail.SetTags(LoadTagPairs(_items[_index].ImageId));
    }
    internal static int FindItemIndex(IReadOnlyList<PhotoItem> items, PhotoItem target)
    {
        for (var i = 0; i < items.Count; i++)
            if (target.ImageId > 0 ? items[i].ImageId == target.ImageId :
                string.Equals(items[i].FullPath, target.FullPath, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    public void RefreshItems(IReadOnlyList<PhotoItem> items)
    {
        if (!IsOpen || _items.Count == 0 || _request?.FollowGalleryResults == false) return;
        var current = _items[_index];
        int next = FindItemIndex(items, current);
        if (_request?.KeepCurrentOnFilterChanges == true && next < 0)
        {
            if (!File.Exists(current.FullPath) || AppService.Store?.GetImage(current.ImageId) is null) Close();
            return;
        }
        _items = items.ToArray();
        if (_items.Count == 0) { Close(); return; }
        _index = next >= 0 ? next : Math.Min(_index, _items.Count - 1);
        ShowCurrent();
    }

    private bool HasInputPopup() => DialogService.IsShowing || XamlRoot is { } root
        && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.IsOpen && p.IsHitTestVisible && p.Child is not ToolTip);

    /// <summary>窗口加速器和查看器按键共用的隔离入口；控件与弹层保留自身按键。</summary>
    public bool TryHandleKey(VirtualKey key, bool repeat = false)
    {
        if (!IsOpen || HasInputPopup()) return false;
        bool control = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (control && key is VirtualKey.B or VirtualKey.L)
        {
            if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
                || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) != (key == VirtualKey.L)) return false;
            var focus = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            bool insideViewer = false;
            for (var node = focus; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or SearchInputBox
                    or TextBlock { IsTextSelectionEnabled: true }) return false;
                if (ReferenceEquals(node, this)) { insideViewer = true; break; }
            }
            if (!insideViewer || _items.Count == 0 || _items[_index].IsVideo || SetWallpaperRequested is null) return false;
            _ = SetWallpaperRequested(_items[_index], key == VirtualKey.L ? WallpaperTarget.LockScreen : WallpaperTarget.Desktop);
            return true;
        }
        if (key is not (VirtualKey.Escape or VirtualKey.Left or VirtualKey.Right
            or VirtualKey.Space or VirtualKey.Delete or VirtualKey.F2
            or VirtualKey.Up or VirtualKey.Down or VirtualKey.F or VirtualKey.M or VirtualKey.P or VirtualKey.N)) return false;
        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
            || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return false;
        // Delete/F2/Esc 是查看器自身命令：按钮、滑块、只读文本都不消费它们，焦点落在这些控件上也要穿透到遮罩；
        // 视频快捷键优先于普通按钮；输入、滑杆和选择控件保留自身按键。
        bool viewerKey = key is VirtualKey.Delete or VirtualKey.F2 or VirtualKey.Escape;
        bool video = _items.Count > 0 && _items[_index].IsVideo;
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        bool inside = false;
        for (var current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, this)) { inside = true; break; }
            if (current is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or SearchInputBox) return false;
            if (current is TextBlock { IsTextSelectionEnabled: true } && !viewerKey) return false;
            if ((current is RangeBase or Selector || !video && current is ButtonBase)
                && key is VirtualKey.Space or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down) return false;
        }
        if (!inside && !viewerKey) return false;
        if (key == VirtualKey.Space && (_items.Count == 0 || !_items[_index].IsVideo)) return false;
        bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (video && _videoInput.HandleKeyDown(key, shift, repeat)) return true;
        if (shift || key is VirtualKey.Up or VirtualKey.Down or VirtualKey.M or VirtualKey.P or VirtualKey.N) return false;
        switch (key)
        {
            // Photos 语义：全屏时 Esc 先退出全屏，再按一次才关查看器
            case VirtualKey.Escape when _fullscreen: SetFullscreen(false); break;
            case VirtualKey.Escape: Close(); break;
            case VirtualKey.F: if (!repeat) SetFullscreen(!_fullscreen); break;
            case VirtualKey.Left: Move(-1); break;
            case VirtualKey.Right: Move(1); break;
            case VirtualKey.Delete when _items.Count > 0:
                if (DeleteRequested is { } delete) _ = delete(new[] { _items[_index].ImageId });
                break;
            case VirtualKey.F2 when _items.Count > 0:
                if (RenameRequested is { } rename) _ = rename(_items[_index]);
                break;
        }
        return true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!e.Handled && TryHandleKey(e.Key, e.KeyStatus.WasKeyDown)) e.Handled = true;
    }

    /// <summary>删除/重命名/移动前由宿主调用：暂停并释放视频文件句柄。</summary>
    public void ReleaseVideo()
    {
        if (!IsOpen || _items.Count == 0 || !_items[_index].IsVideo) return;
        _ = StopCastingAsync();
        VideoPlayer.Clear();
        _shownPath = null;
    }

    /// <summary>查看器内右键：菜单与外部一致，但无「打开」（photos 语义）。</summary>
    private void OnPhotoAreaRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (ContextMenuBuilder is null || _items.Count == 0) return;
        var menu = ContextMenuBuilder(_items[_index]);
        menu.ShowAt(PhotoArea, e.GetPosition(PhotoArea));
        e.Handled = true;
    }

    /// <summary>仅精确命中遮罩空白（非按钮/图片/详情）时关闭。</summary>
    private void OnBackgroundTapped(object sender, TappedRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, this)) Close();
    }

    /// <summary>
    /// 切页前立即收起详情，不把焦点交回即将隐藏的旧页面。
    /// </summary>
    public void CloseImmediate()
    {
        if (!IsOpen) return;
        _animation?.Stop();
        _ = StopCastingAsync();
        ResetAfterClose(restoreFocus: false);
    }

    /// <summary>导航后退先收起预览，不改变页面历史。</summary>
    public void CloseFromNavigation() => Close();

    private void Close()
    {
        if (!IsOpen) return;
        _animation?.Stop();
        _ = StopCastingAsync();
        ResetAfterClose(restoreFocus: true);
    }

    /// <summary>收起遮罩并清掉这次预览的状态；是否把焦点还给图库由调用方决定。</summary>
    private void ResetAfterClose(bool restoreFocus)
    {
        _zoomIdleTimer.Stop();
        Visibility = Visibility.Collapsed;
        RestoreChrome();
        Viewer.Clear();
        Viewer.IsAnimating = false;
        VideoPlayer.Clear();
        _shownPath = null;
        _items = Array.Empty<PhotoItem>();
        _request = null;
        _animation = null;
        FlightTransform.ScaleX = FlightTransform.ScaleY = 1;
        FlightTransform.TranslateX = FlightTransform.TranslateY = 0;
        if (restoreFocus) ReturnFocusRequested?.Invoke();
    }
    /// <summary>标签保存后重新读一次，让详情面板立刻显示新集合。</summary>
    private readonly Dictionary<string, string> _tagDisplay = new(StringComparer.Ordinal);

    /// <summary>把标签原名 → 展示名（有中文名用中文）缓存下来，供详情面板贴纸用。</summary>
    private void RefreshTagDisplay()
    {
        _tagDisplay.Clear();
        if (AppService.Store is not { } store) return;
        try
        {
            foreach (var tag in store.AllTags())
                if (tag.Display != tag.Name) _tagDisplay[tag.Name] = tag.Display;
        }
        catch (Exception ex)
        {
            AppService.DebugLog("tag display cache failed: " + ex.Message);
        }
    }

    private List<(string Category, string Name)> LoadTagPairs(int imageId)
    {
        var pairs = new List<(string, string)>();
        if (AppService.Store is null || imageId <= 0) return pairs;
        lock (AppService.DbLock)
        {
            try
            {
                var details = AppService.Store.TagDetailsForImages([imageId]);
                if (details.TryGetValue(imageId, out var list))
                {
                    RefreshTagDisplay();
                    var skins = AppService.Store.ImageSkins(imageId);
                    foreach (var tag in list.Where(t => t.Category == "character"))
                    {
                        var owned = skins.Where(s => s.IdentityKey == tag.IdentityKey || string.Equals(s.CharacterTag, tag.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (owned.Count > 0) _tagDisplay[tag.Name] = tag.Display + " · " + string.Join(" / ", owned.Select(s => s.Display));
                    }
                    pairs.AddRange(list.Select(t => (t.Category, t.Name)));
                }
            }
            catch { }
        }
        return pairs;
    }
}
