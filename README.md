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

项目基于 **.NET 10 / 11 + Avalonia** 打造，尽量提供一致的全平台桌面体验，而不是浏览器套壳式客户端。因为作者长期使用 Arch Linux 和 Windows 双系统，而 Linux 上又缺少一款体验完整的酷狗音乐播放器，这个项目就这样诞生了。

> 注：“最好用、最轻量”是项目目标与设计方向。

## 快速开始

- 下载地址：[Releases](https://github.com/Linsxyx/KugouMusic.NET/releases)
- 问题反馈：[Issues](https://github.com/Linsxyx/KugouMusic.NET/issues)
- 桌面客户端：`KugouAvaloniaPlayer`（前往 [Releases](https://github.com/Linsxyx/KugouMusic.NET/releases) 下载）
- 终端播放器：`KaMusic.Cli`（npm 全局安装 `npm i -g @linsxyx/kamusic` 或 `npx @linsxyx/kamusic`）
- 开发者入口：`KuGou.Net` / `KgWebApi.Net` / `SimpleAudio` / `AvaloniaLyrics`
- 安卓版，[项目地址](https://github.com/umr-xiaomai/kgka_Music_hl)

## 为什么值得用

- 更轻：基于 Avalonia 原生桌面栈，不走 Electron 路线，安装包体积小
- 更像桌面播放器：托盘、桌面歌词、关闭行为、自动更新这些桌面交互是完整的
- 对 Linux 更友好，在Linux也能拥有和其他平台一样的托盘和歌词悬浮窗体验
- 酷狗生态能力完整：登录、推荐、榜单、歌单、搜索、歌词、VIP 状态都已接入
- 私有媒体库也能接入：支持导入 Jellyfin 音乐媒体库，按专辑生成本地歌单
- 搬家无压力：支持解析并导入网易云音乐、QQ 音乐歌单，轻松迁移歌单
- 播放控制更到位：播放队列、随机模式、热切音质、10 段均衡器都可用
- 智能过渡：在PC端也能体验到丝滑的智能过渡效果

## 页面展示

### 主界面

每日推荐、私人FM。

![主界面](docs/images/main.png)



### 桌面歌词

Apple Music风味的滚动歌词，支持在线歌词和本地歌词，歌词浮窗全平台体验一致。

![歌词界面](docs/images/lyrics.gif)


## 下载与平台支持

### 桌面客户端 (Avalonia)

请前往 [Releases](https://github.com/Linsxyx/KugouMusic.NET/releases) 下载最新版本。

- Windows x64：`KugouAvaloniaPlayer-win-x64.exe`
- Linux x64：`KugouAvaloniaPlayer-linux-x64.AppImage`
- Linux arm64（手动更新包）：`KugouAvaloniaPlayer-linux-arm64.tar.gz`
- macOS arm64 安装包：`KugouAvaloniaPlayer-mac-arm64-Setup.pkg`
- macOS arm64（手动更新包）：`KugouAvaloniaPlayer-mac-arm64.app.zip`
- macOS x64（手动更新包）：`KugouAvaloniaPlayer-mac-x64.app.zip`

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
- Windows: `x64` / `arm64`
- Linux: `x64` / `arm64`
- macOS: Apple Silicon (`arm64`) / Intel (`x64`)

### Linux SQLite 依赖

Linux x64 / arm64 使用系统 SQLite（`libsqlite3.so.0`），不随播放器打包 SQLite 原生库。UOS / Debian / Ubuntu 如缺少该库，可安装运行时包：

```bash
sudo apt install libsqlite3-0
```

Windows 和 macOS 继续使用随程序附带的 SQLite。

### 自动更新

项目通过 **Velopack + GitHub Releases** 提供更新能力。

- 支持自动更新的架构：
  - Windows x64（`KugouAvaloniaPlayer-win-x64.exe`）
  - Linux x64（`KugouAvaloniaPlayer-linux-x64.AppImage`）
  - macOS arm64（`KugouAvaloniaPlayer-mac-arm64-Setup.pkg`）
- 不支持自动更新的架构（仅手动更新）：
  - Linux arm64（`KugouAvaloniaPlayer-linux-arm64.tar.gz`）
  - macOS x64（`KugouAvaloniaPlayer-mac-x64.app.zip`）
- 手动更新方式：
  - 下载对应架构的新压缩包
  - 解压后覆盖旧程序目录，或迁移到新目录运行
  - 手动更新不会自动提示，请定期关注 Releases

### macOS 说明

当前 macOS 安装包未签名，如遇到 Gatekeeper 拦截，可执行：

```bash
xattr -dr com.apple.quarantine /Applications/KugouAvaloniaPlayer.app
```

如果 `KugouAvaloniaPlayer-mac-arm64-Setup.pkg` 无法安装，可以改用 `KugouAvaloniaPlayer-mac-arm64.app.zip` 解压运行；`KugouAvaloniaPlayer-mac-x64.app.zip` 本身就是手动更新包，不支持自动更新。

## 核心功能

### 在线内容

- 手机号验证码登录
- 二维码扫码登录
- 登录持久化与自动恢复
- 每日推荐
- 发现歌单与推荐内容
- 排行榜与榜单歌曲分页
- 歌手详情页
- 搜索歌曲、歌单、专辑
- 用户信息与 VIP 状态展示

### 本地音乐库

- 本地音乐库首页，集中管理本地歌单、导入文件夹和 Jellyfin 媒体库
- 可导入本地音乐文件夹，上千首歌曲也能快速导入
- 支持刷新已导入的本地文件夹和 Jellyfin 媒体库
- 支持为本地歌单和本地歌曲设置封面
- 支持匹配歌词与歌手
- 未登录可播放本地歌曲
- 支持 `MP3`、`FLAC`、`WAV`、`OGG`、`M4A`、`AAC`、`WEBM`、`DSF`、`DFF` 等音频格式
- 支持本地 KRC / LRC / VTT / QRC 歌词

### 桌面体验

- 桌面歌词浮窗
- 歌词逐字高亮与进度动画
- 系统托盘菜单
- 关闭行为可配置：退出程序 / 最小化到托盘
- 自动更新

### 播放控制与音质

- 在线歌曲播放
- 播放队列管理
- 下一首播放 / 随机模式
- 热切播放音质
- 10 段均衡器，支持预设与自定义
- 收藏当前歌曲、在线歌单增删改

### 跨平台支持

- Windows、Linux、macOS 三端可运行
- Linux 提供 `AppImage`
- 桌面歌词鼠标穿透支持跨平台实现

## 为什么它在 Linux 上更值得用

很多音乐播放器对于Linux的支持很差，无法拥有和其他平台一样的体验。`KA Music` 的目标不是停留在能运行，而是尽量把 Linux 桌面用户真正会在意的体验补齐，托盘、桌面歌词、本地播放、基础设置和日常交互都要可用，歌词悬浮窗能像Windows平台一样鼠标穿透、置顶、透明。

## 常见问题

### 1. 为什么我本地运行时提示无法自动更新？

自动更新依赖 Velopack 安装。若你通过 `dotnet run` 或手动复制文件运行，应用会跳过自动更新检查。请使用 Releases 安装包安装。

### 2. 为什么未登录时不能播放在线歌曲？

当前在线播放要求有效登录态。你可以先登录，也可以直接播放本地导入的歌曲。

### 3. 为什么应用显示名是 KA Music，但安装包名还是 KugouAvaloniaPlayer？

这是为了兼容历史版本升级链路。应用显示名可以继续优化，但安装包标识保持稳定，能避免老版本升级断链。

### 4. 无法播放怎么办？

获取不到 url 重新登录,获取到url但播放不了关掉系统代理

### 5. Windows下自动更新失败了怎么办

检查是否移动文件，或者检查是否安装到了Program Files 或 Windows 或 System 这类的高权限目录下。



## 更新日志

完整版本历史请查看 [Releases](https://github.com/Linsxyx/KugouMusic.NET/releases)。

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

### v4.2.0
- 播放页新增两个仿Folia播放器的播放主题
- 修复排行榜获取失败
- 部分页面支持esc返回
- 优化设置页面
- 修复部分已知问题

## 开发者入口
这个仓库不只有播放器本体，也包含围绕酷狗能力做的几个底层项目。

- `src/Apps/KugouAvaloniaPlayer`：Avalonia 桌面客户端，也就是现在的 `KA Music`
- `src/Apps/KaMusic.Cli`：终端 TUI 播放器
- `src/Libraries/KuGou.Net`：酷狗业务 SDK，封装登录、搜索、歌单、歌词、榜单、用户等能力
- `src/Apps/KgWebApi.Net`：基于 SDK 的 ASP.NET Core Web API 封装
- `src/Libraries/SimpleAudio`：基于 ManagedBass 的跨平台播放与音效层
- `src/Libraries/AvaloniaLyrics`：歌词控件库
- `src/Native/KuGou.Net.Native`：把 SDK 能力导出为 Native AOT 友好的 C ABI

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

- **多协议终端高清图片**：支持 Kitty、iTerm2、Sixel 与 UTF-8 半块字符（`▀`）降级渲染，在终端中直接显示登录二维码、专辑封面与歌单封面。
- **逐字歌词与动感频谱**：支持 KRC 逐字高亮歌词，自带沉浸式播放页（按 `i` 开启，封面 + 歌词 + 实时音频频谱）。
- **完整音频功能**：每日推荐、私人 FM、发现歌单、排行榜、搜索、我的歌单、10 段均衡器与智能无缝过渡。
- **键盘与鼠标双交互**：全面支持键盘快捷键，同时支持终端鼠标点击、滚轮滚动与焦点切换。
- **独立会话持久化**：使用轻量独立的会话存储，Windows 端通过系统 DPAPI 加密保护登录态。

详细功能介绍、终端图片配置与快捷键完整列表请参考 [src/Apps/KaMusic.Cli/README.md](src/Apps/KaMusic.Cli/README.md)。

## 本地开发

项目仅支持 .NET 10，建议本地开发安装稳定版 .NET 10 SDK，CI 使用 .NET 10 SDK。Windows 播放器目标为 `net10.0-windows10.0.19041.0`，其余项目及非 Windows 播放器目标为 `net10.0`。

```bash
git clone https://github.com/Linsxyx/KugouMusic.NET.git
cd KugouMusic.NET

dotnet restore KugouMusic.NET.slnx
dotnet build KugouMusic.NET.slnx

dotnet run --project src/Apps/KugouAvaloniaPlayer/KugouAvaloniaPlayer.csproj
```

如需运行终端播放器：

```bash
dotnet run --project src/Apps/KaMusic.Cli/KaMusic.Cli.csproj
```

如需运行 Web API：

```bash
dotnet run --project src/Apps/KgWebApi.Net/KgWebApi.Net.csproj
```

Web API 文档（开发环境）：`http://localhost:5058/scalar/v1`

## 仓库结构

```text
KugouMusic.NET
├─ src
│  ├─ Apps
│  │  ├─ KugouAvaloniaPlayer   # Avalonia 桌面客户端
│  │  ├─ KaMusic.Cli           # 终端 TUI 播放器
│  │  └─ KgWebApi.Net          # ASP.NET Core Web API
│  ├─ Libraries
│  │  ├─ KuGou.Net             # 核心 SDK
│  │  ├─ SimpleAudio           # 音频播放与音效层
│  │  └─ AvaloniaLyrics        # Avalonia 歌词控件
│  └─ Native
│     └─ KuGou.Net.Native      # Native AOT 导出层
└─ docs/images           # README 截图资源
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
