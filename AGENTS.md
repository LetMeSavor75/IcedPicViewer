# AI 协作指南 — IcedPicViewer

> **目标**：高效交付高质量代码。规则要实用，不是为约束而约束。

## 项目背景

本地媒体浏览器（图片 + 视频 + 压缩包展平）。

**Core（共享逻辑库）+ WinUI（Windows 原生壳）双工程**：本项目专注 Windows；Core 承载全部共享逻辑（不引用 WinUI / 平台图形），WinUI 是唯一产品入口。Core 与 WinUI 同级维护——不存在「谁只是附属」的说法。

| 路径 | 角色 |
|------|------|
| `src/IcedPicViewer.Core` | 共享逻辑库（`net11.0`，不引用 WinUI）：模型/设置、`MediaCatalog`、`ArchiveHelper`、`DirectoryScanner`、`VideoFrameExtractor`、`IShellService` 等。被 WinUI 引用 |
| `src/IcedPicViewer.WinUI` | Windows 原生 UI（WinUI 3 + WASDK 2.7，.NET 11，unpackaged，**x64 only**）：图库/查看器、`MediaPlayerElement` 播放、幻灯片、全屏 chrome、`WH_KEYBOARD` 键盘、DI Hosting |
| `tests/IcedPicViewer.Core.Tests` | Core 的 xUnit 测试（只引 Core）。已进 `IcedPicViewer.slnx` |
| FFmpeg | **二进制不进 git**。`tools/Fetch-FFmpegNatives.ps1 -Rid win-x64` → `src/native/ffmpeg/win-x64/`；构建时 `CopyFFmpegDllsToOutDir` 拷到输出根（即包安装根，`LoadLibrary` 不搜子目录）。运行时：`IPV_FFMPEG_ROOT` → 输出根 → `runtimes\win-x64\native` → `native`（Windows 专用；无跨平台分支）。`FFmpegBootstrap` 成功后 `av_log_set_level(AV_LOG_ERROR)`。**声明的 soname 单一来源** = WinUI csproj 的 `<FFmpegExpectedSonames>`（`avutil-61` 那一串）：升级 FFmpeg 时 Core/WinUI **两处 `FFmpeg.AutoGen` 必须同版本**，再同步该属性并重跑 fetch 脚本（脚本解析同一属性做自己的守卫）。构建期比对实际 DLL：整套缺失报 `IPV001`，**版本不符/缺项报 `IPV002`（按项点名 + 给命令）**——旧版本 DLL 留在目录里不会报错，只会让视频封面静默消失 |
| 视频播放 | `MediaPlayerElement` + 系统编解码；部分容器 FFmpeg remux（`VideoMetadataService`）；LibVLC 软渲染回退（`VlcImageSurface`，无 HWND VideoView） |

- **MasonryPanel**：默认 **3 列铺满**，非虚拟化，勿擅自改成虚拟化列表。
- **混合加载**：边扫边灌到 200 停 → Load More / 滚底再灌。
- **不**自动恢复上次打开的文件夹。
- **VM 布局**：`GalleryViewModel` + `ViewerViewModel` + 页 `ViewerView`；项 `MediaItem`:`IMediaEntry`（`ImageItem`/`VideoItem`）；加载 `IMediaLoader`/`MediaLoader`。
- CommunityToolkit.Mvvm。
- 改共享行为动 **Core**，并确认 **WinUI** 仍符合下方契约；改壳特有交互只动 WinUI。反对过度设计。

## 构建与运行

### Core

```powershell
dotnet build src/IcedPicViewer.Core/IcedPicViewer.Core.csproj -c Debug
dotnet test tests/IcedPicViewer.Core.Tests/IcedPicViewer.Core.Tests.csproj -c Debug
```

改 scanner / archive / settings / catalog / layout / FFmpeg 抽帧等：build + 测试绿。

### WinUI（Windows x64）

```powershell
# 视频 FFmpeg DLL（不进 git；缺了 IPV001 警告、版本不符 IPV002 警告，警告里带本命令）
./tools/Fetch-FFmpegNatives.ps1 -Rid win-x64

$Platform = 'x64'
dotnet build src/IcedPicViewer.WinUI/IcedPicViewer.csproj -c Debug -p:Platform=$Platform

# Debug 手动启动（无脚本）
dotnet run --project src/IcedPicViewer.WinUI/IcedPicViewer.csproj -c Debug -p:Platform=$Platform
# 发布 = Release 构建 + 部署 + 开始菜单快捷方式 + 启动
# 评估性能 / 真实吞吐时必须用 Release：Runtime Async 等优化依赖 JIT fast path，Debug 不做优化
./tools/run-release.ps1
```

- 前置：.NET 11 runtime + **Windows App Runtime 2.7**。应用是 unpackaged，不需要开发者模式或包身份。`-p:Platform=x64` 不可省。
- WASDK **2.7.x** ↔ 目标机 Windows App Runtime **2.7**（unpackaged 由 bootstrapper 解析 framework package；Runtime 版本更低会启动失败）。
- 目标框架 **`net11.0-windows10.0.26100.0`**（SDK 版本由仓库根 `global.json` 固定）。**不要**给 `Microsoft.Extensions.Caching.Abstractions` / `Configuration.Abstractions` / `DependencyInjection.Abstractions` / `Diagnostics.Abstractions` / `FileProviders.Abstractions` / `Hosting.Abstractions` / `Logging.Abstractions` / `Options` / `Primitives` 加 `PackageReference`——.NET 11 起这 9 个已在共享框架内，显式引用会 `NU1510`，且版本错配会在运行期抛 `MissingMethodException`。`Microsoft.Extensions.Hosting` 仍需显式引用，版本必须与共享框架同号（当前 `11.0.0`，GA）。
- 部署目录里的 `IcedPicViewer.exe` 可以直接双击启动；Debug 用 `dotnet run`，发布用 `run-release.ps1`。
- 平台固定 **x64**（`Platform=x64`）；solution 里 WinUI 仅映射 x64。
- **发布 = `run-release.ps1`**：Release 构建 → 复制到 `%USERPROFILE%\App\IcedPicViewer`（保留 `Data`）→ 开始菜单快捷方式 → 启动。不做 MSIX 打包。脚本检测到缺失 FFmpeg natives 会自动调用 `tools/Fetch-FFmpegNatives.ps1` 补齐。
- 窗口标题/关于页统一显示 `v<Version> · <Debug|Release> · <短哈希> · <yyyy-MM-dd HH:mm>`；由 `BuildInfo.cs` 从程序集元数据读取，两项目同形，不要手写字符串。
- **CI**：`.github/workflows/ci.yml` 在 push `master` / PR 上跑 `windows-latest`：Release solution（x64）构建 + Core 测试；缓存 NuGet 与 `src/native/ffmpeg/win-x64`（键含 WinUI csproj 的 `FFmpegExpectedSonames`）。改构建/测试命令时同步 workflow。

#### 数据与持久化

- 全部可变状态（`settings.json`、`window_settings.txt`、`crash.log`、`TempVideo\`、`ThumbCache\`、`ScanCache\` 等）都在 **`<exe>\Data`**。首次启动会把旧 `%LOCALAPPDATA%\IcedPicViewer` 的 `settings.json` / `window_settings.txt` 复制过来（缓存不迁，旧目录不删，`.migrated-from-localappdata` 标记保证只迁一次）。
- **新增任何持久化路径必须走 Core `AppDataPaths`**（`Root` / `SettingsFile` / `TempVideoDir` / `CrashLogFile`，或在其上 `Path.Combine`），不要再手写 `LocalApplicationData`。默认 `<exe>\Data`，可用 `IPV_DATA_DIR` 覆盖（测试/临时运行）。
- Mica 在 `MainWindow.xaml` 里以 `<MicaBackdrop />` 直接声明（unpackaged 下同样生效）。
- About 页 LGPL 链接直接打开 `<exe>\License\ffmpeg-LGPL.txt`；unpackaged 没有 `ms-appx` 包上下文，不要改回 `StorageFile.GetFileFromApplicationUriAsync`。
- `ThumbnailDiskCache` 每项无损 PNG、编码离线有界（最多 4 并发、排队 ≤64）；`GenerationVersion` 当前 4（v4 缓存视频 codec/audio 头）。改变缩略图像素或缓存头格式必须递增。
- `FileScanCache` 当前二进制版本 2（缓存文件带 size/mtime、归档条目带解压大小）；默认在 `App.xaml.cs` 注释掉（opt-in）。改格式必须递增 `Version`。

### 整 solution

```powershell
dotnet test IcedPicViewer.slnx -c Debug
```

含 Core 测试；WinUI UI 关键路径可用 UI 驱动验证（见下）。

### UI 验证（MCP 驱动真实窗口）

工具与通用用法见全局 AGENTS「UI 自动化（win MCP）」。本项目特有：
- 启动走 `./tools/run-release.ps1`（部署到 `%USERPROFILE%\App\IcedPicViewer`）；窗口标题格式 `vX.Y.Z · Debug|Release · 短哈希 · yyyy-MM-dd HH:mm`，可据此确认驱动的是当次构建；
- 「打开文件夹」选择器可纯键盘驱动：Alt+D → 剪贴板粘贴路径 → Enter → 「Select Image Folder」按钮；
- 查看器 / 图库关键路径（翻页、箭头显隐、加载耗时）优先自己截图验证，再请用户确认体感。

### 发布流程（用户说「发布」即执行全套）

1. **升版本**：只改 `Directory.Build.props` 的 `<Version>`（已无 `Package.appxmanifest`，也不再有两处同步问题）；
2. **CHANGELOG**：「未发布」段转正为 `## vX.Y.Z (日期)`；README 版本列表同步；
3. **Release 构建必须验**：`dotnet build IcedPicViewer.slnx -c Release -p:Platform=x64`（0/0）+ `dotnet test`——只验 Debug 不算发布通过；
4. **提交**（中文，含版本号与内容摘要）并推送 `origin master`；
5. **远端发布**：`gh release create vX.Y.Z --title "…" --notes "…"`（摘要取 CHANGELOG；**纯说明、无构建产物**——本地运行用 `run-release.ps1` 部署版或 `dotnet run`）。

版本号语义见 `README.md`「版本号约定（1.0 起）」：`1.0.x` 修 bug / 性能优化 / 小体验，`1.x.0` 新功能，破坏性变更才升主版本。

### 许可

应用代码 **MIT**（仓库根 `LICENSE`）；捆绑依赖全部为宽松 / 弱 copyleft 且动态链接（FFmpeg / LibVLC 原生 / LibVLCSharp = LGPL 2.1+，SharpCompress / CommunityToolkit.Mvvm / FFmpeg.AutoGen = MIT），不改变应用许可。增删依赖时核对这一条。

## 核心原则

1. **用户意图优先**——规则和体验冲突时说出来讨论。
2. **先查现有代码再动手**——能复用就复用，能小改就不大改。
3. **Core 与 WinUI 同级**——共享逻辑在 Core，壳特有交互在 WinUI。任务落在哪就改哪；触及共享语义时两边都要核对。
4. **验证分层**——
   - **Core**：有真实痛点就写测；`tests/IcedPicViewer.Core.Tests`；`dotnet test` 绿。
   - **WinUI**（含图库 pipeline、播放）：不堆 ViewModel 单测；`dotnet build` 0 warnings + **手动验关键路径**。
   - 禁止为覆盖率写壳测试（如只测 `Math.Clamp`）；禁止测试写真实 `<exe>\Data` 配置——用 temp 路径（见 `JsonSettingsService(string settingsPath)`）。
5. **主动暴露权衡**——需求模糊或有风险直接说，不要硬做。
6. **Commit 用中文**。

## 交互铁律（不要让我猜、不要让我记）

> 便于引用，就叫**「不要让我猜/记」铁律**。违反它和写错代码一样严重。

1. **不要让我猜**——信息不足就去查、去问。凡有推测成分必须标出来：`已实测：…` / `未实测，推断：…`。把猜测当结论陈述不可接受。
2. **不要让我记**——需要我记住的常量与约定，都要在代码或文档里可查（`BuildInfo`、本文件的术语表与不变量）。禁止依赖「我记得上次说过」；同一个数字别在两处各写一遍。
3. **安全动作要顺**——查文件、build、test、`dotnet run` 直接做，不必反复请示。
4. **危险动作要像发射核弹**——删除文件/目录、`git` 改写历史、覆盖未提交改动、改对外行为或任何不可逆操作，必须**动手前**停下来说清：**要删/改什么 → 影响范围 → 能否撤销**，并等确认。先斩后奏、事后补一句「已顺手删掉」都不算。
5. **不夹带**——超出指令的「顺手改动」必须单独拎出来说明，禁止静默混入。

## 硬性规则

### 通用
- `dotnet build` 0 errors / 0 warnings —— 底线（改到的工程都要干净）。
- 改动 Core 行为时：`dotnet test tests/IcedPicViewer.Core.Tests` 通过。
- Commit message 中文。
- IDisposable 必须正确释放（FileSystemWatcher、CancellationTokenSource、Stream）。
- 禁止空 catch 吞异常，至少 `Trace.TraceError` 记录。

### WinUI 禁忌
- 不用 `Window.Current`、`CoreDispatcher` 等已废弃 API。
- 大列表优先虚拟化（但本项目 MasonryPanel 除外）。
- **ThemeResource brush 名只认 Fluent 2 命名**。`SubtleFillColorSecondaryBrush` / `SolidBackgroundFillColorBaseBrush` / `ControlStrokeColorDefaultBrush` / `CardStrokeColorDefaultBrush` / `LayerFillColorDefaultBrush` 等真实存在；Fluent 1 旧名（`SystemControlBackgroundChromeMediumLowBrush` 等）在 WinAppSDK 2.2+（本项目 2.7）全不存在，build 不报但运行时 `XamlParseException`。
- **键盘事件只用 WH_KEYBOARD hook**（详见下方"键盘导航"子章节）。不用 `AddHandler(KeyDownEvent)` / `KeyboardAccelerator` / `SetWindowSubclass`。
- **不要加回任务栏 JumpList**：WinRT `Windows.UI.StartScreen.JumpList` 需要 package identity，unpackaged 下 `IsSupported()` 为 false；最近文件夹只保存在 `settings.json`。确需该功能时用 Win32 `ICustomDestinationList` 重写。

#### 键盘导航（`WH_KEYBOARD` thread-scope hook）

最终方案在 `src/IcedPicViewer.WinUI/MainWindow.xaml.cs`（搜索 `WH_KEYBOARD` / `InstallInputHooks` / `KeyboardHookProc` / `MouseHookProc` / `UnhookWindowsHookEx`）。

**为什么继续用 WH_KEYBOARD（不要换）**：
- `Microsoft.UI.Input.InputKeyboardSource.GetForWindowId` 在 WASDK 文档里仍是 **Experimental**（仅 experimental moniker），**不能**当作生产键盘方案替换 WH_KEYBOARD。2026-09 复核 WASDK 2.5.1（当时项目版本）/ `windows-app-sdk-2.0` 稳定视图：该方法签名仍带 `[Windows.Foundation.Metadata.Experimental]`，且文档页会从稳定 moniker 回退到 `2.0-experimental`；当前 2.7 未重新复核，换之前先在目标版本实测。
- XAML `KeyDown` / `AddHandler(KeyDownEvent)` / `KeyboardAccelerator` 在 WinUI 下对**不依赖焦点**的查看器快捷键不可靠（焦点在 `Frame.Navigate` 后不稳定；Accelerator 文档写 global 仍常依赖焦点启动路由）。
- `SetWindowSubclass` 拿到的 HWND 往往是 XAML island 子窗，不是真正收键盘的顶层 window——注册成功但 `WM_KEYDOWN` 不来。
- 因此生产路径固定为 thread-scope `WH_KEYBOARD`；窗口关闭时在 `AppWindow_Closing` 里 `UnhookWindowsHookEx` 清理（`_hookHandle != IntPtr.Zero` 才卸，失败 `Trace.TraceError`，禁止空 catch）。

**机制**：`SetWindowsHookEx(WH_KEYBOARD, ..., dwThreadId=GetCurrentThreadId())` 装到 UI thread message queue → 收到所有键盘事件（不依赖焦点/HWND/XAML 路由）→ 回调 `TryEnqueue` 投递 `HandleViewerKey`。

**鼠标侧键**（X1/X2）走同一套 `WH_MOUSE` thread-scope hook，由同一个 `InstallInputHooks` 一并安装/卸载；查看器 X1=上一项、X2=下一项，关于页 X1=返回。注意 WH_MOUSE 的 `wParam` 是消息标识本身，XBUTTON 身份在 `lParam` → `MOUSEHOOKSTRUCTEX.mouseData` 高字（不是 wParam），并有 NULL lParam 防御。

**3 个关键实现细节**：
1. hook callback 同步 return（`TryEnqueue` 投递，await 链从 work item 开始跑）
2. try-catch 双层防护，不允许异常 reach OS
3. `wParam`/`lParam` 用 `unchecked((int)IntPtr)` cast（不用 `IntPtr.ToInt32()`，Win11 25H2 下 64-bit 高 32 位有 garbage 会抛 `OverflowException`）

**易错点**：`HandleViewerKey` 从 `viewer.ViewModel` 拿 VM，不是 `viewer.DataContext`（`ViewerView` 用 `x:Bind`，DataContext 始终是 null）。

**调试**：键盘 hook 问题可通过 crash.log（未处理异常）和 Trace 输出诊断。

### Gallery 扫描/加载 pipeline 不变量

**产品语义**：**边扫边灌到 200 张停**。

#### 统一术语（Core 与 WinUI 共用同一套代码名，禁止另起一套）

| 术语 | 代码名 | 含义 |
|------|--------|------|
| 媒体定位 | `MediaRef` | 文件或压缩包条目（**不是**平台图形 `ImageSource`） |
| 媒体种类 | `MediaKind` | `Image` / `Video` |
| 项契约 | `IMediaEntry` | `Id`/`Media`/`Name`/`IsVideo`/`FileSize`；WinUI 实现 = `MediaItem` |
| 图库集合 | `Items` | 已灌入瀑布流的媒体项 |
| 当前项 | `SelectedItem` | 查看器/选中项 |
| 当前文件夹 | `FolderPath` | 正在浏览的目录 |
| 剩余队列 | `_remainingSources` + `_remainingLock` | 已发现未入 `Items` 的 `MediaRef` |
| 发现数 | `DiscoveredCount` | **扫描期唯一写源**：`IngestScanBatch` 绝对赋值 `DiscoveredCount = discovered`（禁止再叠加 Progress 计数）。监视器增删可 `++`/`--` |
| 加载态 | `LoadingState` + `IsScanning` | Core：`Idle`/`Scanning`/`Error`/`Completed`；失败用 `Error` 非 `Completed` |
| 自动灌 / Load More 块 | `PageSize = 200` | drain gate：`Items.Count < PageSize` |
| scan 每轮 | `ScanPageSize = 30` | |
| batch | `ScanBatchSize = 100` / `ScanBatchMs = 50` | |
| flush 链 | `FlushScanBatch` → `IngestScanBatch` → `DrainPageFillAsync` | |
| Load More | `LoadMoreAsync` / `LoadMoreCommand` + `CanLoadMore` / `IsLoadingMore` | |
| 缩略图 | `LoadThumbnailAsync` + `_thumbnailLoadSemaphore`（`ThumbConcurrency = 6`） | |
| 状态文案 | `StatusText` + `UpdateStatus` | **一律**经 Core `GalleryStatusFormatter`（**中文**）；禁止另写一套字符串 |
| 对话框 / 工具栏 | `UiCopy` | **中文**公共文案（删除确认、打开文件夹、加载更多…）；XAML 与 VM 标签对齐 |
| 查看器已加载数 | `ItemCount`（`x:Bind` 不能绑 `Items.Count`，故镜像一个 `int` 属性） | 勿与 `DiscoveredCount` 混淆 |

#### 仅平台实现细节

以下为平台 API 造成的实现选择，**不是**契约差异；改 Core 契约时不必同步这些。

| 点 | WinUI 实现 |
|----|-----------|
| 项实现 | `MediaItem` + `ImageItem`/`VideoItem`（实现 Core `IMediaEntry`） |
| 缩略图像素类型 | `BitmapImage` / `WinImageSource` |
| 加载器 | `IMediaLoader` / `MediaLoader` |
| drain 取尺寸 | `IngestScanBatch` 优先用 `MediaRef` 携带的 (size, mtime) / `_metadataCache`；缺失时才 `GetSourceMetadata`（`EnsureMetadataAsync` 最多 4 并发） |
| UI marshal | `DispatcherQueue.TryEnqueue` |
| 解码 / 播放 | WIC / `MediaPlayerElement`（LibVLC 软渲染回退）；动图 WebP 走 FFmpeg 逐帧流式解码（`AnimatedWebpDecoder` + `AnimatedWebpPlayer`，有界预取 4 帧）+ 查看器帧时钟（平台栈只出静帧）；SVG 走平台 `SvgImageSource`；最长边 ≤ `RenderPolicy.PixelCrispMaxEdge`（96）的小图用最近邻放大 |
| 键盘 / 鼠标侧键 | `WH_KEYBOARD` / `WH_MOUSE` thread-scope hook（同一个 `InstallInputHooks`） |
| 扫描路径提示 | `CurrentScanningPath` |
| `ImageItem` 类名 | 表示 `MediaKind.Image` 的子类，不是历史误名 |

**共用流程**：

```
RunScanAndBatchAsync ── ScanBatchSize/ScanBatchMs ── FlushScanBatch
    → IngestScanBatch(_remainingSources, DiscoveredCount)
    → DrainPageFillAsync（Items.Count < PageSize, 每轮 ScanPageSize）
    → LoadThumbnailAsync（_thumbnailLoadSemaphore）
```

**不变量**：scanner 在 worker；`batchStartTick`；`_pageFillInFlight` ≠ `IsLoadingMore`；drain gate `Items.Count < PageSize`；缩略图经 UI 线程回写；切目录取消 CTS。

#### 性能与健壮性约定

- **扫描元数据随行**：`DirectoryScanner` 把扫描时取得的 `(FileSize, ModifiedUtcTicks)` 写进 `MediaRef`（`HasCarriedMetadata`）；图库分页、排序与 `EnsureMetadataAsync` 优先复用它，仅缺失时才 stat。目录枚举有界并发 `MaxScanConcurrency = 4`，不要退回单线程或无限并发。
- **Watcher**：`GalleryViewModel` 批处理事件；目录 Created 递归扫描子树、Deleted 按路径前缀删子树；目录 Renamed 若新目录仍在 watch root 内则按旧/新前缀原地改写 `_allSources`/`_remainingSources`/`_metadataCache`/loaded Items 的路径（保留 Items 与滚动位置），移出则移除旧子树，移入则扫描新子树；`FileSystemWatcher.Error` 发 `WatchChangeType.Overflow` 触发全量重扫；忽略无关文件的 `Modified`。
- **动图 WebP**：`AnimatedWebpDecoder` 保持 FFmpeg 上下文逐帧解码；`AnimatedWebpPlayer` 在 worker 解码并创建 `SoftwareBitmap`（UI 线程只 `SetBitmapAsync`，之后立即 `Dispose` bitmap），预取受 `PrefetchFrames=4` 与 `MaxPrefetchBytes=24MB` 双上限约束（1080p 实际约 2 帧），预取到 EOF 时提前重开循环。禁止退回一次性解码全帧列表。
- **查看器自适应解码**：`MediaItem.FullImageDecodedMaxSize` 记录封顶解码的 target max edge（native 为 null）；`ShouldReuseFullImageCache` 在 Fit 下只复用 native 或 decodedMax ≥ 新 target 的缓存。`ViewerView` 页面 `SizeChanged` 300 ms 防抖后调用 `RefreshFitDecodeForViewport` 放大重解码；1:1→Fit 时若缓存过大则 `forceReload` 重解码并在下一 dispatcher tick 非紧凑强制 GC 回收旧 native SoftwareBitmap；`GalleryMetrics.ThumbMaxEdge=768` 不变。
- **归档读取**：`.zip` 走 `ZipFile`；`.tar` / `.rar` / `.7z` 优先 `ArchiveFactory.OpenArchive` 随机访问，失败（如 solid RAR）自动回退 `ReaderFactory` 流式；`.tar.gz` 等压缩 tar 保持流式。支持格式变化同步 `README.md` 与 `ArchiveHelperTests`。
- **非 MP4 容器播放**：`.mkv` / `.mov` / `.avi` 先尝试 Media Foundation 直读（松散文件零临时写盘；Win11 实测 H.264 MKV/MOV/AVI 可播放/Seek）；`MediaFailed` 时由 `ViewerViewModel` 异步回退 `RemuxPlaybackFileAsync`，完成后 `MediaOpened` 清除回退标记（之后失败按普通播放错误处理）。松散文件 remux 结果进会话缓存，重播优先复用。
- **归档视频解压缓存**：`VideoMetadataService` 内的 archive-entry temp cache（与 `VideoFrameExtractor.ExtractFromFileAsync` 配合）按 `MediaRef` + 归档 `(size, mtime)` 缓存一份解压文件，metadata / thumbnail / playback 共用，引用租约 + 4 条 / 4 GB LRU；`ReleasePlaybackFilePath` 对缓存解压路径只释放租约，不立即删除；退出 `Dispose` 清理。
- **LibVLC**：`MediaPlayer.Stop()` 会同步 join，必须留在后台线程（`VlcPlaybackService.StopAsync` → `StopCore`），不要直接调到 UI 线程。

## 定稿架构

以下为**定稿约定**；除非有实际需求，**不要**再为「更统一」做下列之外的重构。

### 已定稿（必须保持）

领域命名 / 项契约 / 加载器 / UI marshal 等见上方"统一术语表"。补充：

1. **Core 与 WinUI 同级**：共享逻辑在 Core，壳特有能力在 WinUI。
2. **中文 UI 文案**：状态栏 `GalleryStatusFormatter`；对话框/按钮 `UiCopy`；About `AboutCopy`；视频错误 `VideoPlaybackCopy`。
3. **展示格式**：`MediaDisplay`（大小/时长/像素/InfoLine）。
4. **图库 pipeline 语义**（边扫边灌 200）；`DiscoveredCount` 扫描期单写源。

### 收手判据

- `src/` 无下方「禁止」旧名（CHANGELOG / AGENTS 禁词列表除外）。
- Core `dotnet test` 绿；WinUI `dotnet build` 0/0。
- 新功能：产品语义与术语表对齐。

**禁止**：`Images` / `AutoCap` / `_remainingFilePaths` / `CurrentFolderPath` / `IsBusy`（作加载态）/ `LoadMoreImages*` / `CurrentImage` / Gallery 级 `TotalCount` / 领域模型 `ImageSource` / `ImageViewerView` / `ImageViewModel` / `GalleryItemViewModel` / `IImageLoader` 等旧名重现。

## 已知坑

### WinUI

#### 1. `App.SetMainWindow` 必须早于 ctor 内 Navigate

`MainWindow` ctor 第一行就调 `SetMainWindow(this)`，再走 `InitializeComponent` + Navigate。否则 page ctor 内读 `App.MainWindow` 是 null——订阅静默跳过。

```csharp
// MainWindow.xaml.cs ctor
public MainWindow() {
    if (Application.Current is App app) app.SetMainWindow(this);  // 第一行
    InitializeComponent();
    ...
}
```

#### 2. `<controls:XamlControlsResources />` 不能删

`App.xaml` 必须显式 merge `<controls:XamlControlsResources />`。删了会导致 `TitleBar` 等控件 default style 找不到 `TabViewButtonBackground` 等 theme resource，启动时 `XamlParseException`。

#### 3. `x:Bind` 页面的 VM 在 `page.ViewModel` 字段

`{x:Bind}` 风格的 page 不设 `DataContext`。拿 VM 走 `page.ViewModel` property，不要用 `page.DataContext is XxxViewModel`（永远 false）。

#### 4. unpackaged 不等于自带运行时

部署目录的 `IcedPicViewer.exe` 可以直接双击，但目标机必须装 .NET 11 runtime + Windows App Runtime 2.7；缺任一个启动即失败（bootstrapper 在 `App()` 之前终止进程）。

#### 5. 缩略图 / FullImage 必须 UI 线程赋值

worker 解码后 `DispatcherQueue.TryEnqueue` 再写绑定属性。

#### 6. 删 culture 补丁已移除

不要再往 csproj 加自定义 target 去删输出目录的 satellite culture 文件夹。官方机制是 `<SatelliteResourceLanguages>`（空值 = 不保留任何语言的 satellite 程序集），已在工程里配置。

## 待办

- H.264 MKV 避免整文件 remux（SSD 写放大）的方案、验证步骤与相关文件见仓库根 `TODO.md`（2026-12-15 记录，未开始）。

## 常见 AI 易犯错误

- **违反「不要让我猜/记」铁律**（真实案例，别再犯）：
  - 自作主张删掉用户没让删的东西（如标题里的 commit 短哈希），还事后才提。
  - 拿**未实测的猜测**当理由去改行为（如「任务栏可能截断」）。
  - 同一事实张嘴就断言（如「提交信息里写着 121」），不去 `git log` 核。
  - 夹带改动：在「修正 X」的提交里混入无关的 Y，且不说明。
  - 临时文件直接写进仓库根，又被 `git add -A` 带进提交。
- 把 Core 当"壳的附属"而忽略其契约（Core 与 WinUI 同级）。
- 只改 WinUI 却把共享语义写死在壳里（该进 Core 的进 Core）。
- **非平台概念起两套名**（如 `Images`/`Items`、`AutoCap`/`PageSize`）——应用「统一术语」表。
- 看到问题就自己发明新抽象或新服务。
- 为了"最佳实践"大幅改动用户明确不想改的地方（如 MasonryPanel）。
- 写了一堆代码才发现项目里早有类似实现。
- 过度追求零 warning，浪费时间在不紧要的清理上。
- 用户要"简单方案"时还在推"更正确但更复杂"的设计。

---

**最后**：**Core 与 WinUI 同级，共用同一套术语**。规则服务**高效 + 靠谱 + 尊重真实需求**。觉得某条在当前任务中不合适，随时说出来一起调整。
