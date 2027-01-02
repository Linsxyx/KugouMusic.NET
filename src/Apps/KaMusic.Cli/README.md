# KaMusic.Cli 终端播放器

`KaMusic.Cli` 是酷狗音乐概念版终端 TUI 播放器，自带差量渲染器与多协议终端图片引擎，支持沉浸式 KRC 逐字歌词、实时频谱可视化、智能无缝过渡与多账号登录。已发布至 npm（包名：`@linsxyx/kamusic`），全平台 NativeAOT 原生编译分发，无需预装 .NET 运行时。

## 安装与运行

### 方式一：通过 npm 安装（推荐，免 .NET 运行时）

支持 Windows (`x64`/`arm64`)、Linux (`x64`/`arm64`) 与 macOS (`x64`/`arm64`)：

```bash
# 全局安装
npm install -g @linsxyx/kamusic

# 启动播放器
kamusic

# 检查并一键更新到最新版本
kamusic update
```

或者无需安装直接运行：

```bash
npx @linsxyx/kamusic
```

### 方式二：源码编译运行（开发者，需 .NET 10 SDK）

在仓库根目录执行：

```bash
dotnet run --project src/Apps/KaMusic.Cli/KaMusic.Cli.csproj
```

### 非交互子命令、状态栏流与 Shell 补全

无需初始化音频引擎，毫秒级响应，自动路由到当前正在播放（或最近活跃）的本机 CLI / 桌面端实例（也可用 `--target cli|desktop` 指定）：

```bash
# 查看播放状态（无实例运行时输出 {"running":false,"state":"stopped"} 且退出码 0，适合 Waybar / SketchyBar）
kamusic status
kamusic status --json

# 播放控制（无运行实例时返回退出码 2）
kamusic play | pause | toggle | next | prev
kamusic like [--unlike]
kamusic seek +10          # 支持 +10 / -10 / 01:20 / 90
kamusic vol +5            # 支持 0..100 / +5 / -5
kamusic sleep 30m         # 支持 15m / 30 / track（播完当前曲）/ off
kamusic lyric-offset +200 # 支持 +200 / -200 / reset（毫秒）

# 歌词输出与实时推送流（适合状态栏 / 桌面歌词脚本）
kamusic lyrics
kamusic lyrics --follow
kamusic lyrics --follow --json

# 生成 Shell 自动补全脚本
kamusic completions zsh   # 支持 zsh / bash / fish / pwsh
```

> CLI 与桌面端默认同时开启本机 IPC（Unix Domain Socket / Windows Named Pipe，100% 兼容 Windows 7，无防火墙弹窗），任一端开播时自动向另一端发送暂停实现互斥接棒；双方设置页均支持关闭。

### 诊断与离屏预览命令

```bash
# 运行二维码提取、图片协议编码与离屏 UI 自检
kamusic --self-test
# 源码方式：dotnet run --project src/Apps/KaMusic.Cli/KaMusic.Cli.csproj -- --self-test

# 在当前终端直接预览本地或远程图片
kamusic --preview-image <path-or-url>
# 源码方式：dotnet run --project src/Apps/KaMusic.Cli/KaMusic.Cli.csproj -- --preview-image <path-or-url>
```

## 系统依赖说明 (Linux)

- **音频输出**：基于 BASS 音频库，Linux 环境需具备 ALSA / PulseAudio / PipeWire 库支持（大多数桌面发行版默认自带，若缺少可安装 `libasound2` 或 `pulseaudio`）。
- **字体与编码**：建议终端使用支持 Unicode 符号的 Nerd Font 字体，并开启 UTF-8 编码。

## 终端图片显示

播放器支持在终端内直接显示**登录二维码、用户头像、歌单封面、右侧正在播放封面、沉浸页大尺寸专辑封面**，并从封面提取主题强调色。

支持的图片协议（可在运行时按 `p` 或在设置页切换，也可通过环境变量 `KGTEST_IMAGE` 指定）：

| 模式 | 适用终端 | 说明 |
| --- | --- | --- |
| `Auto` | 自动检测 | 根据 `TERM` / `TERM_PROGRAM` / `KITTY_WINDOW_ID` / `WEZTERM_EXECUTABLE` 自动选择 |
| `Kitty` | Kitty、Ghostty、WezTerm | Kitty Graphics Protocol 高清位图 |
| `ITerm` | iTerm2、WezTerm | OSC 1337 内联高清位图 |
| `Sixel` | foot、mlterm、Windows Terminal 等 | Sixel 调色板位图 |
| `Blocks` | 任意支持 UTF-8 与 ANSI 颜色的终端 | `▀` 上下半块字符每格双像素采样；二维码则还原模块矩阵绘制，保证可扫码 |
| `Off` | 纯文本模式 | 关闭所有图片渲染 |

图片按终端字符格的真实像素比例缩放：Unix 终端通过 `ioctl(TIOCGWINSZ)` 读取窗口像素尺寸换算出字符格大小，
Kitty / iTerm2 协议再按该比例生成位图，避免图片被横向或纵向拉伸；纯字符块模式同样按真实比例排版。
Windows 终端无法探测时回退到常见的 1:2 字符格，可用 `KGTEST_CELL_SIZE=10x20` 手动指定。
运行中会重新检查字符格像素尺寸；调整字体或行距后，即使行列数不变，也会重新布局并发送图片。

颜色深度默认自动检测：支持 24-bit TrueColor 的终端输出真彩序列，`Apple_Terminal` 等降级为 xterm-256 色；
Linux 虚拟终端（`TERM=linux`、`console`、`vt*`、`dumb` 等）只有 16 色，会进一步降级为 ANSI 16 色，否则终端会
丢弃 256 色/真彩序列，导致选中行的背景色消失。也可用 `KGTEST_COLOR=16|ansi|256|truecolor` 强制指定。
设置页与列表一样用 `▸` 标记当前条目，因此在纯 16 色终端里也能分辨选中项。

## 页面

- `1` `每日推荐`
- `2` `私人 FM`
- `3` `探索发现`（整合官方推荐歌曲卡片、歌单广场与分类标签筛选、榜单精选与巅峰榜单墙，支持二维卡片网格与钻取）
- `4` `本地音乐`（与桌面客户端共享 `kugou-player.db` 本地曲库，支持导入本地音频目录/单曲、读取内嵌封面与歌词、免登录直接播放）
- `5` `搜索`（同时检索本地曲库与在线曲库，支持「歌曲 / 歌单 / 专辑 / 歌手」四分类，按 `v` 或 `[` / `]` 切换）
- `6` `我的歌单`（支持新建在线歌单 `c`、删除歌单或从歌单移除曲目 `x`）
- `7` `播放队列`（与桌面客户端共享持久化播放队列，支持 `J`/`K` 或 `Shift+↑`/`↓` 调序、`P` 定位当前曲、`C` 清空、`z` 撤回清空）
- `8` `设置`（音质、输出设备切换、多声道适配、倍速播放、音量平衡/响度归一化、环绕音效、智能无缝过渡、歌词模式、图片协议、主题配色与预设、全局歌词偏移、设备断开自动暂停、本机 IPC 联动控制、更新与 10 段 EQ 预设/微调）
- `9` `账号与登录`（内嵌扫码登录、短信验证码登录、60 秒倒计时与多账号选择；未登录播放在线歌曲时自动弹窗引导登录）
- `0` `听歌历史`（读取共享 `kugou-player.db` 听歌记录，展示近 7 天 / 近 30 天 / 今年 / 全部的时长与 24h 节律统计，以及最近播放、常听歌曲、常听歌手三视图）

## 系统媒体控制

- **Linux**：自动接入 MPRIS2 D-Bus（`org.mpris.MediaPlayer2.KaMusicCli`），支持系统媒体键与 `playerctl` 双向控制，并通过 `xesam:asText` 暴露当前歌曲标准 LRC 歌词供 Waybar / 桌面歌词组件读取。
- **macOS**：自动接入系统控制中心与锁屏「正在播放」（`MPNowPlayingInfoCenter` / `MPRemoteCommandCenter`），支持耳机线控与键盘媒体键。
- **Windows**：为确保 Windows 7 兼容性，CLI 保持纯 `net10.0` 编译且不引入静态 WinRT/SMTC 依赖，系统媒体控制默认不启用。
- 如在无头/SSH 环境下希望关闭系统媒体控制，可设置环境变量 `KAMUSIC_DISABLE_MEDIA_SESSION=1`。

## 快捷键

| 快捷键 | 功能 |
| --- | --- |
| `↑` / `↓` / `←` / `→` (`h`/`j`/`k`/`l`) | 列表移动选择；探索发现页中二维移动卡片焦点 |
| `[` / `]` 与 `,` / `.` | 探索/歌手/搜索/历史页切换标签栏；其他页面分别用于快退/快进 10 秒与调节播放倍速（0.5x ~ 2.0x） |
| `PgUp` / `PgDn` / `Home` / `End` | 列表翻页 / 跳到首尾 |
| `Tab` | 在导航栏与内容区之间切换焦点 |
| `1` - `9` / `0` | 直接切换到对应页面（`0` 为听歌历史与统计） |
| `Enter` | 播放歌曲 / 打开探索卡片、歌单或专辑 / 打开歌手主页 / 触发按钮 |
| `Backspace` / `Esc` | 从歌手主页、专辑、歌单或卡片详情返回上一层 / 关闭弹窗 / 切换焦点 |
| `o` / `c` / `x`（本地音乐 & 我的歌单） | 本地导入目录或单曲 / 新建本地或在线歌单 / 删除歌单或移除曲目 |
| `J` / `K`（`Shift+↑`/`↓`）、`P`、`C`、`z`（队列页） | 上下调整队列顺序 / 定位当前播放曲目 / 清空队列 / 撤回清空队列 |
| `Space` | 播放 / 暂停 |
| `n` / `b` | 下一首 / 上一首（当前曲播放超过 3 秒时先重头播当前曲） |
| `+` / `-` | 调节音量；设置页内调节当前项或 EQ 增益 |
| `a` | 将当前选中或正在播放的歌曲加入“下一首播放” |
| `f` | 添加到歌单（弹出自建歌单与“我喜欢”供选择添加） |
| `g` | 跳转当前选中或正在播放歌曲的歌手主页（热门/最新/专辑） |
| `w` | 打开当前选中或正在播放歌曲的评论弹窗（支持热评/最新/全部与翻页） |
| `s` | 歌手页内切换热门/最新排序；其他页面切换随机播放 |
| `x` / `Delete` | 在播放队列页移除选中歌曲；在本地音乐或我的歌单页删除歌单/移除曲目 |
| `v` | 切换搜索分类（歌曲/歌单/专辑/歌手）、历史标签、歌手单曲/专辑或私人 FM 曲池 |
| `m` | 在私人 FM 页切换模式；在听歌历史页切换统计周期（近 7 天/30 天/今年/全部） |
| `/` | 打开非阻塞全局搜索弹窗 |
| `\` 或 `Ctrl+F` | 开启当前列表页内模糊与拼音首字母实时筛选（不覆盖全局搜索） |
| `Ctrl+K` 或 `;` | 打开统一动作/命令面板（睡眠定时、歌词偏移、列表排序、主题预设、输出设备等） |
| `i` | 进入 / 退出沉浸式播放页（封面 + KRC 逐字高亮歌词 + 频谱；支持 `j`/`k` 手动浏览歌词按 `Enter` 跳转、`<`/`>` 微调单曲偏移、`0` 归零） |
| `p` | 循环切换终端图片协议（队列页中大写 `P` 定位当前曲） |
| `s` / `R` / `t` / `l` | 随机播放 / 单曲循环 / 智能无缝过渡 / 歌词模式切换 |
| `d` | 私人 FM 中标记“不喜欢”并切到下一首 |
| `F5` / `F6` / `L` (`F9`) | 扫码登录 / 手机验证码登录 / 退出登录 |
| `r` / `R` | 刷新当前页面（本地音乐页同时重扫文件夹）/ 切换单曲循环（沉浸页中 `r`/`R` 均切换单曲循环） |
| `?` | 打开快捷键帮助弹窗 |
| `q` | 返回上一层或退出程序 |
