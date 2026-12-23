<div align="center">
  <img src="src/Apps/KugouAvaloniaPlayer/Assets/ka-logo.png" alt="KA Music Logo" width="128" />

  <h1>KA Music</h1>

  <p>
    <a href="https://dotnet.microsoft.com"><img src="https://img.shields.io/badge/.NET-10.0-blue.svg" alt=".NET 10.0" /></a>
    <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green.svg" alt="License: MIT" /></a>
    <a href="https://github.com/Linsxyx/KugouMusic.NET/releases"><img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS-brightgreen.svg" alt="Platform" /></a>
    <a href="https://github.com/Linsxyx/KugouMusic.NET/releases"><img src="https://img.shields.io/github/v/release/Linsxyx/KugouMusic.NET" alt="Release" /></a>
    <a href="https://github.com/Linsxyx/KugouMusic.NET/releases"><img src="https://img.shields.io/github/downloads/Linsxyx/KugouMusic.NET/total?label=download" alt="Downloads" /></a>
    <a href="https://github.com/Linsxyx/KugouMusic.NET/stargazers"><img src="https://img.shields.io/github/stars/Linsxyx/KugouMusic.NET?style=flat&color=yellow" alt="GitHub stars" /></a>
  </p>

  <p>
    <a href="https://github.com/Linsxyx/KugouMusic.NET/releases">下载体验</a>
    ·
    <a href="https://github.com/Linsxyx/KugouMusic.NET/issues">问题反馈</a>
    ·
    <a href="#页面展示">查看截图</a>
    ·
    <a href="#交流群">交流群</a>
  </p>
</div>

最好用、最轻量的酷狗音乐概念版播放器。

项目基于 **.NET 10 + Avalonia 12 + Vela.Avalonia** 打造，提供一致的全平台原生桌面体验，而非浏览器套壳式客户端，并通过 NativeAOT 原生编译发布。因为作者长期使用 Arch Linux 和 Windows 双系统，而 Linux 上又缺少一款体验完整的酷狗音乐播放器，这个项目就这样诞生了。

> 注：“最好用、最轻量”是项目目标与设计方向。

## 快速开始

- 下载地址：[Releases](https://github.com/Linsxyx/KugouMusic.NET/releases)
- 问题反馈：[Issues](https://github.com/Linsxyx/KugouMusic.NET/issues)
- 桌面客户端：`KugouAvaloniaPlayer`（Windows / Linux / macOS，前往 [Releases](https://github.com/Linsxyx/KugouMusic.NET/releases) 下载）
- 终端播放器：`KaMusic.Cli`（npm 全局安装 `npm i -g @linsxyx/kamusic` 或 `npx @linsxyx/kamusic`）
- 移动端推荐：Flutter 版 [kgka_Music_hl](https://github.com/umr-xiaomai/kgka_Music_hl)（本仓库 Releases 另附带由 PC 版改造的实验性 Avalonia 移动端，日常使用优先推荐 Flutter 版）
- 开发者入口：`KuGou.Net` / `KaMusic.Core` / `KaMusic.AvaloniaCore` / `KaMusic.LocalRec` / `SimpleAudio` / `AvaloniaLyrics` / `AvaloniaSilkEffects` / `KgWebApi.Net`

## 为什么值得用

- **轻量原生**：基于 Avalonia 原生桌面栈与 NativeAOT 编译，不走 Electron 路线，启动快、体积小、无需预装 .NET 运行时
- **桌面体验完整**：系统托盘、全局快捷键、系统媒体控制（SMTC / MPRIS / Now Playing）、桌面歌词、Windows 任务栏歌词、关闭行为与自动更新齐全
- **对 Linux 深度友好**：除了跨平台桌面歌词，还提供基于 Rust + GTK4 + `gtk4-layer-shell` 的原生 Wayland 桌面歌词、原生托盘菜单与 PulseAudio/PipeWire 系统音频采集
- **酷狗生态完整**：登录、每日推荐、私人 FM、发现、榜单、歌单、云盘、搜索、听歌识曲、云端播放历史同步、歌词与 VIP 状态均已接入
- **本地与私有媒体库**：支持导入本地音乐文件夹与 Jellyfin 媒体库，支持解析迁移网易云音乐、QQ 音乐歌单
- **现代视觉与多套播放页主题**：基于 `Vela.Avalonia` 全面升级界面，提供液态玻璃等多种底部控制栏材质、自定义背景壁纸，以及 7 套沉浸式播放页主题（含原生 OpenGL 3D 运镜特效）
- **高规格音频引擎**：支持 AV3A / FLAC / APE / DSD 等格式、多声道自适应与耳机双耳 3D 空间环绕、热切音质、10 段均衡器、音量平衡与智能无缝过渡

## 页面展示

### 主界面

每日推荐、私人 FM 与现代化玻璃材质控制栏。

![主界面](docs/images/main.png)

### 桌面歌词

Apple Music 风味的滚动歌词，支持在线歌词和本地歌词，横排/竖排/双行及桌面浮窗全平台体验一致；Wayland 桌面还可启用原生歌词后端（详见 [KugouWaylandLyrics 说明](src/Native/KugouWaylandLyrics/README.md)）。

![歌词界面](docs/images/lyrics.gif)

## 下载与平台支持

### 桌面客户端 (Avalonia)

请前往 [Releases](https://github.com/Linsxyx/KugouMusic.NET/releases) 下载最新版本：

| 平台 | 架构 | 推荐安装包（支持自动更新） | 便携包 / 压缩包 |
| --- | --- | --- | --- |
| Windows | x64 | `KugouAvaloniaPlayer-win-x64.msi` / `.exe` | `KugouAvaloniaPlayer-win-x64.zip` |
| Windows | ARM64 | `KugouAvaloniaPlayer-win-arm64.msi` / `.exe` | `KugouAvaloniaPlayer-win-arm64.zip` |
| Linux | x64 | `KugouAvaloniaPlayer-linux-x64.AppImage` | — |
| Linux | ARM64 | `KugouAvaloniaPlayer-linux-arm64.AppImage` | — |
| macOS | Apple Silicon (`arm64`) | `KugouAvaloniaPlayer-mac-arm64-Setup.pkg` | `KugouAvaloniaPlayer-mac-arm64.app.zip` |
| macOS | Intel (`x64`) | `KugouAvaloniaPlayer-mac-x64-Setup.pkg` | `KugouAvaloniaPlayer-mac-x64.app.zip` |

> Windows `.msi` 安装包支持自定义安装目录；桌面端除 Linux ARM64（为兼容旧版 glibc 采用便携自包含运行时）外均以 NativeAOT 发布。

### 终端播放器 (KaMusic.Cli / npm)

无需安装 .NET SDK 或任何运行库，全平台通过 NativeAOT 原生编译并通过 npm 分发：

```bash
# 全局安装（推荐）
npm install -g @linsxyx/kamusic

# 启动播放器
kamusic

# 检查并更新到最新版本
kamusic update
```

或者免安装直接运行：

```bash
npx @linsxyx/kamusic
```

支持架构：
- Windows：`x64` / `arm64`
- Linux：`x64` / `arm64`
- macOS：Apple Silicon (`arm64`) / Intel (`x64`)

### 移动端（实验性，不推荐）

Releases 同步附带由桌面端 Avalonia 改造而来的实验性移动端构建：

- Android 64 位（`arm64-v8a`）：`KaMusic-android-arm64-v8a.apk`（支持应用内检查 Cloudflare R2 + GitHub Releases 双更新源并下载安装）
- Android 32 位（`armeabi-v7a`）：`KaMusic-android-armeabi-v7a.apk`
- iOS ARM64：`KaMusic-ios-arm64-unsigned.ipa`（无签名 IPA，需使用签名工具自行签名安装，详情见 [src/Apps/KaMusic.iOS/README.md](src/Apps/KaMusic.iOS/README.md)）

> 当前内置移动端仅为勉强可用的实验性移植版本，**不推荐日常使用**。移动端建议使用独立开发的 Flutter 版：[kgka_Music_hl](https://github.com/umr-xiaomai/kgka_Music_hl)。

### 自动更新

桌面端通过 **Velopack** 提供自动更新能力，并内置 **Cloudflare R2 镜像 + GitHub Releases 双更新源**，自动择优并在单源不可达时自动切换。

- **全部 6 个桌面架构**（Windows `x64`/`arm64`、Linux `x64`/`arm64`、macOS `arm64`/`x64`）只要通过正式安装包（`.msi` / `.exe` / `.AppImage` / `-Setup.pkg`）安装，均支持应用内自动检查、后台下载与重启更新。
- 通过 Windows 便携包（`.zip`）、macOS 手动压缩包（`.app.zip`）或源码 `dotnet run` 运行时不会自动更新，需手动覆盖升级。

### macOS 说明

当前 macOS 安装包未进行公证签名，最低系统要求为 macOS 12.0。如遇到 Gatekeeper 拦截，可执行：

```bash
xattr -dr com.apple.quarantine /Applications/KugouAvaloniaPlayer.app
```

- 如果 `KugouAvaloniaPlayer-mac-arm64-Setup.pkg` 或 `KugouAvaloniaPlayer-mac-x64-Setup.pkg` 无法安装，可改用对应的 `.app.zip` 解压运行。
- 首次在 macOS 使用「听歌识曲」时，系统会请求音频采集 / 麦克风权限，允许后即可采集系统播放的音频进行识别。

## 核心功能

### 在线内容与多平台推荐

- 手机号验证码登录、二维码扫码登录，支持会话持久化与自动恢复（Windows 使用 DPAPI 加密保护）
- 每日推荐 + **多平台每日推荐**：支持在设置中零服务端本地绑定网易云音乐（扫码/Cookie）、QQ 音乐（微信/QQ 扫码/Cookie）、YouTube Music（请求头/cURL），自动聚合匹配至酷狗曲库播放，带 14 天冷却去重与当日缓存，失败时自动回退酷狗原生推荐
- 私人 FM、探索发现与主题歌单、排行榜分页、歌手详情页
- 悬浮搜索与全局搜索（歌曲、歌单、专辑、本地曲库）
- **听歌识曲**：支持 Windows / Linux / macOS（CoreAudio Process Tap）采集系统正在播放的音频进行识曲
- **用户云盘**：浏览与播放个人云盘歌曲
- **播放历史与听歌统计**：支持同步酷狗云端播放历史，并提供本地听歌时长与常听统计
- 在线歌单增删改、收藏当前歌曲、批量操作，支持解析导入网易云音乐与 QQ 音乐歌单链接
- 用户信息与 VIP 权益状态展示

### 本地音乐库与私有媒体库

- 本地音乐库首页，集中管理自建本地歌单、导入文件夹与 Jellyfin 媒体库
- 快速扫描导入大型本地音乐目录，支持一键刷新本地目录与 Jellyfin 媒体库
- 支持为本地歌单和单曲设置封面、在线匹配歌词与歌手信息
- 未登录状态可直接播放本地歌曲
- 支持 `MP3`、`FLAC`、`APE`、`WAV`、`OGG`、`M4A`、`AAC`、`WEBM`、`DSF`、`DFF` 等音频格式
- 支持本地 `KRC` / `LRC` / `VTT` / `QRC` 歌词

### 外观与沉浸式播放页

- 基于 **Vela.Avalonia** 升级的现代化界面，支持浅色/深色模式、界面缩放（自动适配高分屏）、自定义界面字体
- 底部播放控制栏支持 4 种材质切换：**液态玻璃**、**玻璃卡片**、**磨砂**、**纯色**
- 支持自定义主界面背景图片，可调透明度、模糊度及「通透 / 轻雾 / 磨砂」三种面板风格
- 提供 **7 套沉浸式播放页主题**：经典、帧画（原生 OpenGL 平面排版与 3D 运镜）、凝彩、绘光、十四行诗、摆钟、浮名
- 播放页支持实时音频频谱可视化、经典主题写真模式、逐字歌词以及「仅歌词 / 歌词 + 翻译 / 歌词 + 音译」切换

### 播放控制与音频引擎

- 播放队列管理，支持**拖拽调整播放顺序**、下一首播放、顺序 / 随机 / **单曲循环**模式
- 热切在线音质（标准 / 高品 / 无损 / Hi-Res）
- 支持切换输出设备，提供**多声道适配**（自动、强制立体声、原样直出、耳机双耳 3D 空间环绕）与 `AV3A` 解码支持
- 10 段均衡器（内置预设与手绘频响曲线）、音量平衡（响度归一化）、空间音效
- **智能无缝过渡**：自动分析曲尾与曲首特征，平滑衔接下一首歌曲

### 全平台桌面体验

- 跨平台桌面歌词浮窗：支持横排 / 竖排 / 双行排版、逐字高亮、翻译显示、字体颜色自定义与鼠标穿透锁定
- **Linux 原生 Wayland 桌面歌词**：独立 Rust + GTK4 + `gtk4-layer-shell` 后端，支持真实背景模糊、穿透锁定、多显示器切换与全屏应用上显示歌词
- **Windows 任务栏集成**：原生 C++20/DirectComposition **任务栏歌词**与 Rust 原生**任务栏缩略图播放控制条**
- 系统媒体控制集成：Windows SMTC、Linux MPRIS、macOS Now Playing
- 系统托盘菜单（Linux / macOS 使用原生菜单）、关闭窗口行为可配置（退出 / 最小化到托盘）
- 可自定义录制的全局快捷键，窗口隐藏后仍可控制播放
- 双更新源自动更新（Cloudflare R2 + GitHub Releases）

## 为什么它在 Linux 上更值得用

很多音乐播放器对 Linux 的支持停留在“能跑起来”，缺少日常桌面集成。`KA Music` 尽量把 Linux 桌面用户真正在意的细节补齐：

- 提供 `x64` 与 `arm64` 双架构 `AppImage`，支持 Velopack 自动更新
- 除 Avalonia 跨平台浮窗外，内置基于 Rust + GTK4 + `gtk4-layer-shell` 的**原生 Wayland 桌面歌词**（设置 → 歌词 → 桌面 → 使用原生桌面歌词），支持背景模糊、锁定穿透、多屏切换与全屏覆盖
- 支持原生托盘菜单、MPRIS 媒体控制、PulseAudio/PipeWire 系统音频采集（听歌识曲）以及可选的系统标题栏装饰以提升不同窗口管理器下的拖动与缩放兼容性

## 常见问题

### 1. 为什么我本地运行时提示无法自动更新？

自动更新依赖 Velopack 安装。若你通过 `dotnet run`、Windows 便携 `.zip` 或手动解压 `.app.zip` 运行，应用会跳过自动更新检查。请使用 Releases 中的正式安装包（`.msi` / `.exe` / `.AppImage` / `-Setup.pkg`）。

### 2. 为什么未登录时不能播放在线歌曲？

当前在线播放要求有效登录态。你可以先登录酷狗账号，也可以在未登录状态下直接播放本地导入的歌曲。

### 3. 为什么应用显示名是 KA Music，但安装包名还是 KugouAvaloniaPlayer？

这是为了兼容历史版本升级链路。应用显示名可以继续优化，但安装包标识保持稳定，能避免老版本自动更新断链。

### 4. 无法播放怎么办？

获取不到播放链接请尝试重新登录；已获取到链接但无法播放，请检查并关闭系统代理或切换音频输出设备后重试。

### 5. Windows 下自动更新失败了怎么办？

检查是否手动移动过安装目录文件，或者是否安装到了 `Program Files`、`Windows`、`System` 等需要高权限写入的目录中；如需自定义安装位置，建议使用 `.msi` 安装包重新安装到非受限目录。

## 更新日志

完整版本历史请查看 [Releases](https://github.com/Linsxyx/KugouMusic.NET/releases)。

### v5.1.3
- 支持多平台每日推荐
- 新增一个勉强能用的由pc版改的移动端，不推荐使用，移动端建议使用flutter版的kamusic
- 修复部分已知问题

### v5.0.0
- UI全面升级，底部控制栏支持多种材质
- 酷狗历史记录同步云端，全面改造历史记录页面
- 支持听歌识曲
- 播放列表支持拖拽更改播放顺序
- 修复部分已知问题

### v4.3.0
- 优化导航栏相关交互
- 支持更多音频格式，增强多声道支持
- 修复部分页面显示效果
- 修复部分已知问题

## 开发者入口

这个仓库不只包含桌面播放器本体，也拆分并维护了围绕酷狗生态与跨平台播放的多套基础库与原生组件：

- `src/Apps/KugouAvaloniaPlayer`：Avalonia 桌面客户端（`KA Music`）
- `src/Apps/KaMusic.Cli`：终端 TUI 播放器（NativeAOT / npm `@linsxyx/kamusic`）
- `src/Apps/KgWebApi.Net`：基于 SDK 的 ASP.NET Core Web API 封装
- `src/Apps/KaMusic.Mobile` / `KaMusic.Android` / `KaMusic.iOS` / `KaMusic.Mobile.DesktopPreview`：实验性移动端共享 UI、Android/iOS 宿主与桌面预览宿主
- `src/Apps/AvaloniaSilkEffects.Showcase`：播放页 OpenGL 特效预览示例程序
- `src/Libraries/KuGou.Net`：酷狗业务 SDK（登录、搜索、歌单、歌词、榜单、听歌识曲、云盘、外部歌单解析等）
- `src/Libraries/KaMusic.Core`：零 UI 依赖的跨端纯核心层（领域模型、实例化存储、歌词引擎、推荐客户端等，供桌面/移动端/CLI 共享）
- `src/Libraries/KaMusic.AvaloniaCore`：Avalonia 跨端共享的 ViewModel、服务适配与资源层
- `src/Libraries/KaMusic.LocalRec`：零服务端本地多平台每日推荐引擎（网易云 / QQ 音乐 / YouTube Music）
- `src/Libraries/KaMusic.NowPlayingThemes`：沉浸式播放页主题实现
- `src/Libraries/AvaloniaSilkEffects`：基于 Silk.NET OpenGL 的播放页图形特效引擎
- `src/Libraries/SimpleAudio`：基于 ManagedBass 的跨平台音频播放、多声道适配、系统音频采集与智能过渡层
- `src/Libraries/AvaloniaLyrics`：Avalonia 歌词渲染控件库
- `src/Libraries/KugouPlayer.ListeningHistory`：本地播放历史存储、听歌统计与云端同步模块
- `src/Native/KuGou.Net.Native`：将 `KuGou.Net` 导出为 NativeAOT 友好的 C ABI（支持 Android `.so` 与 iOS `XCFramework`）
- `src/Native/KugouWaylandLyrics`：Linux 原生 Wayland 桌面歌词辅助程序（Rust + GTK4 + `gtk4-layer-shell`）
- `src/Native/KugouTaskbarNative`：Windows 任务栏缩略图工具栏原生动态库（Rust）
- `src/Native/KugouTaskbarLyricsNative`：Windows 任务栏歌词原生组件（C++20 / DirectComposition）

## 终端播放器 KaMusic.Cli

`KaMusic.Cli` 是终端 TUI 音乐播放器，已发布至 npm（包名：`@linsxyx/kamusic`），全平台（Windows / macOS / Linux）基于 NativeAOT 原生编译分发。

### 安装与运行

```bash
# 全局安装（推荐）
npm install -g @linsxyx/kamusic

# 启动播放器
kamusic

# 检查并更新到最新版本
kamusic update
```

或者免安装直接运行：

```bash
npx @linsxyx/kamusic
```

### 核心特性

- **多协议终端高清图片**：支持 Kitty、iTerm2、Sixel 与 UTF-8 半块字符（`▀`）降级渲染，按真实字符格像素比例缩放，在终端中直接显示登录二维码、专辑封面与歌单封面，并支持终端配色深浅自动适配。
- **逐字歌词与动感频谱**：支持 KRC 逐字高亮歌词，自带沉浸式播放页（按 `i` 开启，封面 + 歌词 + 实时音频频谱）。
- **完整音频与曲库功能**：每日推荐、私人 FM、探索发现、排行榜、搜索、我的歌单、**与桌面端共享本地音乐库**、单曲循环 / 随机播放、多声道适配、10 段均衡器与智能无缝过渡。
- **键盘与鼠标双交互**：全面支持键盘快捷键，同时支持终端鼠标点击、滚轮滚动与焦点切换。
- **独立会话持久化**：轻量独立的会话存储，Windows 端通过系统 DPAPI 加密保护登录态。

详细功能介绍、终端图片配置与快捷键完整列表请参考 [src/Apps/KaMusic.Cli/README.md](src/Apps/KaMusic.Cli/README.md)。

## 本地开发

项目使用 **.NET 10 SDK**（见 `global.json`）。Windows 桌面播放器目标为 `net10.0-windows10.0.19041.0`，其余主解决方案项目及非 Windows 桌面播放器目标为 `net10.0`。

```bash
git clone https://github.com/Linsxyx/KugouMusic.NET.git
cd KugouMusic.NET

dotnet restore KugouMusic.NET.slnx
dotnet build KugouMusic.NET.slnx

# 运行桌面客户端
dotnet run --project src/Apps/KugouAvaloniaPlayer/KugouAvaloniaPlayer.csproj
```

运行终端播放器：

```bash
dotnet run --project src/Apps/KaMusic.Cli/KaMusic.Cli.csproj
```

运行 Web API：

```bash
dotnet run --project src/Apps/KgWebApi.Net/KgWebApi.Net.csproj
```

Web API 文档（开发环境）：`http://localhost:5058/scalar/v1`

运行核心测试：

```bash
dotnet test src/Tests/KaMusic.Tests/KaMusic.Tests.csproj
dotnet test src/Tests/KaMusic.Cli.Tests/KaMusic.Cli.Tests.csproj
dotnet test src/Tests/SimpleAudio.Tests/SimpleAudio.Tests.csproj
dotnet test src/Tests/ListeningHistory.Tests/ListeningHistory.Tests.csproj
```

其他可选组件与移动端构建说明：
- Linux 原生 Wayland 桌面歌词构建见 [src/Native/KugouWaylandLyrics/README.md](src/Native/KugouWaylandLyrics/README.md)
- Windows 任务栏原生组件构建见 `.github/scripts/build-windows-native.ps1` 与 [src/Native/KugouTaskbarNative/README.md](src/Native/KugouTaskbarNative/README.md)
- 实验性移动端（`KaMusic.Android` / `KaMusic.iOS`）未纳入主解决方案 `KugouMusic.NET.slnx`，以免桌面开发强制安装移动 workload；可在桌面快速预览 UI（`dotnet run --project src/Apps/KaMusic.Mobile.DesktopPreview/KaMusic.Mobile.DesktopPreview.csproj`），iOS 构建步骤见 [src/Apps/KaMusic.iOS/README.md](src/Apps/KaMusic.iOS/README.md)

## 仓库结构

```text
KugouMusic.NET
├─ src
│  ├─ Apps
│  │  ├─ KugouAvaloniaPlayer           # Avalonia 桌面客户端 (KA Music)
│  │  ├─ KaMusic.Cli                   # 终端 TUI 播放器
│  │  ├─ KgWebApi.Net                  # ASP.NET Core Web API
│  │  ├─ KaMusic.Mobile                # 实验性移动端共享 UI
│  │  ├─ KaMusic.Android               # Android 版（实验性）
│  │  ├─ KaMusic.iOS                   # iOS 版（实验性）
│  │  ├─ KaMusic.Mobile.DesktopPreview # 移动端桌面预览宿主
│  │  └─ AvaloniaSilkEffects.Showcase  # OpenGL 播放页特效示例
│  ├─ Libraries
│  │  ├─ KuGou.Net                     # 酷狗业务 SDK
│  │  ├─ KaMusic.Core                  # 零 UI 跨端纯核心层
│  │  ├─ KaMusic.AvaloniaCore          # Avalonia 跨端共享 ViewModel 与适配层
│  │  ├─ KaMusic.LocalRec              # 本地多平台每日推荐引擎
│  │  ├─ KaMusic.NowPlayingThemes      # 沉浸式播放页主题
│  │  ├─ AvaloniaSilkEffects           # OpenGL 图形特效引擎
│  │  ├─ SimpleAudio                   # 音频播放、采集与音效层
│  │  ├─ AvaloniaLyrics                # Avalonia 歌词控件
│  │  └─ KugouPlayer.ListeningHistory  # 播放历史统计与云端同步
│  ├─ Native
│  │  ├─ KuGou.Net.Native              # NativeAOT C ABI 导出层
│  │  ├─ KugouWaylandLyrics            # Linux Wayland 原生桌面歌词 (Rust/GTK4)
│  │  ├─ KugouTaskbarNative            # Windows 任务栏缩略图工具栏 (Rust)
│  │  └─ KugouTaskbarLyricsNative      # Windows 任务栏歌词 (C++20)
│  └─ Tests                            # 各模块单元测试
├─ tools                               # 移动端 BASS 依赖脚本与 iOS 打包脚本
└─ docs/images                         # README 截图资源
```

## 交流群

- QQ群：1081635731

## 👍 灵感来源

- [KuGouMusicApi](https://github.com/MakcRe/KuGouMusicApi)
- [folia-major](https://github.com/chthollyphile/folia-major)

## ⚠️ 免责声明

本项目是基于公开 API 接口开发的第三方音乐客户端，仅供个人学习和技术研究使用。
- **数据来源**：所有音乐数据通过公开接口获取，本项目不存储、不传播任何音频文件
- **版权声明**：音乐内容版权归原平台及版权方所有，请尊重知识产权，支持正版音乐
- **使用限制**：禁止将本项目用于任何商业用途或违法行为
- **责任声明**：因使用本项目产生的任何法律纠纷或损失，均由使用者自行承担
- **争议处理**：如果官方音乐平台觉得本项目不妥，请通过 Issues 联系

## Star History

<a href="https://www.star-history.com/?repos=Linsxyx%2FKugouMusic.NET&type=timeline&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=Linsxyx/KugouMusic.NET&type=timeline&theme=dark&legend=top-left&sealed_token=wzW4_hbpIKDoQdW7tn5bcNpH6c7DFxIYPqvGh2wibQkklM_uKiVmIdmh3NvI12WBJghhp-mskCsRaaDsIxRzwtZMEQnAtlp5BOhGfj0tb29oSa9jzx0ACg" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=Linsxyx/KugouMusic.NET&type=timeline&legend=top-left&sealed_token=wzW4_hbpIKDoQdW7tn5bcNpH6c7DFxIYPqvGh2wibQkklM_uKiVmIdmh3NvI12WBJghhp-mskCsRaaDsIxRzwtZMEQnAtlp5BOhGfj0tb29oSa9jzx0ACg" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=Linsxyx/KugouMusic.NET&type=timeline&legend=top-left&sealed_token=wzW4_hbpIKDoQdW7tn5bcNpH6c7DFxIYPqvGh2wibQkklM_uKiVmIdmh3NvI12WBJghhp-mskCsRaaDsIxRzwtZMEQnAtlp5BOhGfj0tb29oSa9jzx0ACg" />
 </picture>
</a>
