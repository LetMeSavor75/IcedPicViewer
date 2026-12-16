# IcedPicViewer

本地图片 / 视频查看器（Windows）。**Core（共享逻辑库）+ WinUI（Windows 原生壳）双工程**：

| 路径 | 说明 |
|------|------|
| `src/IcedPicViewer.Core` | 共享逻辑库（不引用 WinUI）：扫描、归档、设置、FFmpeg 抽帧等（`net11.0`） |
| `src/IcedPicViewer.WinUI` | Windows 原生 UI（WinUI 3 + WASDK 2.7，.NET 11，unpackaged，**x64 only**） |
| `tests/IcedPicViewer.Core.Tests` | Core 单元/集成测试（xUnit；已进 solution） |

协作约定与定稿架构见 `AGENTS.md`。

## 功能（产品能力）

- 打开文件夹 → 递归扫描；**ZIP / RAR / 7z / tar.\*** 内媒体展平进同一瀑布流
- **瀑布流**（3 列铺满宽度，间距 8）
- **混合加载**：边扫边灌到约 200 张停；滚到底自动继续（查看器翻页亦可续载）
- 悬停信息：文件名 / 尺寸·时长·大小 / 位置
- 窗口标题：瀑布流显示视口顶部媒体所在目录 / 压缩包名，查看器显示当前文件名；构建信息保留在标题栏副标题
- 查看器：Fit / 1:1、幻灯片（间隔 / 循环 / 随机）、删除与打开文件位置；动图 GIF / WebP 播放；SVG 矢量查看
- **另存为**：瀑布流右键 / 查看器右键与溢出菜单；原样复制文件，压缩包条目单独解出（不重写压缩包）
- 小图 / 像素画（≤96px）放大保持锐利（最近邻采样）
- 视频缩略图：FFmpeg 首帧（Core）
- 目录监控、Refresh、About（含 FFmpeg LGPL 说明）、窗口几何记忆
- **不**自动打开上次目录

### 实现要点

| 能力 | 实现 |
|------|------|
| 平台 | Windows x64（unpackaged） |
| 图片解码 | WIC |
| 视频播放 | `MediaPlayerElement`（系统编解码；MKV / MOV / AVI 先尝试直读，失败再 FFmpeg remux；其他非 MP4 容器 remux）；LibVLC 软渲染回退（`VlcImageSurface`） |
| 键盘全局路径 | `WH_KEYBOARD` hook（见 `AGENTS.md`） |
| 动图 GIF / WebP | GIF：平台原生动画器；WebP：平台栈只出静帧（实测）→ 查看器自绘帧时钟（FFmpeg 逐帧流式解码，有界预取 4 帧） |

### 支持的格式（诚实版）

| 类别 | 扩展名 | 实际能力 |
|------|--------|----------|
| **图片（解码）** | `.jpg` `.jpeg` `.png` `.gif` `.bmp` `.webp` `.tiff` `.tif` `.ico` | 系统 WIC |
| **SVG** | `.svg` | 平台矢量源（`SvgImageSource`），任意缩放清晰 |
| **图片（扫描会进列表）** | 另含 `.heic` `.avif` | **扩展名会扫到**；需系统/商店 HEIF / AV1 扩展 |
| **视频** | `.mp4` `.mkv` `.mov` `.avi` `.webm` `.flv` | 缩略图：FFmpeg；播放：见上表 |
| **压缩包内媒体** | `.zip` `.rar` `.7z` `.tar` `.tgz` / `tar.gz` 等 | ZIP 直读；TAR / RAR / 7z 随机访问（solid RAR 自动回退流式）；压缩 tar 流式读取（SharpCompress） |

扩展名清单以 `IcedPicViewer.Core` 的 `MediaCatalog` / `ArchiveHelper` 为准。

## 操作指南

| 操作 | 行为 |
|------|------|
| 单击 | 打开查看器 |
| 滚到底 | 自动继续加载 |
| PageUp / PageDown | 瀑布流按视口高度翻页滚动 |
| 拖入窗口 | 文件夹 → 打开该目录；文件 → 打开 / 切换查看 |
| F5 | 刷新 |
| F11 | 全屏 |
| ← → / 滚轮 | 上一张 / 下一张（滚轮在 1:1 模式用于滚动查看） |
| 窗口左右边缘箭头 | 上一张 / 下一张（鼠标活动时出现；鼠标未离开查看器则不隐藏，离开后约 0.6 秒隐藏；首/末项不出箭头） |
| 视频：喇叭按钮 / 音量滑块 | 预播放即可静音 / 调音量；**音量跨会话记住**（静音不记住，下次仍按记住的音量出声） |
| Home / End | 第一张 / 最后一张 |
| F | Fit ↔ 1:1 |
| Space | 图片：开始 / 停止幻灯片；视频：播放 / 暂停 |
| 0–9 | 视频 seek 0%…90% |
| Delete | 本地→回收站；网络路径确认后永久删；**压缩包内不可删** |

全屏 chrome：仅顶/底热区显示工具栏；翻图不闪栏。

## 构建与运行

需 .NET SDK **11**（版本由仓库根 `global.json` 固定，`rollForward: latestFeature`）。全工程统一 `net11.0`（WinUI 为 `net11.0-windows10.0.26100.0`）。

### Core

```bash
dotnet build src/IcedPicViewer.Core/IcedPicViewer.Core.csproj -c Debug
dotnet test tests/IcedPicViewer.Core.Tests/IcedPicViewer.Core.Tests.csproj -c Debug
```

### WinUI（Windows x64）

```powershell
# 视频/图片原生库，不进 git；缺失时 build 仅警告 IPV001，运行期会静默失去视频缩略图
./tools/Fetch-FFmpegNatives.ps1 -Rid win-x64

# Debug：构建并启动（无脚本，直接 dotnet run）
dotnet run --project src/IcedPicViewer.WinUI/IcedPicViewer.csproj -c Debug -p:Platform=x64

# Release：构建 → 部署到 %USERPROFILE%\App\IcedPicViewer → 建开始菜单快捷方式 → 启动
./run-release.bat            # 或 ./tools/run-release.ps1
./tools/run-release.ps1 -NoLaunch   # 只构建/部署，不启动
```

`run-release` 会在 `src/native/ffmpeg/win-x64/` 缺少声明的 FFmpeg DLL 时自动调用 `Fetch-FFmpegNatives.ps1` 拉取。

前置：.NET 11 runtime + **Windows App Runtime 2.7**。应用是 unpackaged，不需要开发者模式或包身份。

- `-p:Platform=x64` **不可省略**：该工程只支持 x64，默认 `AnyCPU` 会失败。
- Release 输出会复制到 `%USERPROFILE%\App\IcedPicViewer`；复制时保留该目录下已有的 `Data`。
- 部署目录里的 `IcedPicViewer.exe` 可以直接双击启动；数据写在 exe 旁的 `Data\`。

#### Debug vs Release

| | Debug | Release |
|---|---|---|
| 用途 | 日常开发、调试 | **评估性能 / 看真实吞吐** |
| 输出目录 | `src/IcedPicViewer.WinUI/bin/x64/Debug/net11.0-windows10.0.26100.0/win-x64/` | `src/IcedPicViewer.WinUI/bin/x64/Release/net11.0-windows10.0.26100.0/win-x64/` |

两种配置输出目录互相独立，不会污染彼此。评估 .NET 11 的性能收益**必须用 Release**：Runtime Async 等优化依赖 JIT 的 fast path，Debug 下不做这些优化，差异基本看不到。

#### 排查用环境变量

```powershell
# FFmpeg 解码诊断 → <exe>\Data\ffmpeg-probe.log
$env:IPV_FFMPEG_PROBE='1'
# 首异常日志（XAML 初始化崩溃排查）→ <exe>\Data\firstchance.log
$env:IPV_FIRSTCHANCE_LOG='1'
```

数据固定在 exe 旁的 `Data\`；原生库查找顺序 `IPV_FFMPEG_ROOT` → 输出目录 → 系统路径。`IPV_DATA_DIR` 可覆盖整个数据目录（测试/临时运行用）。

### 验证约定

- 改 **Core**：build + `dotnet test` 绿。
- 改 **WinUI**：`dotnet build` 干净 + 手动验关键路径。
- 详见 `AGENTS.md`。

### 环境变量 / 设置

- `IPV_FFMPEG_ROOT` — 含 `avutil` 的目录（Core 抽帧）
- `IPV_FFMPEG_PROBE` — `1` 时启动 FFmpeg 诊断探针（开发用）
- `IPV_FIRSTCHANCE_LOG` — `1` 时把 first-chance 异常写入 `<exe>\Data\firstchance.log`（开发用）
- `IPV_DATA_DIR` — 覆盖数据目录（默认 `<exe>\Data`）
- 所有可变状态固定在 **`<exe>\Data\`**（`settings.json`、`window_settings.txt`、`crash.log`、`TempVideo\` 等），统一由 Core `AppDataPaths` 解析

FFmpeg 拉取产物在 `src/native/ffmpeg/win-x64/`（**不进 git**）。

## 版本

当前版本以仓库根 `Directory.Build.props` 的 `<Version>` 为准（解决方案级单一来源，全工程继承）；完整历史见 `CHANGELOG.md`。

- **v0.32.0** - 查看器窗口放大/全屏自适应重解码与 1:1→Fit 内存回收；Watcher 目录重命名原地改写保留滚动；动图 WebP 大帧预取字节预算（详见 `CHANGELOG.md`）
- **v0.31.0** - MKV / MOV / AVI 先尝试 Media Foundation 直读，失败异步回退 remux；归档视频解压临时文件跨缩略图/元数据/播放复用（详见 `CHANGELOG.md`）
- **v0.30.0** - 扫描器有界并发与元数据随行；7z 支持与 RAR 真实样本回归；GitHub Actions CI；死接口清理与缩略图缓存解码去拷贝（详见 `CHANGELOG.md`）
- **v0.29.0** - 动图 WebP 流式懒解码；FileWatcher 子树增删/重命名与溢出重扫；TAR/RAR 随机访问（详见 `CHANGELOG.md`）
- **v0.28.0** - MKV 播放 / 关闭卡顿修复；扫描 / 缩略图 / 看图 / 看视频性能审计优化；缩略图缓存持久化 codec/音频；`run-release` 缺失 FFmpeg 自动拉取（详见 `CHANGELOG.md`）
- **v0.27.0** - 窗口标题跟随当前目录 / 压缩包与文件名；构建信息保留在标题栏副标题（详见 `CHANGELOG.md`）
- **v0.26.0** - 新增瀑布流 / 查看器「另存为...」；修复 MOV 快进后停播与视频封面缺失（详见 `CHANGELOG.md`）
- **v0.25.1** - FFmpeg 9.1 原生升级、BuildTools / SharpCompress 补丁；视频抽帧与动图 WebP 真机回归通过（详见 `CHANGELOG.md`）
- **v0.25.0** - 改为 unpackaged 部署，数据目录移到 exe 旁（首次启动迁移旧设置）、WASDK 2.7.0、移除 JumpList（详见 `CHANGELOG.md`）
- **v0.24.2** - 依赖对齐 .NET 11 GA 与 WASDK 2.6.5（无代码改动；本机源码运行）（详见 `CHANGELOG.md`）
- **v0.24.1** - 依赖对齐 .NET 11 RC3（安全 OOB 更新；Hosting / NetAnalyzers 与共享框架同号，无代码改动）（详见 `CHANGELOG.md`）
- **v0.24.0** - 查看器打开期间暂停后台缩略图回填（资源让位；缩略图延后不降质）（详见 `CHANGELOG.md`）
- **v0.23.0** - 查看器大图加载提速（删除 PNG 无损往返，微基准 48MP 下删段 Fit ~2.2 s / 1:1 ~4.7 s）；边缘翻页箭头修复（加载期间不再折叠、新图就绪即复位）（详见 `CHANGELOG.md`）
- **v0.22.0** - 专注 Windows 的架构定位收敛、MIT 许可与关于页补全（LibVLC/组件署名）、发布流程定型；移除连接动画（回归朴素转场）；修复"回退要点两次"（双击卡片重复入栈查看器）（详见 `CHANGELOG.md`）
- **v0.21.0** - SVG 查看 + 小图 / 像素画锐利放大（详见 `CHANGELOG.md`）
- **v0.20.0** - 查看器边缘翻页按钮对齐 Microsoft Photos：圆角方形深色按钮 + 细箭头（白色图片上可读），鼠标在查看器内不自动隐藏、离开后约 0.6 秒隐藏（详见 `CHANGELOG.md`）
- **v0.19.0** - 视频封面修复与 FFmpeg 声明-实际一致性守卫（`IPV001` / `IPV002`）、About 运行期 FFmpeg 状态行、查看器音量 / 静音随时可用并跨会话记住、左右边缘翻页按钮（详见 `CHANGELOG.md`）
- **v0.18.0** - WinUI 规范审计与体验强化：动图 GIF / WebP 播放、FFmpeg 9.0、鼠标侧键、跳转列表、连接动画、搜索进标题栏、SelectorBar 筛选、拖放打开、滚轮 / Home-End、任务栏进度、数据目录归位等（详见 `CHANGELOG.md`）
- **v0.17.x** - 缩略图性能与磁盘缓存、图库筛选/排序/查找、窗口状态与扫描器优化（详见 `CHANGELOG.md`）
- **v0.15.0** - Core 抽离
- **v0.15.x** - 能力对齐与打磨；Core 测试与加固；PageUp/PageDown 瀑布流翻页等
- v0.14.7 - WinUI：Chrome 浮动 overlay、Load More 预加载、状态栏视频计数等
- v0.14.x - 视频 / Slideshow / 全屏 / EXIF / archive 等（详见 `CHANGELOG.md`）
- 更早版本见 `CHANGELOG.md`

## 许可

应用代码：**MIT**（见仓库根 `LICENSE`）。捆绑依赖均为宽松 / 弱 copyleft 且**动态链接**，不改变应用许可：

- FFmpeg（LGPL 2.1+，shared build）、LibVLC 原生（LGPL 2.1+）、LibVLCSharp（LGPL 2.1+）
- SharpCompress、CommunityToolkit.Mvvm、FFmpeg.AutoGen（均 MIT）

LGPL 全文：`src/IcedPicViewer.WinUI/License/ffmpeg-LGPL.txt`（构建后复制到输出目录；同一份文本同时覆盖 FFmpeg 与 LibVLC）。
