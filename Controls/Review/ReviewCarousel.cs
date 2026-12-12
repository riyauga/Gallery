using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Gallery.Models;
using Gallery.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using XamlImage = Microsoft.UI.Xaml.Controls.Image;

namespace Gallery.Controls.Review;

/// <summary>以草图原有的本地 CSS 圆环渲染预览，原生页保留选中、保护、右键与归档契约。</summary>
internal sealed class ReviewCarousel : Grid
{
    private readonly ReviewWebView _browser = new() { DefaultBackgroundColor = Microsoft.UI.Colors.Transparent };
    private readonly Canvas _scrollOverlay = new();
    private readonly ContinuousScrollBar _settingsScroll = new() { Step = 0, Visibility = Visibility.Collapsed, ThumbThickness = 8, MinimumThumbLength = 18 };
    private bool _settingsSyncing, _settingsInteracting, _settingsVisible;
    private int _settingsCommand, _queueCommand;
    public event Action<double, double, double, bool>? QueueScrollChanged;
    private readonly XamlImage _freeze = new() { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly Dictionary<int, Preview> _previews = [];
    private readonly Dictionary<int, string> _sentSources = [];
    private readonly HashSet<int> _revealed = [];
    private IReadOnlyList<StoreService.PendingIngestRow> _rows = [];
    private CancellationTokenSource? _loading;
    private readonly Dictionary<int, (string Key, CancellationTokenSource Stop)> _batchLoads = [];
    private readonly Dictionary<int, string> _sentBatchCards = [];
    private int _batchSnapshotGeneration = -1;
    private readonly string _batchDisplayDirectory = Path.Combine(AppPaths.ThumbCacheDir, "review-display");
    private const string BatchImageOrigin = "https://review-cache.gallery/";
    private readonly Dictionary<(string Path, long Size, long Modified), Task<PhotoItem>> _metadata = [];
    private bool _publishQueued;
    private readonly HashSet<string> _placeholderLoading = [];
    private Preview? _clearPreview;
    private int _index, _selectSeq;
    private int? _resumeCenterId;
    private int _viewGeneration;
    private bool _batchMode, _deferImages;
    private readonly HashSet<int> _batchSelection = [];
    /// <summary>正在跑模型的记录：卡片压深色并在正中转圈。</summary>
    private readonly HashSet<int> _analyzing = [];
    /// <summary>按记录缓存「模型是否处理过这张」，payload 引用不变就不重解析。</summary>
    private readonly Dictionary<int, (string Payload, bool Analyzed)> _analysisCache = [];
    private string _gridSize = "medium";
    private string? _tagTool;
    private string _tagLabel = "";
    private string _tagBg = "", _tagBorder = "", _tagInk = "";
    private string? _tagMarker;
    private readonly HashSet<int> _tagMatches = [];
    private int[] _rowOrder = [];
    public event Action<IReadOnlyCollection<int>, TagStrokeIntent, string>? TagStrokeRequested;
    /// <summary>网页里最后一次落笔的鼠标位置（网页坐标）；「清除」飞散动画用它当落点。</summary>
    public event Action<Windows.Foundation.Point>? PointerReported;
    public event Action? ExitTagToolRequested;
    public event Action<bool>? TagUndoRequested;

    /// <summary>调色板当前下发给卡片的工具状态；颜色为空时网页用默认值。</summary>
    public readonly record struct TagToolState(
        string? Tool, string Label, string? Marker, IReadOnlyCollection<int> Matches,
        string Bg = "", string Border = "", string Ink = "")
    {
        public static TagToolState None { get; } = new(null, "", null, Array.Empty<int>());
    }

    /// <summary>网页一次喷涂笔画的性质：贴、擦、清除、撤销清除。</summary>
    public enum TagStrokeIntent { Apply, Erase, Clear, UndoClear }

    public void SetTagTool(TagToolState state)
    {
        if (_tagTool == state.Tool && _tagLabel == state.Label && _tagMatches.SetEquals(state.Matches)
            && _tagBg == state.Bg && _tagBorder == state.Border && _tagInk == state.Ink && _tagMarker == state.Marker) return;
        _tagTool = state.Tool; _tagLabel = state.Label; _tagBg = state.Bg; _tagBorder = state.Border;
        _tagInk = state.Ink; _tagMarker = state.Marker;
        _tagMatches.Clear(); _tagMatches.UnionWith(state.Matches);
        if (_tagTool is null) _browser.SetSprayCursor(false);
        PublishState();
    }

    /// <summary>
    /// 控件从可视树卸载时 CoreWebView2 可能已不可用，而 _ready 不会复位；
    /// 发往网页的消息经这里检查生命周期。
    /// </summary>
    private void PostToWeb(string json)
    {
        if (!IsLoaded || !_ready || _browser.CoreWebView2 is not { } core) return;
        try { core.PostWebMessageAsJson(json); }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x8007139F))
        {
            // Unloaded can invalidate the native WebView before CoreWebView2 becomes null.
            AppService.DebugLog("review renderer unavailable during teardown: " + ex.Message);
        }
    }

    public void CancelTagStroke()
    {
        PostToWeb("{\"type\":\"cancelPaint\"}");
    }

    public void UpdateTagRows(IReadOnlyList<StoreService.PendingIngestRow> rows, bool refreshProtection)
    {
        _rows = rows;
        PublishState();
        if (refreshProtection) StartLoads();
    }
    private bool _interactionEnabled = true;
    private bool _active, _initializing, _ready, _clearAllowed, _initializationQueued;
    private bool _navigationStarted;
    private CoreWebView2Environment? _environment;
    private bool _frozen, _freezing, _freezeRequested;
    private double _angle = 10, _overlap = 67, _size = 95, _scale = 1.12, _drag = 1;
    private string _ease = "out";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public event Action<int, bool, bool>? SelectionRequested;
    public event Action<bool>? MotionChanged;
    public event Action? ClearSelectionRequested;
    public event Action? SelectAllRequested;
    public event Action<IReadOnlyList<int>, bool, string>? BoxSelectionRequested;
    public event Action<PhotoItem>? SelectedImageLoaded;
    public event Action<StoreService.PendingIngestRow, bool>? OpenRequested;
    public event Action<IReadOnlyList<string>>? FilesDropped;
    /// <summary>拖入/拖出卡片区，宿主据此显示覆盖提示。</summary>
    public event Action<bool>? DragStateChanged;

    public ReviewCarousel()
    {
        MinHeight = 320;
        Children.Add(_error);
        Children.Add(_freeze);
        Children.Add(_scrollOverlay);
        _scrollOverlay.Children.Add(_settingsScroll);
        Canvas.SetZIndex(_scrollOverlay, 10);
        _settingsScroll.ValueChanged += value =>
        {
            if (_settingsSyncing || !_ready || !_active) return;
            PostToWeb(JsonSerializer.Serialize(new { type = "panelScroll", value, command = ++_settingsCommand }, Json));
        };
        _settingsScroll.InteractionStarted += () => _settingsInteracting = true;
        _settingsScroll.InteractionCompleted += () => _settingsInteracting = false;
        _settingsScroll.PointerWheelChanged += (_, args) =>
        {
            _settingsScroll.Value = Math.Clamp(_settingsScroll.Value - args.GetCurrentPoint(_settingsScroll).Properties.MouseWheelDelta / 3.0, 0, _settingsScroll.Maximum);
            args.Handled = true;
        };
        Canvas.SetZIndex(_freeze, 20);
        if (AppService.Settings.Settings.layout_options.TryGetValue("review_carousel", out var saved) && saved.ValueKind == JsonValueKind.Object)
        {
            _angle = ReadNumber(saved, "angle", 10, 8, 17);
            _overlap = ReadNumber(saved, "overlap", 67, 0, 95);
            _size = ReadNumber(saved, "size", 95, 50, 95);
            _scale = ReadNumber(saved, "scale", 1.12, 1, 1.6);
            _drag = ReadNumber(saved, "drag", 1, .4, 2);
            _ease = ReadEase(saved, "ease", "out");
        }
        Loaded += (_, _) => QueueInitialization();
        Unloaded += (_, _) => SetActive(false);
        ActualThemeChanged += (_, _) => PublishState();
    }

    private void QueueInitialization()
    {
        if (!IsLoaded || !_active || _initializing || _initializationQueued || _navigationStarted) return;
        _initializationQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            _initializationQueued = false;
            if (IsLoaded && _active && !AppService.IsShuttingDown) await InitializeAsync();
        });
    }

    private async Task InitializeAsync()
    {
        if (_initializing || _navigationStarted) return;
        _initializing = true;
        try
        {
            _error.Text = "正在加载审核预览…";
            _error.Visibility = Visibility.Visible;
            var environment = _environment ??= await CoreWebView2Environment.CreateWithOptionsAsync(
                "", Path.Combine(AppPaths.LocalDataDir, "review-webview"), null);
            if (!IsLoaded || !_active || AppService.IsShuttingDown) return;
            // 加入可视树后 WebView2 会自动初始化；在同一 UI 回合内先绑定指定环境，避免默认环境抢先创建。
            if (_browser.Parent is null) Children.Insert(0, _browser);
            await _browser.EnsureCoreWebView2Async(environment);
            if (AppService.IsShuttingDown) return;
            var core = _browser.CoreWebView2;
            Directory.CreateDirectory(_batchDisplayDirectory);
            core.SetVirtualHostNameToFolderMapping("review-cache.gallery", _batchDisplayDirectory, CoreWebView2HostResourceAccessKind.DenyCors);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(TextSelectionBehavior.WebScript);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.NavigationStarting += (_, args) =>
            {
                // 仅初始化期间允许 NavigateToString 的内部导航；页面就绪后不再接受任何导航。
                args.Cancel = _ready;
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.WebMessageReceived += OnMessage;
            using var resource = typeof(ReviewCarousel).Assembly.GetManifestResourceStream("Gallery.Controls.Review.ReviewCarousel.html")!;
            using var reader = new StreamReader(resource);
            core.NavigateToString(await reader.ReadToEndAsync());
            _navigationStarted = true;
        }
        catch (Exception ex)
        {
            _error.Text = "无法初始化预览：" + ex.Message;
            _error.Visibility = Visibility.Visible;
            AppService.DebugLog("review renderer: " + ex);
        }
        finally { _initializing = false; }
    }

    public void SetItems(IReadOnlyList<StoreService.PendingIngestRow> rows, int index)
    {
        _deferImages = false;
        var rowsChanged = !ReferenceEquals(_rows, rows);
        var order = rows.Select(row => row.Id).ToArray();
        if (!_rowOrder.SequenceEqual(order)) { ++_viewGeneration; _rowOrder = order; }
        _rows = rows;
        _index = rows.Count == 0 ? 0 : Math.Clamp(index, 0, rows.Count - 1);
        if (_active && rowsChanged) PrunePreviews(rows);
        PublishState();
        StartLoads();
        if (_batchMode && rows.Count > 0 && _previews.GetValueOrDefault(rows[_index].Id)?.Item is { } item)
            SelectedImageLoaded?.Invoke(item);
    }

    public void SetBatchMode(bool enabled, IReadOnlyCollection<int> selected, int? singleIndex = null)
    {
        if (!enabled) _browser.SetSprayCursor(false);
        // 退出批量时先恢复圆环索引，避免首个状态仍带着网格索引启动入场。
        if (!enabled && singleIndex is int index && _rows.Count > 0)
            _index = Math.Clamp(index, 0, _rows.Count - 1);
        if (_batchMode != enabled)
        {
            _deferImages = false;
            _batchMode = enabled;
            _batchSnapshotGeneration = -1;
            foreach (var request in _batchLoads.Values.ToArray()) request.Stop.Cancel();
            _clearAllowed = false;
            _loading?.Cancel();
        }
        _batchSelection.Clear();
        _batchSelection.UnionWith(selected);
        PublishState();
        StartLoads();
    }

    public void SetGridSize(string size)
    {
        _gridSize = size is "small" or "large" or "xlarge" ? size : "medium";
        PublishState();
    }

    public void SetInteractionEnabled(bool enabled)
    {
        if (!enabled) _browser.SetSprayCursor(false);
        _interactionEnabled = enabled;
        PublishState();
    }

    /// <summary>宿主报告当前正在跑模型的记录；这些卡片压深色并显示转圈。</summary>
    public void SetAnalyzing(IReadOnlyCollection<int> ids)
    {
        if (_analyzing.SetEquals(ids)) return;
        _analyzing.Clear();
        _analyzing.UnionWith(ids);
        PublishState();
    }

    /// <summary>
    /// 卡片是否已经过模型处理：有分级，或模型判定留下过标记，都算跑完。
    /// 没配置模型时按「已处理」处理，退回原有的遮挡与揭示规则，避免整片卡片永久变黑。
    /// </summary>
    private bool IsAnalyzed(StoreService.PendingIngestRow row)
    {
        if (row.State != "pending") return true;
        if (_analysisCache.TryGetValue(row.Id, out var hit) && ReferenceEquals(hit.Payload, row.Payload))
            return hit.Analyzed;
        var analyzed = !PixaiScorer.LooksConfigured(AppService.Settings.Settings.nsfw_model_dir)
            || ArchiveService.NormalizeRating(row.Rating).Length > 0
            || IngestReview.RatingChecked(row.Payload)
            || IngestReview.ModelTagsChecked(row.Payload);
        _analysisCache[row.Id] = (row.Payload, analyzed);
        return analyzed;
    }

    /// <summary>连续滚动：只更新卡片窗口，不重建详情；详情由网页在停稳后发 settled 提交。</summary>
    public void ScrollWindow(int index, bool deferImages)
    {
        if (!_active || !_ready || _rows.Count == 0) return;
        index = Math.Clamp(index, 0, _rows.Count - 1);
        if (index == _index && _deferImages == deferImages) return;
        _deferImages = deferImages;
        _index = index;
        PublishState();
        StartLoads();
    }

    /// <summary>滚动轴连续位置；follow=true 时网页直接落位，不走弹簧。</summary>
    public void ScrollTo(double position, bool follow)
    {
        if (!_active || !_ready || _rows.Count == 0) return;
        if (_batchMode)
        {
            PostToWeb(JsonSerializer.Serialize(new { type = "queueScroll", value = position, command = ++_queueCommand }, Json));
            return;
        }
        position = Math.Clamp(position, 0, _rows.Count - 1);
        PostToWeb(JsonSerializer.Serialize(new { type = "scroll", position, follow }, Json));
    }

    /// <summary>滚动轴结束：落到整数并让网页回 settled，由宿主统一提交详情。</summary>
    public void CommitScroll(int index)
    {
        if (!_active || !_ready || _rows.Count == 0) return;
        index = Math.Clamp(index, 0, _rows.Count - 1);
        PostToWeb(JsonSerializer.Serialize(new
        {
            type = "scroll", position = (double)index, follow = false, settle = true,
        }, Json));
    }

    public Windows.Foundation.Point ViewportOrigin()
    {
        try
        {
            var origin = _browser.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
            return new Windows.Foundation.Point(origin.X, origin.Y);
        }
        catch (ArgumentException) { return new Windows.Foundation.Point(0, 0); }
    }

    /// <summary>把这张图这次新贴上的标签交给网页：从工作台图标飞向该卡片并缩进。起点是页面坐标，网页会减掉自己的视口偏移。</summary>
    public void FlyTagApply(IReadOnlyList<TagRay> rays)
    {
        if (!_ready || !_active || rays.Count == 0) return;
        var origin = ViewportOrigin();
        var local = rays.Select(ray => ray with { X1 = ray.X1 - origin.X, Y1 = ray.Y1 - origin.Y }).ToArray();
        PostToWeb(JsonSerializer.Serialize(new { type = "flyTagApply", viewGeneration = _viewGeneration, rays = local }, Json));
    }

    /// <summary>「清除」的收尾动画：网页按记录 ID 定位卡片；可选落点为页面坐标，未指定时在卡片原地缩没。</summary>
    public void FlyTagScatter(IReadOnlyList<ScatterRay> rays)
    {
        if (!_ready || !_active || rays.Count == 0) return;
        var origin = ViewportOrigin();
        var local = rays.Select(ray => ray with { X2 = ray.X2 - origin.X, Y2 = ray.Y2 - origin.Y }).ToArray();
        PostToWeb(JsonSerializer.Serialize(new { type = "flyTagScatter", viewGeneration = _viewGeneration, rays = local }, Json));
    }

    /// <summary>从指定卡片飞向可选落点的一组标签；卡片位置由网页计算。</summary>
    public sealed record ScatterRay(int Id, IReadOnlyList<string> Labels, double? X2, double? Y2, string Bg, string Border, string Ink);

    /// <summary>批量移除时某张卡片上被拿掉的标签；落点统一是工作台那颗标签。</summary>
    public sealed record DetachRay(int Id, string Label, string Bg, string Border, string Ink);

    /// <summary>
    /// 批量移除：标签先在卡片上弹一下，再飞向工作台那颗标签并缩没。
    /// 卡片位置由网页按实际布局取，避免滚动后算偏；target 是页面坐标。
    /// </summary>
    public void FlyTagDetach(IReadOnlyList<DetachRay> rays, Windows.Foundation.Point target)
    {
        if (!_ready || !_active || rays.Count == 0) return;
        var origin = ViewportOrigin();
        PostToWeb(JsonSerializer.Serialize(new
        {
            type = "flyTagDetach", viewGeneration = _viewGeneration,
            target = new { x = target.X - origin.X, y = target.Y - origin.Y },
            rays = rays.Select(ray => new { id = ray.Id, label = ray.Label, bg = ray.Bg, border = ray.Border, ink = ray.Ink }).ToArray(),
        }, Json));
    }

    /// <summary>从类型图标飞向卡片的一个标签。</summary>
    public sealed record TagRay(int Id, string Category, string Label,
        double X1, double Y1, string Bg, string Border, string Ink);

    /// <summary>丢掉「切走时记住的中心卡牌」：来了新图、宿主已改停最新时，返回页面不再还原旧中心。</summary>
    public void ForgetResumeCenter() => _resumeCenterId = null;

    internal void CloseBrowser()
    {
        SetActive(false, releasePreviews: true);
        _ready = false;
        if (_browser.CoreWebView2 is { } core) core.WebMessageReceived -= OnMessage;
        _browser.Close();
    }

    public void SetActive(bool active, bool releasePreviews = false)
    {
        ImageLoader.SetReviewActive(active);
        if (!active) _browser.SetSprayCursor(false);
        if (_active != active)
        {
            ++_viewGeneration;
            if (!active && !_batchMode && _rows.Count > 0) _resumeCenterId = _rows[_index].Id;
            if (active && !_batchMode && _resumeCenterId is { } centerId)
            {
                var index = _rows.ToList().FindIndex(row => row.Id == centerId);
                if (index >= 0) _index = index;
            }
        }
        _deferImages = false;
        _active = active;
        if (!active)
        {
            _settingsVisible = false;
            _settingsScroll.Visibility = Visibility.Collapsed;
            _settingsInteracting = false;
            _settingsScroll.CancelInteraction();
            _settingsScroll.HideIndicator();
            _loading?.Cancel();
            foreach (var request in _batchLoads.Values.ToArray()) request.Stop.Cancel();
            if (releasePreviews)
            { _previews.Clear(); _clearPreview = null; _metadata.Clear(); }
            else
            {
                var keep = _rows.Skip(Math.Max(0, _index - 3)).Take(7).Select(row => row.Id).ToHashSet();
                foreach (var id in _previews.Keys.Where(id => !keep.Contains(id)).ToArray()) _previews.Remove(id);
            }
            _revealed.Clear();
            _clearAllowed = false;
            UnfreezeWindow();
        }
        PublishState();
        if (active)
        {
            QueueInitialization();
            StartLoads();
        }
    }

    public void RefreshPreview(bool preserveRevealed = false)
    {
        if (preserveRevealed) _revealed.IntersectWith(_rows.Select(row => row.Id));
        else _revealed.Clear();
        _previews.Clear(); _clearPreview = null;
        foreach (var request in _batchLoads.Values.ToArray()) request.Stop.Cancel();
        PublishState(); StartLoads();
    }


    /// <summary>窗口拖动/缩放时把 WebView 冻结成一张快照，避免整块网页参与合成。</summary>
    public async void FreezeForWindowMove()
    {
        _freezeRequested = true;
        if (_frozen || _freezing || !_ready || _browser.CoreWebView2 is null) return;
        _freezing = true;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await _browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            if (!_freezeRequested) return;
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (!_freezeRequested) return;
            _freeze.Source = bitmap;
            _freeze.Visibility = Visibility.Visible;
            _browser.Visibility = Visibility.Collapsed;
            _settingsScroll.Visibility = Visibility.Collapsed;
            _settingsInteracting = false;
            _settingsScroll.CancelInteraction();
            _settingsScroll.HideIndicator();
            _frozen = true;
        }
        catch (Exception ex)
        {
            AppService.DebugLog("review freeze: " + ex.Message);
        }
        finally { _freezing = false; }
    }

    public void UnfreezeWindow()
    {
        _freezeRequested = false;
        if (!_frozen && !_freezing) return;
        _freeze.Visibility = Visibility.Collapsed;
        _freeze.Source = null;
        if (_ready) _browser.Visibility = Visibility.Visible;
        _frozen = false;
        _settingsScroll.Visibility = _active && _settingsVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSettingsScroll(JsonElement message)
    {
        _settingsVisible = message.TryGetProperty("visible", out var visible) && visible.GetBoolean();
        _settingsScroll.Visibility = _settingsVisible && !_frozen ? Visibility.Visible : Visibility.Collapsed;
        if (!_settingsVisible) return;
        var scaleX = _browser.ActualWidth / ReadNumber(message, "viewportWidth", 1, 1, 100000);
        var scaleY = _browser.ActualHeight / ReadNumber(message, "viewportHeight", 1, 1, 100000);
        Canvas.SetLeft(_settingsScroll, ReadNumber(message, "x", 0, -100000, 100000) * scaleX);
        Canvas.SetTop(_settingsScroll, ReadNumber(message, "y", 0, -100000, 100000) * scaleY);
        _settingsScroll.Width = ReadNumber(message, "width", 12, 1, 1000) * scaleX;
        _settingsScroll.Height = ReadNumber(message, "height", 0, 0, 100000) * scaleY;
        _settingsSyncing = true;
        try
        {
            _settingsScroll.Maximum = ReadNumber(message, "maximum", 0, 0, 10000000);
            _settingsScroll.ViewportSize = ReadNumber(message, "viewport", 1, 1, 10000000);
            var command = ReadNumber(message, "command", 0, 0, int.MaxValue);
            var userInput = message.TryGetProperty("userInput", out var user) && user.GetBoolean();
            if (userInput)
            {
                _settingsScroll.CancelInteraction();
                _settingsScroll.NotifyActivity();
            }
            if (userInput || (!_settingsInteracting && command >= _settingsCommand))
            {
                var value = ReadNumber(message, "value", 0, 0, _settingsScroll.Maximum);
                if (Math.Abs(_settingsScroll.Value - value) > .01) _settingsScroll.Value = value;
            }
        }
        finally { _settingsSyncing = false; }
    }

    private IEnumerable<(StoreService.PendingIngestRow Row, int Index)> PresentedRows()
    {
        var first = _batchMode ? 0 : Math.Max(0, _index - 3);
        var end = _batchMode ? _rows.Count : Math.Min(_rows.Count, _index + 4);
        return Enumerable.Range(first, Math.Max(0, end - first)).Select(index => (_rows[index], index));
    }

    private static bool Blurred(StoreService.PendingIngestRow row)
        => AppService.Settings.Settings.nsfw_display is "blur" or "hide"
            && ArchiveService.NormalizeRating(row.Rating) is not ("g" or "s");

    private bool Protected(StoreService.PendingIngestRow row) => Blurred(row) && !_revealed.Contains(row.Id);

    /// <summary>当前队列里是否有需要保护的图片（决定批量预览按钮是否出现）。</summary>
    public bool HasBlurredRows => _rows.Any(Blurred);

    /// <summary>所有需要保护的图片都已显示预览。</summary>
    public bool AllPreviewsRevealed => _rows.Count > 0 && _rows.Where(Blurred).All(row => _revealed.Contains(row.Id));

    /// <summary>批量显示/隐藏当前队列所有受保护图片的预览。</summary>
    public void ToggleRevealAll()
    {
        var targets = _rows.Where(Blurred).ToList();
        if (targets.Count == 0) return;
        if (targets.All(row => _revealed.Contains(row.Id))) _revealed.Clear();
        else foreach (var row in targets) _revealed.Add(row.Id);
        PublishState();
        StartLoads();
    }

    private string PlaceholderKey(StoreService.PendingIngestRow row)
        => $"{IngestReview.CurrentPath(row)}|{Protected(row)}|ph:{(_batchMode ? "batch" : "ring")}|256";

    private string ClearKey(StoreService.PendingIngestRow row)
        => $"{IngestReview.CurrentPath(row)}|{Protected(row)}|clear";

    private void PublishState()
    {
        if (_publishQueued || !_ready) return;
        _publishQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _publishQueued = false;
            PublishStateNow();
        });
    }

    private void PublishStateNow()
    {
        if (!_ready) return;
        var snapshot = !_batchMode || !_active || _batchSnapshotGeneration != _viewGeneration;
        if (snapshot) _sentBatchCards.Clear();
        _batchSnapshotGeneration = _active && _batchMode ? _viewGeneration : -1;
        var visibleIds = !_active ? [] : PresentedRows().Select(entry => entry.Row.Id).ToHashSet();
        foreach (var id in _sentSources.Keys.Where(id => !visibleIds.Contains(id)).ToArray()) _sentSources.Remove(id);
        var cards = !_active ? [] : PresentedRows().Select(entry =>
        {
            var (row, index) = entry;
            var placeholder = _previews.GetValueOrDefault(row.Id);
            var protectedNow = Protected(row);
            // 只有停稳后才把清晰图给中心卡片；滚动过程中所有卡片都用 256px 低清图 + 距离亮度。
            var clear = !_batchMode && _clearAllowed && index == _index && _clearPreview is not null && !_clearPreview.Protected
                && _clearPreview.Key == ClearKey(row) ? _clearPreview : null;
            var preview = clear ?? (placeholder is not null && placeholder.Protected == protectedNow
                && (!_batchMode || placeholder.Key == PlaceholderKey(row) && placeholder.Source.StartsWith(BatchImageOrigin, StringComparison.Ordinal)) ? placeholder : null);
            var source = preview?.Source ?? "";
            var changed = _batchMode || !_sentSources.TryGetValue(row.Id, out var sent) || !ReferenceEquals(source, sent);
            _sentSources[row.Id] = source;
            return new { row.Id, Index = index, row.InboxName, TagMatched = _tagMatches.Contains(row.Id), Selected = _batchSelection.Contains(row.Id), Src = changed ? source : null, Ratio = preview?.Ratio ?? 1,
                Blocked = protectedNow, Placeholder = preview?.Placeholder ?? true, Status = preview?.Status ?? "正在加载…",
                Analyzed = IsAnalyzed(row), Analyzing = _analyzing.Contains(row.Id),
                Avg = preview?.Average ?? "" };
        }).Where(card =>
        {
            if (!_batchMode) return true;
            // 图片源、比例和平均色由 preview 消息更新；业务状态只比较记录字段。
            var serialized = JsonSerializer.Serialize(new { card.Id, card.Index, card.InboxName, card.TagMatched,
                card.Selected, card.Blocked, card.Analyzed, card.Analyzing, Binding = PlaceholderKey(_rows[card.Index]) }, Json);
            var changed = snapshot || !_sentBatchCards.TryGetValue(card.Id, out var previous) || previous != serialized;
            _sentBatchCards[card.Id] = serialized;
            return changed;
        }).ToArray();
        PostToWeb(JsonSerializer.Serialize(new
        {
            type = "state", cards, snapshot, tagTool = _tagTool, marker = _tagMarker, tagLabel = _tagLabel, tagBg = _tagBg, tagBorder = _tagBorder, tagInk = _tagInk, active = _active, viewGeneration = _viewGeneration, batch = _batchMode, gridSize = _gridSize, interactive = _interactionEnabled,
            index = _index, seq = _selectSeq, authoritative = _selectSeq < 0, count = _rows.Count,
            design = new { angle = _angle, overlap = _overlap, size = _size, scale = _scale, drag = _drag, ease = _ease, aspect = 16.0 / 9 },
            theme = ActualTheme == ElementTheme.Dark ? "dark" : "light",
            background = SurfaceColor(),
            motion = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled,
        }, Json));
    }

    /// <summary>读取实际承载层的填充色，补上 WebView 透明表面绕过的 NavigationView 内容底色。</summary>
    private string SurfaceColor()
    {
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            var brush = parent switch
            {
                Panel panel => panel.Background,
                Border border => border.Background,
                ContentPresenter presenter => presenter.Background,
                Control control => control.Background,
                _ => null,
            };
            if (brush is not SolidColorBrush { Color.A: > 0 } solid) continue;
            var color = solid.Color;
            return FormattableString.Invariant($"rgba({color.R},{color.G},{color.B},{color.A / 255.0 * solid.Opacity:0.######})");
        }
        return "transparent";
    }

    private void StartLoads()
    {
        if (_batchMode)
        {
            if (!_active || !_ready) return;
            var gridEntries = PresentedRows().ToArray();
            var keep = gridEntries.Select(entry => entry.Row.Id).ToHashSet();
            foreach (var (id, request) in _batchLoads.ToArray())
                if (!keep.Contains(id)) request.Stop.Cancel();
            foreach (var (row, _) in gridEntries)
            {
                var key = PlaceholderKey(row);
                if (_previews.TryGetValue(row.Id, out var cached) && cached.Key == key && cached.Source.Length > 0)
                    continue;
                if (_batchLoads.TryGetValue(row.Id, out var existing))
                {
                    if (existing.Key != key) existing.Stop.Cancel();
                    continue;
                }
                var stop = new CancellationTokenSource();
                _batchLoads[row.Id] = (key, stop);
                _ = LoadBatchPlaceholderAsync(row, stop, ImagePriority.Visible);
            }
            return;
        }
        _loading?.Cancel(); _loading?.Dispose();
        _loading = new CancellationTokenSource();
        if (_deferImages) return;
        if (!_active || !_ready) return;
        var token = _loading.Token;
        var entries = PresentedRows().OrderBy(entry => Math.Abs(entry.Index - _index)).ToArray();
        foreach (var (row, index) in entries) _ = EnsurePlaceholderAsync(row, token, _batchMode || index == _index ? ImagePriority.Visible : ImagePriority.Prefetch);
        // 只有停稳后才为当前中心加载清晰图；滚动过程中全部用低清占位。
        if (!_batchMode && _clearAllowed && _rows.Count > 0 && !Protected(_rows[_index]))
        {
            var center = _rows[_index];
            if (_clearPreview is null || _clearPreview.Key != ClearKey(center))
                _ = LoadClearAsync(center, _index, token);
        }
    }

    private async Task LoadBatchPlaceholderAsync(StoreService.PendingIngestRow row, CancellationTokenSource stop, ImagePriority priority)
    {
        try { await EnsurePlaceholderAsync(row, stop.Token, priority); }
        finally
        {
            _batchLoads.Remove(row.Id);
            var cancelled = stop.IsCancellationRequested;
            stop.Dispose();
            // 模式或保护状态变化取消旧消费者后，为仍在当前批次的记录重新订阅。
            if (cancelled && _active && _batchMode && PresentedRows().Any(entry => entry.Row.Id == row.Id)) StartLoads();
        }
    }

    private void PublishPreview(StoreService.PendingIngestRow row)
    {
        if (!_batchMode) { PublishState(); return; }
        if (!_active || !_rows.Any(entry => entry.Id == row.Id)) return;
        var preview = _previews.GetValueOrDefault(row.Id);
        if (preview is null || preview.Key != PlaceholderKey(row)) return;
        _sentSources[row.Id] = preview.Source;
        PostToWeb(JsonSerializer.Serialize(new { type = "preview", id = row.Id, viewGeneration = _viewGeneration,
            src = preview.Source, ratio = preview.Ratio, blocked = preview.Protected, status = preview.Status, avg = preview.Average }, Json));
    }

    private void PrunePreviews(IReadOnlyList<StoreService.PendingIngestRow> rows)
    {
        var ids = rows.Select(row => row.Id).ToHashSet();
        foreach (var id in _previews.Keys.Where(id => !ids.Contains(id)).ToArray()) _previews.Remove(id);
        _sentSources.Clear();
    }

    private async Task EnsurePlaceholderAsync(StoreService.PendingIngestRow row, CancellationToken token, ImagePriority priority = ImagePriority.Visible)
    {
        var key = PlaceholderKey(row);
        if (_previews.TryGetValue(row.Id, out var cached) && cached.Key == key && cached.Source.Length > 0) return;
        if (!_batchMode && _deferImages) return;
        if (!_placeholderLoading.Add(key)) return;
        var blocked = Protected(row);
        try
        {
            var path = IngestReview.CurrentPath(row);
            if (path.Length == 0 || !File.Exists(path))
            {
                var status = row.ResolvedPath is not null && row.State == "done"
                    ? "文件已移走，未能在图库中定位"
                    : "本地文件不可用";
                _previews[row.Id] = new Preview(key, "", 1, blocked, status, null, true, "");
                PublishPreview(row); return;
            }
            var item = await ReadItemAsync(row, token);
            string? displayPath = null;
            if (_batchMode)
            {
                var identity = $"{row.Id}|{FileIdentity.PathKey(item.FullPath)}|{item.FileSize}|{item.ModifiedAtUnix:R}|{blocked}|webp256q60";
                displayPath = Path.Combine(_batchDisplayDirectory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) + ".webp");
                if (File.Exists(displayPath))
                {
                    token.ThrowIfCancellationRequested();
                    if (key != PlaceholderKey(row)) return;
                    _previews[row.Id] = new Preview(key, BatchImageOrigin + Path.GetFileName(displayPath),
                        item.PixelHeight > 0 ? (double)item.PixelWidth / item.PixelHeight : 1, blocked, "", item, true, "");
                    PublishPreview(row);
                    if (_rows.Count > 0 && _rows[_index].Id == row.Id) SelectedImageLoaded?.Invoke(item);
                    return;
                }
            }
            var thumb = _batchMode
                ? await ImageLoader.LoadBatchReviewPixelsAsync(item, blocked ? 100 : 0, token, priority)
                : await ImageLoader.LoadReviewPixelsAsync(item, 256, blocked ? 100 : 0, false, token, priority);
            token.ThrowIfCancellationRequested();
            var encoded = await EncodePreviewAsync(thumb, _batchMode ? 60 : 76, token, displayPath);
            token.ThrowIfCancellationRequested();
            if (key != PlaceholderKey(row) || (_batchMode && !PresentedRows().Any(entry => entry.Row.Id == row.Id))) return;
            _previews[row.Id] = new Preview(key, encoded.Source,
                (double)thumb.Width / thumb.Height, blocked, "", item, true, encoded.Average);
            PublishPreview(row);
            if (_batchMode && _rows.Count > 0 && _rows[_index].Id == row.Id) SelectedImageLoaded?.Invoke(item);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or SixLabors.ImageSharp.UnknownImageFormatException or SixLabors.ImageSharp.InvalidImageContentException)
        {
            if (token.IsCancellationRequested) return;
            _previews[row.Id] = new Preview(key, "", 1, blocked, "图片无法读取", null, true, "");
            PublishPreview(row); AppService.DebugLog("review placeholder: " + ex.Message);
        }
        finally
        {
            _placeholderLoading.Remove(key);
            var retry = _loading?.Token;
            if (token.IsCancellationRequested && _active && !_batchMode && !_deferImages && retry is { IsCancellationRequested: false } nextToken
                && PresentedRows().FirstOrDefault(entry => entry.Row.Id == row.Id) is var next && next.Row is { } nextRow)
            {
                var visible = next.Index == _index;
                _ = EnsurePlaceholderAsync(nextRow, nextToken, visible ? ImagePriority.Visible : ImagePriority.Prefetch);
            }
        }
    }

    private async Task LoadClearAsync(StoreService.PendingIngestRow row, int index, CancellationToken token)
    {
        var blocked = Protected(row);
        if (blocked) return;
        var key = ClearKey(row);
        if (_clearPreview is not null && _clearPreview.Key == key) return;
        try
        {
            var path = IngestReview.CurrentPath(row);
            if (path.Length == 0 || !File.Exists(path)) return;
            var item = await ReadItemAsync(row, token);
            var bitmap = await ImageLoader.LoadReviewPixelsAsync(item, 1024, 0, true, token);
            token.ThrowIfCancellationRequested();
            var encoded = await EncodePreviewAsync(bitmap, 86, token);
            token.ThrowIfCancellationRequested();
            if (_batchMode || !_active || !_clearAllowed || _index != index || _rows.Count == 0 || _rows[_index].Id != row.Id || Protected(row)) return;
            _clearPreview = new Preview(key, encoded.Source,
                (double)bitmap.Width / bitmap.Height, false, "", item, false, encoded.Average);
            PublishState();
            if (_index == index && _rows.Count > 0 && _rows[_index].Id == row.Id) SelectedImageLoaded?.Invoke(item);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or SixLabors.ImageSharp.UnknownImageFormatException or SixLabors.ImageSharp.InvalidImageContentException)
        {
            if (token.IsCancellationRequested) return;
            if (_previews.TryGetValue(row.Id, out var keep) && keep.Source.Length > 0)
                _previews[row.Id] = keep with { Status = "图片无法读取" };
            PublishState(); AppService.DebugLog("review clear: " + ex.Message);
        }
    }

    private Task<PhotoItem> ReadItemAsync(StoreService.PendingIngestRow row, CancellationToken token)
    {
        var path = IngestReview.CurrentPath(row);
        var file = new FileInfo(path);
        var key = (path, file.Length, file.LastWriteTimeUtc.Ticks);
        if (!_metadata.TryGetValue(key, out var task) || task.IsFaulted || task.IsCanceled)
        {
            foreach (var old in _metadata.Where(pair => pair.Value.IsCompleted).Take(Math.Max(0, _metadata.Count - 63)).Select(pair => pair.Key).ToArray())
                _metadata.Remove(old);
            _metadata[key] = task = Task.Run(() =>
            {
                var meta = Gallery.Services.ImageInfo.ReadMeta(path);
                return new PhotoItem { File = file.Name, FullPath = path, PixelWidth = meta.Width ?? 0, PixelHeight = meta.Height ?? 0,
                    Date = file.LastWriteTime, FileSize = file.Length, ModifiedAtUnix = StoreService.ToUnixSeconds(file.LastWriteTimeUtc), Tags = [("rating", "SFW")] };
            });
        }
        return task.WaitAsync(token);
    }

    private static Task<(string Source, string Average)> EncodePreviewAsync(ImageLoader.Pixels bitmap, int quality, CancellationToken token, string? destination = null)
    {
        var pixels = bitmap.Bytes;
        var width = bitmap.Width;
        var height = bitmap.Height;
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var average = AverageColor(pixels, width, height);
            var configuration = Configuration.Default.Clone(); configuration.MaxDegreeOfParallelism = 1;
            using var image = SixLabors.ImageSharp.Image.LoadPixelData<Bgra32>(configuration, pixels, width, height);
            using var stream = new MemoryStream();
            if (destination is null) image.Save(stream, new JpegEncoder { Quality = quality });
            else image.Save(stream, new WebpEncoder { Quality = quality, Method = WebpEncodingMethod.Level0 });
            token.ThrowIfCancellationRequested();
            if (destination is not null)
            {
                if (ThumbnailService.WriteCache(destination, stream.ToArray()) is null) throw new IOException("无法写入审阅缩略图缓存");
                return (BatchImageOrigin + Path.GetFileName(destination), average);
            }
            return ("data:image/jpeg;base64," + Convert.ToBase64String(stream.ToArray()), average);
        }, token);
    }

    private static string AverageColor(byte[] bgra, int width, int height)
    {
        var total = Math.Max(1, width * height);
        var step = Math.Max(1, total / 4096) * 4;
        long b = 0, g = 0, r = 0;
        var count = 0;
        for (var i = 0; i + 3 < bgra.Length; i += step)
        {
            b += bgra[i]; g += bgra[i + 1]; r += bgra[i + 2]; count++;
        }
        return count == 0 ? "" : $"rgb({r / count},{g / count},{b / count})";
    }

    private async void OnMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != "about:blank") return;
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var message = document.RootElement;
            var type = message.GetProperty("type").GetString();
            if (type == "ready") { _ready = true; _error.Visibility = Visibility.Collapsed; PublishState(); StartLoads(); return; }
            if (type == "files")
            {
                var paths = new List<string>();
                foreach (var item in args.AdditionalObjects)
                    if (item is CoreWebView2File file && file.Path.Length > 0) paths.Add(file.Path);
                if (paths.Count > 0) FilesDropped?.Invoke(paths);
                return;
            }
            if (type == "drag")
            {
                DragStateChanged?.Invoke(message.GetProperty("over").GetBoolean());
                return;
            }
            if (!_active) return;
            if (!message.TryGetProperty("viewGeneration", out var generation) || generation.GetInt32() != _viewGeneration) return;
            if (type == "paintCursor")
            {
                _browser.SetSprayCursor(_batchMode && _interactionEnabled && !_frozen && _tagTool is not null
                    && message.GetProperty("hovering").GetBoolean());
                return;
            }
            if (type == "hoverTags")
            {
                if (!_batchMode || !_interactionEnabled || _tagTool is not null || _tagMarker is not null) return;
                var hoverId = message.GetProperty("id").GetInt32();
                var row = _rows.FirstOrDefault(item => item.Id == hoverId);
                if (row is null) return;
                if (AppService.Store is not { } store) return;
                var dbPath = store.DbPath;
                var hoverGeneration = _viewGeneration;
                var request = message.GetProperty("request").GetInt32();
                var groups = await Task.Run(() =>
                {
                    var tags = IngestReview.Tags(row.Payload, row.Rating);
                    var names = tags.SelectMany(pair => pair.Value.Select(name => (Category: pair.Key, Name: name)));
                    using var reader = new StoreService(dbPath, readOnly: true);
                    var labels = reader.ResolveTagLabels(names);
                    return IngestReview.Categories.Select((category, index) => new
                    {
                        title = IngestReview.Titles[index],
                        tags = tags[category].Select(name => labels.GetValueOrDefault((category, name), name)).ToArray(),
                    }).Where(group => group.tags.Length > 0).ToArray();
                });
                if (!_active || !_batchMode || !_interactionEnabled || hoverGeneration != _viewGeneration
                    || _tagTool is not null || _tagMarker is not null
                    || !_rows.Any(current => current.Id == row.Id && current.Payload == row.Payload && current.Rating == row.Rating)) return;
                PostToWeb(JsonSerializer.Serialize(new { type = "hoverTags", id = hoverId, request, viewGeneration = hoverGeneration, groups }, Json));
                return;
            }
            if (type == "paint")
            {
                // 「清除」工具没有 tagTool，只有 marker；两种都算可喷。
                var clear = message.TryGetProperty("clear", out var clearValue) && clearValue.ValueKind == JsonValueKind.True;
                if (!_batchMode || !_interactionEnabled || (!clear && _tagTool is null)) return;
                if (!clear && message.GetProperty("tool").GetString() != _tagTool) return;
                var phase = message.GetProperty("phase").GetString() ?? "";
                if (phase is not ("start" or "end" or "cancel")) return;
                var ids = message.GetProperty("indices").EnumerateArray().Select(value => value.GetInt32())
                    .Where(index => index >= 0 && index < _rows.Count).Select(index => _rows[index].Id).Distinct().ToArray();
                var remove = message.GetProperty("remove").GetBoolean();
                var intent = clear
                    ? (remove ? TagStrokeIntent.UndoClear : TagStrokeIntent.Clear)
                    : (remove ? TagStrokeIntent.Erase : TagStrokeIntent.Apply);
                TagStrokeRequested?.Invoke(ids, intent, phase);
                return;
            }
            if (type == "pointerAt")
            {
                PointerReported?.Invoke(new Windows.Foundation.Point(
                    message.GetProperty("x").GetDouble(), message.GetProperty("y").GetDouble()));
                return;
            }
            if (type == "exitPaint") { ExitTagToolRequested?.Invoke(); return; }
            if (type == "undoPaint") { TagUndoRequested?.Invoke(message.GetProperty("redo").GetBoolean()); return; }
            if (type == "clearSelection")
            {
                if (_batchMode && _interactionEnabled) ClearSelectionRequested?.Invoke();
                return;
            }
            if (type == "selectionBox")
            {
                if (!_batchMode || !_interactionEnabled) return;
                var indices = message.GetProperty("indices").EnumerateArray().Select(value => value.GetInt32())
                    .Where(index => index >= 0 && index < _rows.Count).Distinct().ToArray();
                var phase = message.GetProperty("phase").GetString() ?? "update";
                if (phase is "start" or "update" or "end" or "cancel")
                    BoxSelectionRequested?.Invoke(indices, message.GetProperty("additive").GetBoolean(), phase);
                return;
            }
            if (!_interactionEnabled && type is "select" or "reveal" or "context") return;
            if (_batchMode && type is "window" or "settled" or "step") return;
            if (type == "selectAll")
            {
                if (_batchMode && _interactionEnabled) SelectAllRequested?.Invoke();
                return;
            }
            if (type == "queueMetrics")
            {
                if (!_batchMode) return;
                var userInput = message.GetProperty("userInput").GetBoolean();
                if (!userInput && message.GetProperty("command").GetInt32() < _queueCommand) return;
                QueueScrollChanged?.Invoke(message.GetProperty("maximum").GetDouble(),
                    message.GetProperty("viewport").GetDouble(), message.GetProperty("value").GetDouble(), userInput);
                return;
            }
            if (type == "panelMetrics") { UpdateSettingsScroll(message); return; }
            if (type == "configure")
            {
                _angle = ReadNumber(message, "angle", _angle, 8, 17);
                _overlap = ReadNumber(message, "overlap", _overlap, 0, 95);
                _size = ReadNumber(message, "size", _size, 50, 95);
                _scale = ReadNumber(message, "scale", _scale, 1, 1.6);
                _drag = ReadNumber(message, "drag", _drag, .4, 2);
                _ease = ReadEase(message, "ease", _ease);
                AppService.Settings.Settings.layout_options["review_carousel"] = JsonSerializer.SerializeToElement(new { angle = _angle, overlap = _overlap, size = _size, scale = _scale, drag = _drag, ease = _ease });
                AppService.Settings.Save(); return;
            }
            if (type == "window")
            {
                _clearAllowed = false;
                ScrollWindow(message.GetProperty("index").GetInt32(), message.GetProperty("deferImages").GetBoolean());
                return;
            }
            if (type == "motionStart")
            {
                if (!_batchMode) MotionChanged?.Invoke(true);
                return;
            }
            if (type == "settled")
            {
                if (_rows.Count == 0) return;
                _deferImages = false;
                _clearAllowed = true;
                _index = Math.Clamp(message.GetProperty("index").GetInt32(), 0, _rows.Count - 1);
                // 停稳后才提交详情并加载中心清晰图。
                SelectionRequested?.Invoke(_index, false, false);
                MotionChanged?.Invoke(false);
                return;
            }
            if (type == "step")
            {
                if (_rows.Count > 0) SelectionRequested?.Invoke(Math.Clamp(_index + Math.Sign(message.GetProperty("delta").GetInt32()), 0, _rows.Count - 1), false, false);
                return;
            }
            var id = message.GetProperty("id").GetInt32();
            var index = _rows.ToList().FindIndex(row => row.Id == id);
            if (index < 0 || (!_batchMode && Math.Abs(index - _index) > 4)) return;
            if (type == "select")
            {
                // 网页端带序号的选择只回显最新一条；卡片点击没有序号，属于宿主主动选中，必须直接生效。
                var seqValue = -1;
                var carriesSeq = message.TryGetProperty("seq", out var seq) && seq.TryGetInt32(out seqValue);
                _selectSeq = carriesSeq ? seqValue : -1;
                // 批量模式下滚动同步会顺带发 select，那不是用户点击，不能改勾选。
                if (_batchMode && carriesSeq) return;
                _clearAllowed = false;
                var shift = message.TryGetProperty("shift", out var shiftValue) && shiftValue.ValueKind == JsonValueKind.True;
                var ctrl = message.TryGetProperty("ctrl", out var ctrlValue) && ctrlValue.ValueKind == JsonValueKind.True;
                SelectionRequested?.Invoke(index, shift, ctrl);
                return;
            }
            if (!_batchMode && index != _index) return;
            if (type == "reveal") { _revealed.Add(id); _clearAllowed = true; PublishState(); StartLoads(); }
            else if (type == "context")
            {
                var row = _rows[index];
                var menu = new MenuFlyout();
                var source = new MenuFlyoutItem { Text = "打开来源", IsEnabled = row.PageUrl.Length > 0 };
                source.Click += (_, _) => OpenRequested?.Invoke(row, true);
                var file = new MenuFlyoutItem { Text = "打开文件", IsEnabled = File.Exists(IngestReview.CurrentPath(row)) };
                file.Click += (_, _) => OpenRequested?.Invoke(row, false);
                menu.Items.Add(source); menu.Items.Add(file);
                menu.ShowAt(_browser, new Windows.Foundation.Point(ReadNumber(message, "x", 0, 0, ActualWidth), ReadNumber(message, "y", 0, 0, ActualHeight)));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { AppService.DebugLog("review message: " + ex.Message); }
    }

    private static double ReadNumber(JsonElement root, string name, double fallback, double min, double max)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? Math.Clamp(number, min, max) : fallback;
    private static string ReadEase(JsonElement root, string name, string fallback)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return fallback;
        var text = value.GetString();
        return text is "linear" or "out" or "in" or "inout" ? text : fallback;
    }
    private sealed record Preview(string Key, string Source, double Ratio, bool Protected, string Status, PhotoItem? Item, bool Placeholder, string Average);
}
