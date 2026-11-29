using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Gallery.Models;

namespace Gallery.Services;

internal static class PhotoDragSource
{
    internal const string DragImageIdsFormat = "Gallery.DragImageIds";

    internal static bool IsBlurBlocked(IReadOnlyList<PhotoItem> items, out string message)
    {
        message = "";
        if (AppService.Settings?.Settings.nsfw_display != "blur") return false;
        var blocked = items
            .Where(it => it.NeedsProtection)
            .Select(it => it.Name)
            .ToList();
        if (blocked.Count == 0) return false;
        message = $"敏感内容已模糊，不能拖出：{blocked[0]}" +
            (blocked.Count > 1 ? $" 等 {blocked.Count} 张" : "");
        return true;
    }

    internal static async Task StartAsync(UIElement source, PointerPoint start,
        IReadOnlyList<PhotoItem> items, Action<string> notify, Func<bool>? isCurrent = null)
    {
        var storageFiles = new List<Windows.Storage.StorageFile>();
        foreach (var it in items)
        {
            try
            {
                storageFiles.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(it.FullPath));
            }
            catch (Exception ex) when (ex is IOException or System.IO.FileNotFoundException
                or UnauthorizedAccessException)
            {
                notify($"{it.Name}：文件已不在原位，无法拖出");
                return;
            }
        }

        // 模糊保护中拒绝拖出：拖出到资源管理器等于绕过遮罩看到原图
        if (IsBlurBlocked(items, out var blockedMessage))
        {
            notify(blockedMessage);
            return;
        }

        // 跟手缩略图（96px）而不是整张卡片，避免拖动时挡住目标位置。
        var dragVisual = await BuildDragVisualAsync(items[0]);

        // StartDragAsync 使用 DragStarting 的数据包；局部创建的 DataPackage 不会交给系统。
        void OnDragStarting(UIElement sender, DragStartingEventArgs args)
        {
            args.AllowedOperations = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            args.Data.SetStorageItems(storageFiles);
            var dragIds = items.Where(it => it.ImageId > 0).Select(it => it.ImageId).Distinct().ToArray();
            if (dragIds.Length > 0)
                args.Data.SetData(DragImageIdsFormat, string.Join(",", dragIds));
            if (dragVisual is not null)
            {
                try
                {
                    args.DragUI.SetContentFromSoftwareBitmap(dragVisual,
                        new Windows.Foundation.Point(dragVisual.PixelWidth / 2.0, dragVisual.PixelHeight / 2.0));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                    or ObjectDisposedException)
                {
                    AppService.DebugLog("drag visual failed: " + ex.Message);
                }
            }
        }
        if (isCurrent is not null && !isCurrent())
        {
            dragVisual?.Dispose();
            return;
        }
        source.DragStarting += OnDragStarting;
        try { await source.StartDragAsync(start); }
        finally
        {
            source.DragStarting -= OnDragStarting;
            dragVisual?.Dispose();
        }
    }

    /// <summary>解码一张 96px 缩略图给系统拖拽层；失败时退回系统默认拖拽外观。</summary>
    private static async Task<SoftwareBitmap?> BuildDragVisualAsync(PhotoItem item)
    {
        try
        {
            var preview = await ImageLoader.LoadThumbnailAsync(item, 96, ImageLoader.BlurStrength(item),
                CancellationToken.None);
            if (preview is not WriteableBitmap bitmap) return null;
            return SoftwareBitmap.CreateCopyFromBuffer(bitmap.PixelBuffer, BitmapPixelFormat.Bgra8,
                bitmap.PixelWidth, bitmap.PixelHeight, BitmapAlphaMode.Premultiplied);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
            or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

}
