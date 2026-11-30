using System.Security.Cryptography;
using System.Text;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace Gallery.Services;

/// <summary>
/// 缩略图磁盘缓存，移植 galleryold <c>app/thumbs.py</c>。
/// 普通缩略图沿用路径、时间、大小与尺寸组成的缓存键；轻量档增加质量标识。
/// </summary>
public sealed class ThumbnailService
{
    public const int CacheEdge = 512;
    public const int CompactEdge = 144;
    private const int CompactQuality = 42;

    /// <summary>StorageFile.GetThumbnailAsync 的 requestedSize 上限；超过会抛 ArgumentException。</summary>
    public const int MaxVideoCoverEdge = 1600;

    private readonly string _dir;
    private readonly int _quality;
    private static readonly Configuration ThumbnailConfiguration = CreateConfiguration();

    private static Configuration CreateConfiguration()
    {
        var configuration = Configuration.Default.Clone();
        configuration.MaxDegreeOfParallelism = 1;
        return configuration;
    }

    public ThumbnailService(string cacheDir, int quality = 82)
    {
        _dir = cacheDir;
        _quality = quality;
        Directory.CreateDirectory(_dir);
    }

    public string Key(string src, double mtime, long size, int edge = CacheEdge, bool compact = false)
    {
        // Python: f"{os.path.normcase(str(src))}|{mtime:.9f}|{size}|{edge}"
        var raw = $"{FileIdentity.PathKey(src)}|{StoreService.Fmt(mtime)}|{size}|{edge}";
        if (compact) raw += $"|compact-{CompactQuality}";
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public string CachePath(string src, double mtime, long size, int edge = CacheEdge, bool compact = false)
    {
        var key = Key(src, mtime, size, edge, compact);
        return Path.Combine(_dir, key[..2], $"{key}.webp");
    }

    public string? Get(string src, double mtime, long size)
    {
        var p = CachePath(src, mtime, size);
        return File.Exists(p) ? p : null;
    }

    internal string ReviewCachePath(string src, double mtime, long size)
        => Path.ChangeExtension(CachePath(src, mtime, size, 256), ".review.webp");

    /// <summary>取缓存；缺失则生成。失败返回 null。</summary>
    public string? GetOrBuild(string src, double mtime, long size, int edge = CacheEdge, bool compact = false)
    {
        var dest = CachePath(src, mtime, size, edge, compact);
        if (File.Exists(dest)) return dest;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        byte[]? data = null;
        if (compact && Get(src, mtime, size) is { } standard)
            data = BuildThumbBytes(standard, edge, CompactQuality);
        data ??= BuildThumbBytes(src, edge, compact ? CompactQuality : _quality);
        if (data is null) return null;
        return WriteCache(dest, data);
    }

    /// <summary>批量审阅固定小图：已有应用缓存 → 系统缓存／内嵌图 → 从源文件生成。</summary>
    public async Task<string?> GetOrBuildReviewAsync(string src, double mtime, long size, CancellationToken token)
    {
        const int edge = 256;
        var dest = ReviewCachePath(src, mtime, size);
        if (File.Exists(dest)) return dest;
        var ordinary = CachePath(src, mtime, size, edge);
        if (File.Exists(ordinary)) return ordinary;
        if (Get(src, mtime, size) is { } standard) return standard;
        byte[]? data = null;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(src).AsTask(token);
            using var thumbnail = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.PicturesView,
                edge, Windows.Storage.FileProperties.ThumbnailOptions.ReturnOnlyIfCached
                    | Windows.Storage.FileProperties.ThumbnailOptions.ResizeThumbnail).AsTask(token);
            if (thumbnail is { Size: > 0, Type: Windows.Storage.FileProperties.ThumbnailType.Image })
            {
                using var input = thumbnail.AsStreamForRead();
                data = BuildThumbBytes(input, edge, _quality);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            // 此来源不可用时按同一请求从原图生成，不另行重试。
        }
        token.ThrowIfCancellationRequested();
        data ??= BuildThumbBytes(src, edge, _quality);
        token.ThrowIfCancellationRequested();
        if (data is null) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        return WriteCache(dest, data);
    }

    internal static string? WriteCache(string dest, byte[] data)
    {
        var tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, dest, overwrite: true);
        }
        catch (IOException)
        {
            try { File.Delete(tmp); } catch (IOException) { }
            return null;
        }
        return dest;
    }

    /// <summary>
    /// 视频封面：取系统缩略图（VideosView）首帧，转 WebP 落同一套缓存。
    /// 失败返回 null，卡片显示占位图标；不会解 mp4 本体。
    /// </summary>
    public string? GetOrBuildVideo(string src, double mtime, long size, int edge = CacheEdge, bool compact = false)
    {
        // 卡片很大时上游会请求 2048/4096，但系统缩略图接口只接受 <=1600。
        edge = Math.Clamp(edge, 1, MaxVideoCoverEdge);
        var dest = CachePath(src, mtime, size, edge, compact);
        if (File.Exists(dest)) return dest;
        var data = BuildVideoCoverBytes(src, edge, compact ? CompactQuality : _quality);
        if (data is null) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, dest, overwrite: true);
        }
        catch (IOException)
        {
            try { File.Delete(tmp); } catch (IOException) { }
            return null;
        }
        return dest;
    }

    /// <summary>缓存超过上限时按修改时间删最旧。返回删除数。</summary>
    public int PruneOrphans(int maxFiles = 200_000)
    {
        var files = Directory.EnumerateFiles(_dir, "*.webp", SearchOption.AllDirectories)
            .Select(p => new FileInfo(p)).ToList();
        if (files.Count <= maxFiles) return 0;
        var removed = 0;
        foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc)
                     .Take(files.Count - maxFiles))
        {
            try { f.Delete(); removed++; } catch (IOException) { }
        }
        return removed;
    }

    /// <summary>缓存占用（文件数 / 字节），设置页展示用。</summary>
    public (int Files, long Bytes) Measure()
    {
        if (!Directory.Exists(_dir)) return (0, 0);
        var count = 0;
        long bytes = 0;
        foreach (var f in new DirectoryInfo(_dir).EnumerateFiles("*.webp", SearchOption.AllDirectories))
        {
            count++;
            bytes += f.Length;
        }
        return (count, bytes);
    }

    /// <summary>清空全部缓存（下次浏览按需重建）；返回删除数。文件被占用则跳过。</summary>
    public int Clear()
    {
        if (!Directory.Exists(_dir)) return 0;
        var removed = 0;
        foreach (var f in new DirectoryInfo(_dir).EnumerateFiles("*.webp", SearchOption.AllDirectories))
        {
            try { f.Delete(); removed++; } catch (IOException) { }
        }
        return removed;
    }

    private static byte[]? BuildVideoCoverBytes(string src, int edge, int quality)
    {
        try
        {
            // 缩略图接口是 WinRT 异步；调用方可能在 UI 线程，放到线程池等待避免死锁。
            using var thumb = Task.Run(() =>
            {
                var file = Windows.Storage.StorageFile.GetFileFromPathAsync(src)
                    .AsTask().GetAwaiter().GetResult();
                return file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.VideosView, (uint)edge,
                    Windows.Storage.FileProperties.ThumbnailOptions.ResizeThumbnail)
                    .AsTask().GetAwaiter().GetResult();
            }).GetAwaiter().GetResult();
            if (thumb is null || thumb.Size == 0) return null;

            using var stream = thumb.AsStreamForRead();
            using var image = SixLabors.ImageSharp.Image.Load(new DecoderOptions
            {
                Configuration = ThumbnailConfiguration,
                MaxFrames = 1,
            }, stream);
            if (image.Width > edge || image.Height > edge)
            {
                var scale = Math.Min((double)edge / image.Width, (double)edge / image.Height);
                var w = Math.Max(1, (int)Math.Round(image.Width * scale));
                var h = Math.Max(1, (int)Math.Round(image.Height * scale));
                image.Mutate(ctx => ctx.Resize(w, h, KnownResamplers.Lanczos3));
            }
            using var ms = new MemoryStream();
            image.SaveAsWebp(ms, new WebpEncoder
            {
                FileFormat = WebpFileFormatType.Lossy, Quality = quality, Method = WebpEncodingMethod.Level0,
            });
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException
            or SixLabors.ImageSharp.UnknownImageFormatException
            or SixLabors.ImageSharp.InvalidImageContentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 对应 build_thumb_bytes：EXIF 转正 → 等比缩到 edge 内 → WebP。
    /// </summary>
    public static byte[]? BuildThumbBytes(string src, int edge, int quality)
    {
        try
        {
            using var input = File.OpenRead(src);
            return BuildThumbBytes(input, edge, quality);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static byte[]? BuildThumbBytes(Stream input, int edge, int quality)
    {
        try
        {
            using var image = SixLabors.ImageSharp.Image.Load(new DecoderOptions
            {
                Configuration = ThumbnailConfiguration,
                TargetSize = new Size(edge * 2, edge * 2),
                MaxFrames = 1,
            }, input);
            image.Mutate(ctx => ctx.AutoOrient());
            if (image.Width > edge || image.Height > edge)
            {
                var scale = Math.Min((double)edge / image.Width, (double)edge / image.Height);
                var w = Math.Max(1, (int)Math.Round(image.Width * scale));
                var h = Math.Max(1, (int)Math.Round(image.Height * scale));
                image.Mutate(ctx => ctx.Resize(w, h, KnownResamplers.Lanczos3));
            }
            using var ms = new MemoryStream();
            image.SaveAsWebp(ms, new WebpEncoder
            {
                FileFormat = WebpFileFormatType.Lossy, Quality = quality, Method = WebpEncodingMethod.Level0,
            });
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or SixLabors.ImageSharp.UnknownImageFormatException
            or SixLabors.ImageSharp.InvalidImageContentException)
        {
            return null;
        }
    }
}
