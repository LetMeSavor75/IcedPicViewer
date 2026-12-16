# IcedPicViewer 待办

## 避免 H.264 MKV 首次播放整文件 remux（SSD 写放大）

**记录时间**：2026-12-15
**状态**：已完成（随 v0.31.0 发布）

### 已实现

- 实测 Win11（YFV1）上 Media Foundation 可直接打开 H.264 MKV / MOV / AVI：`MediaOpened` 成功、正常播放、Seek 正常（独立 `MediaPlayer` probe；MKV 还验证了 1920×1080 + Opus 长样本）。
- 播放流程改为 **`.mkv` / `.mov` / `.avi` 先直读、失败再 remux 回退**：
  - `ViewerViewModel.PlayAsync` 先走 `GetPlaybackFilePathAsync(remuxIfNeeded: false)`，松散文件零写盘；归档条目只做一次必要解压。
  - 直读触发 `MediaFailed` 时，`HandleMediaFailedOnUiThread` 异步释放失败播放器并调用 `RemuxPlaybackFileAsync` 回退 MP4，再尝试启动新播放器；remux 也失败则按原逻辑尝试 LibVLC，最后才显示准备失败信息。
  - `MediaOpened` 后清除直读回退标记，后续播放中错误不再被误当作容器不支持。
  - 松散文件 remux 结果继续进入会话 LRU 缓存（4 条 / 4 GB），重播优先命中缓存，不重复写盘。
- `VideoMetadataService` 新增 `TryGetCachedRemuxedPath` / `RemuxPlaybackFileAsync`，并将松散的 remux 逻辑抽成 `RemuxLooseToMp4Async`；归档条目复用 `RemuxExtractedToTempAsync`。
- **归档视频解压缓存**：metadata / thumbnail / playback 共用同一份解压临时文件（按 `MediaRef` + 归档 size/mtime 校验），租约计数 + 4 条 / 4 GB LRU；Core 新增 `VideoFrameExtractor.ExtractFromFileAsync` 供 WinUI 从已解压文件抽帧；重播不再二次解压，退出 `Dispose` 清理。

### 验证

- 松散 H.264 MKV（D:\MV 样本复制到临时目录）：`TempVideo` 为空，播放器正常启动，无 `crash.log`。
- 松散 `.mov` / `.avi`（8 秒 H.264 样本）：直接播放期间 `TempVideo` 为空。
- 归档内 H.264 MKV（zip 条目）：打开文件夹生成缩略图时只解压出一份 `.mkv`；播放期间仍复用同一路径（无 `.mp4`、无第二份解压）；返回图库再点播放仍复用同一文件；退出清理。
- 强制直读失败样本（FLV 内容伪装 `.mkv`，probe 确认 MF 返回 `SourceNotSupported`）：自动 remux 出 18.6 MB MP4 并正常播放；重播复用同一缓存文件；退出清理。
- 构建：Release solution 0 warnings / 0 errors；Debug WinUI 0 warnings / 0 errors；Core 测试 219/219。

### 后续可选

- 归档内强制 remux 时仍会「解压一份（现缓存复用）+ remux 写一份临时 MP4」；当前已避免重复解压，若后续要连 remux 输出也按归档条目缓存可再扩展。
- 若目标机器 MF 不能直读这些容器，每次新文件首次播放会先等 `MediaFailed` 再 remux；可按需考虑记录「该机器直读失败」避免重复探测。

### 相关文件

- `src/IcedPicViewer.WinUI/Services/Implementations/VideoMetadataService.cs`：`NeedsRemuxToMp4`、`GetPlaybackFilePathAsync`、`TryGetCachedRemuxedPath`、`RemuxPlaybackFileAsync`、`RemuxLooseToMp4Async`、`RemuxExtractedToTempAsync`、`_remuxCache`。
- `src/IcedPicViewer.WinUI/Services/Interfaces/IVideoMetadataService.cs`。
- `src/IcedPicViewer.WinUI/ViewModels/ViewerViewModel.cs`：`PlayAsync`、`TryStartMediaPlayerAsync`、`FallbackDirectPlaybackToRemuxAsync`、`HandleMediaFailedOnUiThread`、`OnMediaPlayerOpened`、`DisposeMediaPlayerOffThreadAsync`。
- `src/IcedPicViewer.WinUI/Services/VlcPlaybackService.cs`、`VlcImageSurface`：LibVLC 软渲染回退路径。
