using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gallery.Services;

/// <summary>
/// 用户设置，读写 <c>%APPDATA%\Gallery\settings.json</c>。
/// 键集与 galleryold <c>app/config.py:Settings</c> 一致（galleryold 可直接读回）。
/// 新增约定：关窗默认询问，记住选择后由 <c>minimize_to_tray</c> 决定是否收托盘。
/// </summary>
/// <remarks>
/// galleryold 兼容键（当前版本不读写，保留只为旧配置原样回读）：
/// auto_archive、notify_exceptions、auto_open_review、review_poll_seconds、
/// inbox_root、inbox_folder、readonly_index、setup_completed、button_height、
/// settings_section、nsfw_model_signature。
/// </remarks>
public sealed class AppSettings
{
    public bool check_updates_on_start { get; set; } = true;
    public string pending_update_version { get; set; } = "";
    public string skipped_update_version { get; set; } = "";
    public List<string> created_folders { get; set; } = [];
    public List<string> roots { get; set; } = [];
    public string sort_key { get; set; } = "added";
    public bool sort_desc { get; set; } = true;
    public string review_card_size { get; set; } = "medium";
    public string tag_filter_mode { get; set; } = "or";
    // galleryold 语义：缩略图目标行高。默认取 280（= 图库“中等”档的河流布局目标行高），
    // 与迁移前的默认尺寸一致；旧配置里的 160 仍按“小”档还原。
    public int thumbbar_size { get; set; } = 280;
    public Dictionary<string, JsonElement> layout_options { get; set; } = [];
    public int button_height { get; set; } = 40;
    public string gallery_mode { get; set; } = "justified";
    public string media_filter { get; set; } = "all";   // all | photos | videos（图库筛选器落盘）
    public bool sidebar_collapsed { get; set; }
    public int sidebar_width { get; set; } = 280;
    // 独立查看窗口的上次位置与尺寸；纯查看进程只读这一份设置，不碰图库数据。
    public double viewer_width { get; set; }
    public double viewer_height { get; set; }
    public int viewer_x { get; set; }
    public int viewer_y { get; set; }
    public bool viewer_info_pane { get; set; }
    public bool recursive { get; set; } = true;
    public string open_mode { get; set; } = "default";
    public string open_custom_exe { get; set; } = "";
    /// <summary>导入自动识别后要写入的标签类型；只影响待审核记录。</summary>
    public bool import_tag_character { get; set; } = true;
    public bool import_tag_work { get; set; } = true;
    public bool import_tag_kind { get; set; } = true;
    public bool import_tag_rating { get; set; } = true;
    /// <summary>重新识别主动扫描时要写入的标签类型；默认只写分级，保持旧行为。</summary>
    public bool rescan_tag_character { get; set; }
    public bool rescan_tag_work { get; set; }
    public bool rescan_tag_kind { get; set; }
    /// <summary>重新识别时是否覆盖已有角色/作品/类型；默认只补空和追加。</summary>
    public bool rescan_overwrite_tags { get; set; }
    public bool hide_sidecar { get; set; } = true;
    public bool watch_filesystem { get; set; } = true;
    public int thumb_quality { get; set; } = 82;
    public string inbox_root { get; set; } = "";
    public string inbox_folder { get; set; } = "_inbox";
    public bool bridge_enabled { get; set; }
    public int bridge_port { get; set; } = 47821;
    public string bridge_token { get; set; } = "";
    public string kind_whitelist_path { get; set; } = "";
    public bool auto_open_review { get; set; }
    public int review_poll_seconds { get; set; } = 5;
    public bool blur_nsfw { get; set; } = true;
    /// <summary>统一 PixAI v1.0 模型目录；沿用旧配置键，需要 model.onnx + config.json。</summary>
    public string nsfw_model_dir { get; set; } = "";
    /// <summary>识别执行设备：auto（先用 GPU，不可用回退 CPU）/ cpu / gpu。</summary>
    public string nsfw_device { get; set; } = "auto";
    /// <summary>重新识别的「分级」标签勾选；沿用旧键，默认写入 SFW/NSFW。</summary>
    public bool auto_nsfw_tag { get; set; } = true;
    /// <summary>待审核图片自动补模型角色/作品/类型标签；只补空缺，不覆盖已有标签。</summary>
    public bool auto_model_tags { get; set; }
    public string nsfw_model_signature { get; set; } = "";
    public string nsfw_display { get; set; } = "normal";
    public int nsfw_blur_strength { get; set; } = 100;
    public bool readonly_index { get; set; } = true;
    public bool sidecar_enabled { get; set; } = true;
    public bool ask_on_close { get; set; } = true;
    public bool minimize_to_tray { get; set; } = true;
    public string theme { get; set; } = "system";
    public string settings_section { get; set; } = "general";
    public bool auto_archive { get; set; } = true;
    public bool start_at_login { get; set; }
    public bool notify_exceptions { get; set; } = true;
    public bool notify_new_images { get; set; } = true;
    /// <summary>详情面板显示作者评论（Danbooru 帖子的作者说明）；关掉后整块不出现。</summary>
    public bool show_author_commentary { get; set; } = true;
    public bool setup_completed { get; set; }

    /// <summary>上次归档用的根目录与子目录（映射记忆，下次默认带上）。</summary>
    public string archive_root { get; set; } = "";
    public string archive_sub { get; set; } = "";

    /// <summary>归档时按标签自动算「作品/画师」两级目录（关掉则用 archive_root + archive_sub 那一个固定目录）。</summary>
    public bool archive_auto_by_tags { get; set; }

    /// <summary>清理历史时的默认保留天数；0 = 永久保留（不清理）。</summary>
    public int history_keep_days { get; set; }

    /// <summary>搜索框历史，新的在前，去重后最多 20 条。</summary>
    public List<string> search_history { get; set; } = [];

    /// <summary>是否记录并显示搜索历史（默认开）。关掉只停用，不清空已有记录。</summary>
    public bool search_history_enabled { get; set; } = true;
}

public sealed class AppPaths
{
#if GALLERY_DEVELOPMENT
    /// <summary>测试沙箱重定向（--dataroot）；null = 用户真实数据目录。</summary>
    public static string? Sandbox { get; set; }

#endif

    public static string AppDataDir { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Gallery");
    public static string LocalDataDir { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gallery");
    public static string SettingsPath => Path.Combine(AppDataDir, "settings.json");
    public static string FolderMapPath => Path.Combine(AppDataDir, "folder_map.json");
    public static string KindWhitelistPath => Path.Combine(AppDataDir, "kind_whitelist.json");
    public static string DbPath => Path.Combine(LocalDataDir, "library.db");
    public static string ThumbCacheDir => Path.Combine(LocalDataDir, "thumbs");

#if GALLERY_DEVELOPMENT
    /// <summary>重定向到沙箱目录（真实数据零接触）。须在任何使用前调用。</summary>
    public static void ApplySandbox(string dir)
    {
        Sandbox = dir;
        AppDataDir = Path.Combine(dir, "config");
        LocalDataDir = Path.Combine(dir, "local");
    }

#endif

    public static void EnsureDirs()
    {
        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(LocalDataDir);
    }
}

/// <summary>settings.json / folder_map.json / kind_whitelist.json 读写。</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public AppSettings Settings { get; private set; } = new();

    public event Action? Changed;

    public void Load()
    {
        AppPaths.EnsureDirs();
        try
        {
            if (File.Exists(AppPaths.SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(AppPaths.SettingsPath));
                if (loaded is not null) Settings = loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 读取失败保持默认值，不阻塞启动
        }
        Normalize();
    }

    public void Save()
    {
        Normalize();
        var tmp = AppPaths.SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, JsonOpts));
        File.Move(tmp, AppPaths.SettingsPath, overwrite: true);
        Changed?.Invoke();
    }

    private void Normalize()
    {
        var s = Settings;
        if (s.open_mode == "photos") s.open_mode = "default";
        s.nsfw_blur_strength = Math.Clamp(s.nsfw_blur_strength, 0, 100);
        s.settings_section = s.settings_section is "general" or "library" or "archive" or "tags" or "sensitive" or "connection"
            ? s.settings_section : "general";
        s.sort_key = SortKeys.IsValid(s.sort_key) ? s.sort_key : "name";
        s.review_card_size = s.review_card_size is "small" or "large" or "xlarge" ? s.review_card_size : "medium";
        s.tag_filter_mode = s.tag_filter_mode is "or" or "and" ? s.tag_filter_mode : "or";
        s.sidebar_width = Math.Clamp(s.sidebar_width, 180, 500);
        s.thumbbar_size = Math.Clamp(s.thumbbar_size, 64, 512);
        s.gallery_mode = s.gallery_mode is "square" or "justified" ? s.gallery_mode : "justified";
        s.media_filter = s.media_filter is "photos" or "videos" or "all" ? s.media_filter : "all";
        s.history_keep_days = Math.Clamp(s.history_keep_days, 0, 3650);
        s.search_history = (s.search_history ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(SearchHistory.Limit).ToList();
        s.created_folders = s.created_folders.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p).Distinct().ToList();
        s.roots = s.roots.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => FileIdentity.PathKey(p) is { } k ? Path.GetFullPath(p) : p)
            .Distinct(new PathKeyComparer()).ToList();
    }

    private sealed class PathKeyComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) =>
            FileIdentity.PathKey(x ?? "") == FileIdentity.PathKey(y ?? "");
        public int GetHashCode(string obj) => FileIdentity.PathKey(obj).GetHashCode();
    }
}

public static class SortKeys
{
    // 星级暂时没有打星入口，先不提供这个排序键；旧配置里的 rating 会回落到 name。
    public static readonly string[] All =
        ["name", "modified", "taken", "created", "added", "size", "random", "tag_character", "tag_kind", "tag_work", "tag_artist"];

    public static bool IsValid(string key) => Array.IndexOf(All, key) >= 0;
}
