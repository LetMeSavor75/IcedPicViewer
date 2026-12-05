// Copyright (c) IcedPicViewer. All rights reserved.

using System.Collections.Generic;

namespace IcedPicViewer.Core.Text;

/// <summary>
/// Shared user-visible Chinese copy for the WinUI shell (dialogs + chrome).
/// Status bar uses <see cref="GalleryStatusFormatter"/> (also Chinese).
/// </summary>
public static class UiCopy
{
    // ── Buttons / common ─────────────────────────────────────────────
    public const string Ok = "确定";
    public const string Cancel = "取消";
    public const string GotIt = "知道了";
    public const string Delete = "删除";
    public const string Save = "保存";
    public const string SaveAs = "另存为...";
    public const string SaveAsTitle = "另存为";
    public const string SaveAsFileType = "当前格式";
    public const string SaveAsFailedTitle = "无法另存为";
    public const string ClearCache = "清理缓存";
    public const string ClearCacheTitle = "清理缩略图缓存";
    public const string CacheStatsUnavailable = "（无法读取缓存统计）";
    public const string OpenFolder = "打开文件夹";
    public const string OpenFile = "打开文件";
    public const string CloseFolder = "关闭目录";
    public const string FilterLabel = "筛选";
    public const string SortLabel = "排序";
    public const string SearchPlaceholder = "查找（支持 * 和 ?）";
    public const string SortAscending = "正序";
    public const string SortDescending = "倒序";
    public const string Refresh = "刷新";
    public const string LoadMore = "加载更多";
    public const string Slideshow = "幻灯片";
    public const string Fullscreen = "全屏";
    public const string ExitFullscreen = "退出全屏";
    public const string FullscreenTooltip = "全屏 (F11)";
    public const string ExitFullscreenTooltip = "退出全屏 (F11)";
    public const string About = "关于";
    public const string Close = "关闭";
    public const string RevealInFolder = "打开文件位置";
    public const string Fit = "适应";
    public const string FitOneToOne = "1:1";
    public const string FitToggle = "适应 / 1:1";
    public const string Loop = "循环";
    public const string Shuffle = "随机";
    public const string Interval = "间隔";
    public const string SecondsSuffix = "秒";
    public const string Location = "位置";
    public const string Volume = "音量";
    public const string Mute = "静音";
    public const string Unmute = "取消静音";
    public const string Play = "播放";
    public const string Pause = "暂停";
    public const string StopSlideshow = "停止幻灯片";
    public const string SelectFolderHint = "选择文件夹开始浏览";
    public const string UnknownSize = "未知";
    public const string FileNotFound = "找不到文件";
    public const string NotFoundPrefix = "未找到：";
    public const string UnknownError = "未知错误";
    public const string ArchiveUnsupportedOrCorrupt = "不支持或已损坏的压缩包";
    public const string ArchiveFileMissing = "文件不存在";
    public const string ArchiveIoError = "读写错误";
    public const string ArchiveAccessDenied = "无访问权限";
    public const string ArchiveUnsupportedFormat = "不支持的压缩格式";
    public const string LibVlcUnavailable =
        "LibVLC 不可用（VideoLAN.LibVLC.Windows 未正确加载）。无法播放此编码格式。";
    public static string LibVlcOpenFailed(string path)
        => $"LibVLC 无法打开：{path}";

    // ── Empty states (gallery center panel) ──────────────────────────
    // Buttons only — the empty state draws no title / hint text.
    public const string ClearFiltersButton = "清除筛选";

    // ── Viewer chrome / shortcuts ────────────────────────────────────
    public const string Previous = "上一张";
    public const string Next = "下一张";
    public const string RefreshTooltip = "刷新 (F5)";
    public const string FitToggleTooltip = "适应 / 1:1 切换";
    public const string PlayTooltip = "播放 (Space)";
    public const string PlayPauseTooltip = "播放 / 暂停 (Space)";
    public const string PreparingVideo = "正在准备播放...";
    public const string Copy = "复制";
    public const string Copied = "已复制";
    public const string CopyErrorTooltip = "复制错误信息";
    public const string SearchTooltip = "按文件名查找；支持 * 和 ? 通配符";
    public const string BackfillTooltip = "后台生成缩略图进度";
    public const string RevealInFolderTooltip = "在文件资源管理器中显示该文件";

    // ── 筛选 / 排序 选项与组合提示 ───────────────────────────────────
    public const string FilterAll = "全部";
    public const string FilterImages = "图片";
    public const string FilterVideos = "视频";
    public const string SortByName = "名称";
    public const string SortByDate = "日期";
    public const string SortBySize = "大小";
    public const string SortByExtension = "扩展名";

    /// <summary>ComboBox.ItemsSource 用；顺序与 MediaFilter 的整数值一致。</summary>
    public static IReadOnlyList<string> FilterOptions { get; } =
        new[] { FilterAll, FilterImages, FilterVideos };

    /// <summary>ComboBox.ItemsSource 用；顺序与 MediaSortKey 的整数值一致。</summary>
    public static IReadOnlyList<string> SortOptions { get; } =
        new[] { SortByName, SortByDate, SortBySize, SortByExtension };

    public static string FilterTooltip => $"{FilterLabel}：{string.Join(" / ", FilterOptions)}";

    public static string SortTooltip => $"{SortLabel}：{string.Join(" / ", SortOptions)}";

    public static string SortDirectionTooltip => $"{SortAscending} / {SortDescending}";

    // ── Dialogs ──────────────────────────────────────────────────────
    public const string CannotDeleteTitle = "无法删除";
    public const string ConfirmDeleteTitle = "确认删除";

    public static string ArchiveDeleteMessage(string itemName, string archiveFileName)
        => $"压缩包内的媒体 \"{itemName}\" 不支持删除。\n\n" +
           $"如需删除，请在文件资源管理器中处理整个压缩包（{archiveFileName}）。";

    public static string ArchiveDeleteMessageSimple()
        => "压缩包内的媒体不能从本应用删除。请在资源管理器中处理整个压缩包。";

    public static string PermanentDeleteConfirm(string itemName)
        => $"确定要永久删除 \"{itemName}\" 吗？此操作无法撤销。";

    public static string SaveAsFailedMessage(string itemName, string error)
        => $"保存 \"{itemName}\" 失败。\n\n{error}";

    public static string NetworkPermanentDeleteConfirm(string path)
        => $"网络路径文件将永久删除，无法进回收站：\n{path}\n\n确定删除？";

    /// <summary>
    /// Confirmation for the About page's "clear cache" button. Spells out how
    /// much is about to be deleted and that the originals are untouched — the
    /// thumbnails are regenerated on the next open.
    /// </summary>
    public static string ClearCacheConfirm(int entryCount, long totalBytes)
        => $"将删除已生成的 {entryCount} 个缩略图（{MediaDisplay.FormatDataSize(totalBytes)}）。\n\n" +
           "原始文件不受影响；下次打开目录时会重新生成。";
}
