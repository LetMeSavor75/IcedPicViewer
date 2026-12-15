# IcedPicViewer 待办

## 避免 H.264 MKV 首次播放整文件 remux（SSD 写放大）

**记录时间**：2026-12-15（v0.30.0 / `0437280`）  
**状态**：未开始，待换机继续

### 问题

当前播放主链路是 WinUI `MediaPlayerElement` → `Windows.Media.Playback.MediaPlayer` → 系统 Media Foundation。
`VideoMetadataService.NeedsRemuxToMp4` 按扩展名一刀切：只有 `.mp4` / `.m4v` 直读，`.mkv` 等全部先由 FFmpeg 流拷贝 remux 成临时 MP4 再交给 MediaPlayer。

- H.264 码流本身 MF 能硬解，问题在 MKV 容器；但当前没有探测系统 MF 是否实际能读 `.mkv`。
- 松散 `.mkv` 首次播放：完整读一遍源文件 + 往 `<exe>\Data\TempVideo\` 写一遍同体积 MP4。
- 归档内 `.mkv`：先解压写一遍原文件，再 remux 写一遍 MP4，约 **2 倍全文件写入**。
- remux 缓存只在本次进程内有效（最多 4 条 / 4 GB，退出/下次启动清理），重看会重复写盘。
- 对 SSD 寿命的绝对影响通常不大，但这是可避免的整文件写放大，还占临时空间并拖慢首次起播。

### 下一步（按优先级）

1. **先实机验证 MF 能否直接播放 H.264 MKV**
   - YFV1 本机 `D:\MV` 有可用 H.264 MKV 样本；换机后需另备样本。
   - 测试 `MediaPlayer` 直接打开 `.mkv`：能否 `MediaOpened`、正常播放/Seek、是否走硬解。
   - 若可行：把 `.mkv` 改为「先直读，`MediaFailed` / `SourceNotSupported` 再 remux 回退」，保留原生控制条与硬解；需要处理异步失败回退与竞态。

2. **若 MF 确实不能直读：MKV 改走 LibVLC 直读**
   - LibVLC 原生支持 MKV，不需要临时文件，零 SSD 写入。
   - 代价：当前 `VlcImageSurface` 是软件帧上传，需实测 1080p/4K H.264 的 CPU、帧率与切图/关闭耗时。
   - 若性能可接受，可让 `.mkv` 直接走 LibVLC（或提供选项）；代价是自定义控制条/Seek 体验与 MF 路径不同。
   - 想同时要硬解 + 零写盘，需要给 LibVLC 做 GPU 直出 / HWND `VideoView`，改动较大且与 XAML overlay 架构冲突（此前已刻意避开）。

3. **remux 仅保留为兜底，减少重复写盘**
   - 归档视频：让缩略图阶段/播放阶段复用同一次解压出的临时文件，避免「解压 + remux」双写（同时避免重复解压——这也是之前列出的归档视频优化项）。
   - 如仍需 remux，再评估跨会话持久 remux 缓存/预 remux 进度；但都只是减少重复写，不能消除首次写入。

### 相关文件

- `src/IcedPicViewer.WinUI/Services/Implementations/VideoMetadataService.cs`：`NeedsRemuxToMp4`、`GetPlaybackFilePathAsync`、`RemuxToMp4`、`_remuxCache`、临时文件清理。
- `src/IcedPicViewer.WinUI/ViewModels/ViewerViewModel.cs`：`PlayAsync`、`PreferLibVlcPlayback`、`PlayWithVlcAsync`。
- `src/IcedPicViewer.WinUI/Services/VlcPlaybackService.cs`、`VlcImageSurface`：LibVLC 软渲染回退路径。
- `src/IcedPicViewer.WinUI/Services/Implementations/VideoMetadataService.cs` 启动时清理 `Data\TempVideo\ipv-video-*`。
