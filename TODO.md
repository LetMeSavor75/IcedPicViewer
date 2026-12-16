# IcedPicViewer 待办

## 避免 H.264 MKV 首次播放整文件 remux（SSD 写放大）

**记录时间**：2026-12-15
**状态**：已完成（未发布/未推送）

### 已实现

- 实测 Win11（YFV1）上 Media Foundation 可直接打开 H.264 MKV（1920×1080，Opus 音轨）：`MediaOpened` 成功、正常播放、Seek 到 1:01 正常（用独立 `MediaPlayer` probe 验证）。
- 播放流程改为 **MKV 先直读、失败再 remux 回退**：
  - `ViewerViewModel.PlayAsync`：`.mkv` 先走 `GetPlaybackFilePathAsync(remuxIfNeeded: false)`，松散文件零写盘；归档条目只做一次必要解压。
  - 直读触发 `MediaFailed` 时，`HandleMediaFailedOnUiThread` 异步释放失败播放器并调用 `RemuxPlaybackFileAsync` 回退 MP4，再尝试启动新播放器；remux 也失败则按原逻辑尝试 LibVLC，最后才显示准备失败信息。
  - `MediaOpened` 后清除直读回退标记，后续播放中错误不再被误当作容器不支持。
  - 松散文件 remux 结果继续进入会话 LRU 缓存（4 条 / 4 GB），重播优先命中缓存，不重复写盘。
- `VideoMetadataService` 新增 `TryGetCachedRemuxedPath` / `RemuxPlaybackFileAsync`，并将松散的 remux 逻辑抽成 `RemuxLooseToMp4Async`；归档条目复用 `RemuxExtractedToTempAsync`。

### 验证

- 松散 H.264 MKV（D:\MV 样本复制到临时目录）：保存 `TempVideo` 为空，播放器正常启动，无 `crash.log`。
- 归档内 H.264 MKV（zip 条目）：播放期间 `TempVideo` 只有一次解压出的 `.mkv`（无 `.mp4` 再封装写入），关闭后清理。
- 强制直读失败样本（FLV 内容伪装 `.mkv`，probe 确认 MF 返回 `SourceNotSupported`）：自动 remux 出 18.6 MB MP4 并正常播放；重播复用同一缓存文件；退出清理。
- 构建：Release solution 0 warnings / 0 errors；Debug WinUI 0 warnings / 0 errors；Core 测试 218/218。

### 后续可选

- `.mov` / `.avi` 等其他非 MP4 容器目前仍直接 remux；可同样验证直读收益后再扩展。
- 归档内非直读/直读失败视频仍会「先解压写临时文件，再 remux 写临时 MP4」双写；若后续需要消除，可让缩略图/播放复用同一次解压的临时文件。
- 若目标机器 MF 不能直读 MKV，每次新文件首次播放会先等 `MediaFailed` 再 remux；可按需考虑记录「该机器 MKV 直读失败」避免重复探测。

### 相关文件

- `src/IcedPicViewer.WinUI/Services/Implementations/VideoMetadataService.cs`：`NeedsRemuxToMp4`、`GetPlaybackFilePathAsync`、`TryGetCachedRemuxedPath`、`RemuxPlaybackFileAsync`、`RemuxLooseToMp4Async`、`RemuxExtractedToTempAsync`、`_remuxCache`。
- `src/IcedPicViewer.WinUI/Services/Interfaces/IVideoMetadataService.cs`。
- `src/IcedPicViewer.WinUI/ViewModels/ViewerViewModel.cs`：`PlayAsync`、`TryStartMediaPlayerAsync`、`FallbackDirectPlaybackToRemuxAsync`、`HandleMediaFailedOnUiThread`、`OnMediaPlayerOpened`、`DisposeMediaPlayerOffThreadAsync`。
- `src/IcedPicViewer.WinUI/Services/VlcPlaybackService.cs`、`VlcImageSurface`：LibVLC 软渲染回退路径。
