using KaMusic.Cli.Graphics;
using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KaMusic.Cli.Tui;
using KaMusic.Core.Lyrics;
using KuGou.Net.Abstractions.Models;
using SimpleAudio;

namespace KaMusic.Cli.Views;

// 主界面四栏与覆盖层的绘制逻辑（导航栏、内容区、右侧正在播放、底部进度栏、搜索框与帮助弹窗）。

internal static class WorkspaceViews
{
    public static void RenderNavigation(
        Canvas canvas,
        Rect area,
        IReadOnlyList<TerminalPage> pages,
        TerminalPage currentPage,
        TerminalUserProfile profile,
        TerminalUpdateService updater,
        bool focused,
        Theme theme)
    {
        var border = focused ? new CellStyle(theme.Accent) : theme.BorderStyle;
        canvas.Box(area, border, "导航", focused ? theme.AccentBold : theme.MutedStyle);
        var inner = area.Inset(1, 1);
        if (inner.IsEmpty)
        {
            return;
        }

        var y = inner.Y;
        canvas.Spans(inner.X + 1, y++, inner.W - 2,
            ("♪ KA Music ", theme.AccentBold),
            ($"v{updater.CurrentVersion}", theme.FaintStyle));

        var userIcon = profile.IsLoggedIn ? "● " : "○ ";
        var userColor = profile.IsLoggedIn ? theme.Playing : theme.Warning;
        canvas.Spans(inner.X + 1, y++, inner.W - 2,
            (userIcon, new CellStyle(userColor)),
            (profile.Name, theme.MutedStyle));
        if (updater.HasUpdate && !string.IsNullOrEmpty(updater.LatestVersion))
        {
            canvas.Text(inner.X + 1, y++, $"↑ 新版 v{updater.LatestVersion} (按U)",
                new CellStyle(theme.Warning, Attr: TextAttr.Bold), inner.W - 2);
        }
        else
        {
            y++;
        }

        for (var i = 0; i < pages.Count && y < inner.Bottom; i++)
        {
            var page = pages[i];
            var active = page == currentPage;
            var rowRect = new Rect(inner.X, y, inner.W, 1);
            var bg = active ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;
            var style = active
                ? new CellStyle(theme.Text, bg, TextAttr.Bold)
                : theme.TextStyle;
            var numStyle = active
                ? new CellStyle(theme.Accent, bg, TextAttr.Bold)
                : theme.FaintStyle;

            if (bg.HasValue)
            {
                canvas.Fill(rowRect, style);
            }

            var keyLabel = i < 9 ? $"{i + 1} " : "0 ";
            canvas.Spans(inner.X + 1, y, inner.W - 2,
                (keyLabel, numStyle),
                (PageTitle(page), style));
            y++;
        }

        var footerY = inner.Bottom - 6;
        if (footerY > y)
        {
            canvas.HLine(inner.X + 1, footerY++, inner.W - 2, theme.FaintStyle);
            canvas.Text(inner.X + 1, footerY++, "/ 搜索  \\ 页内筛选", theme.FaintStyle, inner.W - 2);
            canvas.Text(inner.X + 1, footerY++, "Ctrl+K/; 命令面板", theme.FaintStyle, inner.W - 2);
            canvas.Text(inner.X + 1, footerY++, "Space 暂停  n/b 切歌", theme.FaintStyle, inner.W - 2);
            canvas.Text(inner.X + 1, footerY++, "i 沉浸页  f 加歌单", theme.FaintStyle, inner.W - 2);
            canvas.Text(inner.X + 1, footerY++, "p 图片协议 ? 帮助", theme.FaintStyle, inner.W - 2);
            canvas.Text(inner.X + 1, footerY, "q / Esc 返回或退出", theme.FaintStyle, inner.W - 2);
        }
    }

    public static void RenderSongs(
        Canvas canvas,
        Rect area,
        string title,
        string? subtitle,
        IReadOnlyList<TerminalSongItem> songs,
        int selectedIndex,
        bool focused,
        bool isLoading,
        Theme theme)
    {
        var border = focused ? new CellStyle(theme.Accent) : theme.BorderStyle;
        var header = string.IsNullOrWhiteSpace(subtitle) ? title : $"{title} · {subtitle}";
        canvas.Box(area, border, header, focused ? theme.AccentBold : theme.Bold);
        var inner = area.Inset(2, 1);
        if (inner.H < 2 || inner.W < 16)
        {
            return;
        }

        if (isLoading)
        {
            canvas.TextAligned(inner, inner.Y + inner.H / 2, "正在加载...", theme.AccentStyle, 1);
            return;
        }

        RenderSongsTable(canvas, inner, songs, selectedIndex, focused, theme);
    }

    public static void RenderPlaylists(
        Canvas canvas,
        Rect area,
        string title,
        string? subtitle,
        IReadOnlyList<TerminalPlaylistItem> playlists,
        int selectedIndex,
        bool focused,
        bool isLoading,
        ImageCache images,
        Theme theme,
        string? emptyMessage = null)
    {
        var border = focused ? new CellStyle(theme.Accent) : theme.BorderStyle;
        var header = string.IsNullOrWhiteSpace(subtitle) ? title : $"{title} · {subtitle}";
        canvas.Box(area, border, header, focused ? theme.AccentBold : theme.Bold);
        var inner = area.Inset(2, 1);
        if (inner.H < 2 || inner.W < 16)
        {
            return;
        }

        // 若选中项有封面且空间足够，在顶部展示歌单详情与封面预览。
        var listArea = inner;
        if (selectedIndex >= 0 && selectedIndex < playlists.Count && inner.H >= 14 &&
            canvas.ImageMode != TerminalImageMode.Off)
        {
            var current = playlists[selectedIndex];
            var preview = inner.TakeTop(5);
            var artBox = new Rect(preview.X, preview.Y, 10, 5);
            var cover = images.Get(current.Cover);
            if (cover != null)
            {
                canvas.Image("playlist-preview", artBox, cover);
            }
            else
            {
                canvas.Box(artBox, theme.FaintStyle);
                canvas.TextAligned(artBox, artBox.Y + 2, "COVER", theme.FaintStyle, 1);
            }

            var infoX = artBox.Right + 2;
            var infoW = Math.Max(0, preview.Right - infoX);
            canvas.Text(infoX, preview.Y + 1, current.Name, theme.Bold, infoW);
            canvas.Text(infoX, preview.Y + 2, current.Subtitle, theme.MutedStyle, infoW);
            var actionText = current.Kind == TerminalPlaylistKind.Local
                ? $"共 {current.Count} 首 · Enter 打开 · o 导入音频 · c 新建歌单 · x 删除"
                : current.Count > 0 ? $"共 {current.Count} 首 · 按 Enter 打开" : "按 Enter 打开歌单";
            canvas.Text(infoX, preview.Y + 3, actionText, theme.AccentStyle, infoW);
            canvas.HLine(inner.X, preview.Bottom, inner.W, theme.FaintStyle);
            listArea = inner.SkipTop(6);
        }

        var numW = 4;
        var countW = 7;
        var rest = Math.Max(10, listArea.W - numW - countW - 3);
        var subW = Math.Clamp(rest / 3, 12, 26);
        var nameW = Math.Max(10, rest - subW);

        var x = listArea.X;
        canvas.Text(x, listArea.Y, "#", theme.MutedStyle, numW);
        x += numW + 1;
        canvas.Text(x, listArea.Y, "歌单 / 榜单", theme.MutedStyle, nameW);
        x += nameW + 1;
        canvas.Text(x, listArea.Y, "说明", theme.MutedStyle, subW);
        x += subW + 1;
        canvas.Text(x, listArea.Y, "曲目", theme.MutedStyle, countW);
        canvas.HLine(listArea.X, listArea.Y + 1, listArea.W, theme.FaintStyle);

        var rowsArea = listArea.SkipTop(2);
        if (isLoading)
        {
            canvas.TextAligned(rowsArea, rowsArea.Y + rowsArea.H / 2, "正在加载...", theme.AccentStyle, 1);
            return;
        }

        if (playlists.Count == 0)
        {
            canvas.TextAligned(
                rowsArea,
                rowsArea.Y + rowsArea.H / 2,
                string.IsNullOrWhiteSpace(emptyMessage) ? "暂无歌单" : emptyMessage,
                theme.MutedStyle,
                1);
            return;
        }

        var visible = Math.Max(1, rowsArea.H);
        var start = ComputeScrollStart(selectedIndex, playlists.Count, visible);
        for (var row = 0; row < visible && start + row < playlists.Count; row++)
        {
            var idx = start + row;
            var item = playlists[idx];
            var selected = idx == selectedIndex;
            var y = rowsArea.Y + row;
            var bg = selected ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;
            if (bg.HasValue)
            {
                canvas.Fill(new Rect(rowsArea.X - 1, y, rowsArea.W + 2, 1), new CellStyle(Bg: bg));
            }

            var primary = new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None);
            var secondary = new CellStyle(theme.Muted, bg);
            var col = rowsArea.X;
            canvas.Text(col, y, selected ? "▸" : $"{idx + 1}", primary, numW);
            col += numW + 1;
            canvas.Text(col, y, item.Name, primary, nameW);
            col += nameW + 1;
            canvas.Text(col, y, item.Subtitle, secondary, subW);
            col += subW + 1;
            canvas.Text(col, y, item.Count > 0 ? item.Count.ToString() : "-", secondary, countW);
        }
    }

    public static void RenderSingerPage(
        Canvas canvas,
        Rect area,
        TerminalSingerDetail singer,
        int selectedIndex,
        bool focused,
        bool isLoading,
        ImageCache images,
        Theme theme)
    {
        var border = focused ? new CellStyle(theme.Accent) : theme.BorderStyle;
        var header = $"歌手 · {singer.Name}";
        canvas.Box(area, border, header, focused ? theme.AccentBold : theme.Bold);
        var inner = area.Inset(2, 1);
        if (inner.H < 3 || inner.W < 16)
        {
            return;
        }

        var y = inner.Y;

        var tab1Active = singer.Tab == TerminalSingerTab.HotSongs;
        var tab2Active = singer.Tab == TerminalSingerTab.NewSongs;
        var tab3Active = singer.Tab == TerminalSingerTab.Albums;

        var tab1Style = tab1Active ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold) : theme.MutedStyle;
        var tab2Style = tab2Active ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold) : theme.MutedStyle;
        var tab3Style = tab3Active ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold) : theme.MutedStyle;

        var tabX = inner.X;
        canvas.Text(tabX, y, " [热门单曲] ", tab1Style, 12);
        tabX += 13;
        canvas.Text(tabX, y, " [最新单曲] ", tab2Style, 12);
        tabX += 13;
        canvas.Text(tabX, y, " [歌手专辑] ", tab3Style, 12);
        tabX += 14;

        if (inner.W > 62)
        {
            var hint = "s 切换热门/最新 · [ / ] 切换标签 · Enter 播放/查看 · Backspace 返回";
            canvas.Text(tabX, y, hint, theme.FaintStyle, inner.W - tabX + inner.X);
        }

        y++;
        canvas.HLine(inner.X, y++, inner.W, theme.FaintStyle);

        var contentArea = new Rect(inner.X, y, inner.W, inner.Bottom - y);
        if (isLoading)
        {
            canvas.TextAligned(contentArea, contentArea.Y + contentArea.H / 2, "正在加载...", theme.AccentStyle, 1);
            return;
        }

        if (singer.Tab == TerminalSingerTab.Albums)
        {
            RenderSingerAlbums(canvas, contentArea, singer.Albums, selectedIndex, focused, theme);
        }
        else
        {
            var songs = singer.CurrentSongs;
            RenderSongsTable(canvas, contentArea, songs, selectedIndex, focused, theme);
        }
    }

    private static void RenderSingerAlbums(
        Canvas canvas,
        Rect area,
        IReadOnlyList<TerminalSingerAlbumItem> albums,
        int selectedIndex,
        bool focused,
        Theme theme)
    {
        if (area.H < 2 || area.W < 16)
        {
            return;
        }

        if (albums.Count == 0)
        {
            canvas.TextAligned(area, area.Y + area.H / 2, "暂无专辑", theme.MutedStyle, 1);
            return;
        }

        var numW = 4;
        var dateW = 12;
        var rest = Math.Max(10, area.W - numW - dateW - 2);
        var nameW = rest;

        var x = area.X;
        canvas.Text(x, area.Y, "#", theme.MutedStyle, numW);
        x += numW + 1;
        canvas.Text(x, area.Y, "专辑名称", theme.MutedStyle, nameW);
        x += nameW + 1;
        canvas.Text(x, area.Y, "发行时间", theme.MutedStyle, dateW);

        canvas.HLine(area.X, area.Y + 1, area.W, theme.FaintStyle);
        var listArea = area.SkipTop(2);
        var visible = Math.Max(1, listArea.H);
        var start = ComputeScrollStart(selectedIndex, albums.Count, visible);

        for (var row = 0; row < visible && start + row < albums.Count; row++)
        {
            var idx = start + row;
            var album = albums[idx];
            var selected = idx == selectedIndex;
            var y = listArea.Y + row;
            var bg = selected ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;

            if (bg.HasValue)
            {
                canvas.Fill(new Rect(area.X - 1, y, area.W + 2, 1), new CellStyle(Bg: bg));
            }

            var primary = new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None);
            var secondary = new CellStyle(theme.Muted, bg);

            var col = area.X;
            canvas.Text(col, y, selected ? "▸" : $"{idx + 1}", primary, numW);
            col += numW + 1;
            canvas.Text(col, y, album.Name, primary, nameW);
            col += nameW + 1;
            canvas.Text(col, y, string.IsNullOrWhiteSpace(album.PublishDate) ? "-" : album.PublishDate, secondary, dateW);
        }
    }

    public static void RenderSongsTable(
        Canvas canvas,
        Rect area,
        IReadOnlyList<TerminalSongItem> songs,
        int selectedIndex,
        bool focused,
        Theme theme)
    {
        if (area.H < 2 || area.W < 16)
        {
            return;
        }

        var numW = 4;
        var timeW = 7;
        var sourceW = area.W >= 62 ? 10 : 0;
        var rest = Math.Max(10, area.W - numW - timeW - sourceW - 4);
        var singerW = Math.Clamp(rest / 3, 10, 24);
        var nameW = Math.Max(8, rest - singerW);

        var x = area.X;
        canvas.Text(x, area.Y, "#", theme.MutedStyle, numW);
        x += numW + 1;
        canvas.Text(x, area.Y, "歌曲", theme.MutedStyle, nameW);
        x += nameW + 1;
        canvas.Text(x, area.Y, "歌手", theme.MutedStyle, singerW);
        x += singerW + 1;
        canvas.Text(x, area.Y, "时长", theme.MutedStyle, timeW);
        if (sourceW > 0)
        {
            x += timeW + 1;
            canvas.Text(x, area.Y, "来源", theme.MutedStyle, sourceW);
        }

        canvas.HLine(area.X, area.Y + 1, area.W, theme.FaintStyle);

        var listArea = area.SkipTop(2);
        if (songs.Count == 0)
        {
            canvas.TextAligned(listArea, listArea.Y + listArea.H / 2, "暂无歌曲", theme.MutedStyle, 1);
            return;
        }

        var visible = Math.Max(1, listArea.H);
        var start = ComputeScrollStart(selectedIndex, songs.Count, visible);
        for (var row = 0; row < visible && start + row < songs.Count; row++)
        {
            var idx = start + row;
            var song = songs[idx];
            var selected = idx == selectedIndex;
            var y = listArea.Y + row;
            var bg = selected ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;

            if (bg.HasValue)
            {
                canvas.Fill(new Rect(area.X - 1, y, area.W + 2, 1), new CellStyle(Bg: bg));
            }

            var fg = song.IsPlaying ? theme.Playing : theme.Text;
            var primary = new CellStyle(fg, bg, selected || song.IsPlaying ? TextAttr.Bold : TextAttr.None);
            var secondary = new CellStyle(song.IsPlaying ? theme.Playing : theme.Muted, bg);
            var prefix = song.IsPlaying ? "♪" : selected ? "▸" : $"{idx + 1}";

            var col = area.X;
            canvas.Text(col, y, prefix, primary, numW);
            col += numW + 1;
            canvas.Text(col, y, song.Name, primary, nameW);
            col += nameW + 1;
            canvas.Text(col, y, song.Singer, secondary, singerW);
            col += singerW + 1;
            canvas.Text(col, y, VisualizerView.FormatTime(song.DurationSeconds), secondary, timeW);
            if (sourceW > 0)
            {
                col += timeW + 1;
                canvas.Text(col, y, song.Source, new CellStyle(selected ? theme.Muted : theme.Faint, bg), sourceW);
            }
        }
    }

    public static void RenderSingerPickerModal(
        Canvas canvas,
        IReadOnlyList<(long Id, string Name)> singers,
        int selectedIndex,
        Theme theme)
    {
        var h = Math.Min(singers.Count + 4, 14);
        var modal = canvas.Bounds.Center(Math.Min(50, canvas.Width - 6), h);
        if (modal.IsEmpty)
            return;

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Accent, theme.PanelBg), "选择歌手 (Enter 确认 · Esc 取消)",
            new CellStyle(theme.Accent, theme.PanelBg, TextAttr.Bold));

        var inner = modal.Inset(2, 1);
        var start = ComputeScrollStart(selectedIndex, singers.Count, inner.H);
        for (var i = 0; i < inner.H && start + i < singers.Count; i++)
        {
            var idx = start + i;
            var singer = singers[idx];
            var selected = idx == selectedIndex;
            var y = inner.Y + i;
            var bg = selected ? theme.SelectionBg : (Rgb?)null;
            if (bg.HasValue)
            {
                canvas.Fill(new Rect(inner.X, y, inner.W, 1), new CellStyle(Bg: bg));
            }
            var style = new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None);
            canvas.Text(inner.X + 1, y, $"{idx + 1}. {singer.Name}", style, inner.W - 2);
        }
    }

    // 渲染「添加到歌单」选择弹窗，支持展示自建歌单与「我喜欢」，并实时高亮选择项。
    public static void RenderPlaylistPickerModal(
        Canvas canvas,
        string songName,
        IReadOnlyList<TerminalPlaylistItem> playlists,
        int selectedIndex,
        Theme theme)
    {
        var h = Math.Min(playlists.Count + 4, 16);
        var modal = canvas.Bounds.Center(Math.Min(60, canvas.Width - 6), h);
        if (modal.IsEmpty)
            return;

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Accent, theme.PanelBg), $"添加到歌单: 《{songName}》 (Enter 确认 · Esc 取消)",
            new CellStyle(theme.Accent, theme.PanelBg, TextAttr.Bold));

        var inner = modal.Inset(2, 1);
        var start = ComputeScrollStart(selectedIndex, playlists.Count, inner.H);
        for (var i = 0; i < inner.H && start + i < playlists.Count; i++)
        {
            var idx = start + i;
            var playlist = playlists[idx];
            var selected = idx == selectedIndex;
            var y = inner.Y + i;
            var bg = selected ? theme.SelectionBg : (Rgb?)null;
            if (bg.HasValue)
            {
                canvas.Fill(new Rect(inner.X, y, inner.W, 1), new CellStyle(Bg: bg));
            }

            var countText = playlist.Count > 0 ? $"({playlist.Count}首)" : "";
            var textStyle = new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None);

            canvas.Text(inner.X + 1, y, $"{idx + 1}. ", textStyle, 4);
            canvas.Text(inner.X + 5, y, playlist.Name, textStyle, inner.W - 16);
            if (!string.IsNullOrEmpty(countText))
            {
                canvas.TextAligned(new Rect(inner.X, y, inner.W - 2, 1), y, countText, new CellStyle(theme.Muted, bg), 2);
            }
        }
    }

    public static void RenderSettings(
        Canvas canvas,
        Rect area,
        TerminalAppSettings settings,
        TerminalImageMode effectiveImageMode,
        TerminalThemeKind effectiveThemeKind,
        TerminalPlaybackService playback,
        TerminalUpdateService updater,
        int selectedIndex,
        bool focused,
        Theme theme)
    {
        var border = focused ? new CellStyle(theme.Accent) : theme.BorderStyle;
        canvas.Box(area, border, "设置 · ↑/↓ 选择 · ←/→ 或 Enter 调整", focused ? theme.AccentBold : theme.Bold);
        var inner = area.Inset(2, 1);
        if (inner.IsEmpty)
        {
            return;
        }

        var items = new (string Label, string Value, string Hint)[]
        {
            ("音质选择", playback.MusicQuality, "128 / 320 / flac / hires"),
            ("音频输出设备", playback.GetCurrentOutputDeviceName(), "←/→ 切换输出声卡/耳机设备"),
            ("多声道适配",
                TerminalPlaybackService.FormatChannelMode(settings.AudioChannelMode),
                $"当前设备 {SimpleAudioPlayer.GetCurrentOutputDeviceSpeakerCount()} 声道 · 自动 / 耳机3D / 强制2.0 / 直出"),
            ("播放倍速", $"{settings.PlaybackSpeed:0.##}x", "0.5x ~ 2.0x（快捷键 ,/. 或设置页 ←/→）"),
            ("音量平衡", settings.EnableVolumeNormalization ? "开启" : "关闭", "响度归一化（ReplayGain / EBU R128）"),
            ("环绕音效", settings.EnableSurround ? "开启" : "关闭", "立体声空间增强"),
            ("智能无缝过渡", settings.EnableSeamlessTransition ? "开启" : "关闭", "自动分析拍点与交叉混音"),
            ("随机播放", settings.Shuffle ? "开启" : "关闭", "快捷键 s（与单曲循环互斥）"),
            ("单曲循环", settings.RepeatOne ? "开启" : "关闭", "快捷键 R（与随机播放互斥）"),
            ("歌词显示模式", settings.LyricMode.ToString(), "原文 / 翻译 / 罗马音 / 组合（快捷键 l）"),
            ("终端图片协议",
                settings.ImageMode == TerminalImageMode.Auto
                    ? $"自动（当前：{TerminalCapabilities.DisplayName(effectiveImageMode)}）"
                    : TerminalCapabilities.DisplayName(settings.ImageMode),
                "Auto / Kitty / iTerm2 / Sixel / 半块字符 / 关闭（快捷键 p）"),
            ("主题配色",
                settings.ThemeMode == TerminalThemeMode.Auto
                    ? $"自动（当前：{TerminalCapabilities.DisplayName(effectiveThemeKind)}）"
                    : TerminalCapabilities.DisplayName(settings.ThemeMode),
                "自动探测终端背景 / 深色 / 浅色"),
            ("主题预设",
                Theme.DisplayName(settings.ThemePreset),
                "Default / Transparent（透底）/ Nord / Dracula / Gruvbox"),
            ("全局歌词偏移",
                LyricOffsetStore.FormatOffsetSeconds(playback.GlobalLyricOffsetMs),
                "蓝牙耳机延迟统一补偿（←/→ ±0.2s，Enter 归零）"),
            ("设备断开自动暂停",
                settings.PauseOnOutputDeviceDisconnect ? "开启" : "关闭",
                "拔出耳机或断开音频设备时自动暂停防外放"),
            ("本机 IPC 联动控制",
                settings.EnableLocalIpcControl ? "开启" : "关闭",
                "允许 kamusic 子命令控制并与桌面端自动互斥接棒"),
            ("版本与更新", updater.DisplayValue, updater.HintText),
            ("均衡器预设", settings.EqPreset, "原声 / 流行 / 摇滚 / 爵士 / 古典 / 嘻哈 / 布鲁斯 / 电子 / 金属")
        };

        string[] eqFreqs = ["31Hz", "62Hz", "125Hz", "250Hz", "500Hz", "1kHz", "2kHz", "4kHz", "8kHz", "16kHz"];
        var totalRows = items.Length + playback.EqGains.Length;
        var visible = Math.Max(1, inner.H);
        var start = ComputeScrollStart(selectedIndex, totalRows, visible);

        for (var visualRow = 0; visualRow < visible && start + visualRow < totalRows; visualRow++)
        {
            var rowIndex = start + visualRow;
            var y = inner.Y + visualRow;
            var selected = rowIndex == selectedIndex;
            var bg = selected ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;
            if (bg.HasValue)
            {
                canvas.Fill(new Rect(inner.X, y, inner.W, 1), new CellStyle(Bg: bg));
            }

            DrawRowMarker(canvas, inner.X + 1, y, selected, focused, bg, theme);
            if (rowIndex < items.Length)
            {
                var (label, value, hint) = items[rowIndex];
                canvas.Text(inner.X + 3, y, label,
                    new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None), 17);
                canvas.Text(inner.X + 20, y, $"‹ {value} ›", new CellStyle(theme.Accent, bg, TextAttr.Bold), 28);
                if (inner.W > 52)
                {
                    canvas.Text(inner.X + 49, y, hint, new CellStyle(theme.Muted, bg), inner.W - 50);
                }
            }
            else
            {
                var eqIndex = rowIndex - items.Length;
                var gain = playback.EqGains[eqIndex];
                var sliderW = Math.Clamp(inner.W - 32, 12, 28);
                canvas.Text(inner.X + 3, y, $"EQ {eqIndex + 1,2} ({eqFreqs[eqIndex],5})",
                    new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None), 17);
                DrawEqSlider(canvas, inner.X + 20, y, sliderW, gain, bg, theme);
                canvas.Text(inner.X + 20 + sliderW + 2, y, $"{gain:+0.0;-0.0;0.0} dB",
                    new CellStyle(theme.Accent, bg), 10);
            }
        }
    }

    /// <summary>
    ///     列表行的选中标记。低色深终端（Linux TTY 等）可能丢弃背景色，只靠背景色无法分辨当前行，
    ///     因此像歌曲列表一样始终输出一个 ▸ 光标。
    /// </summary>
    private static void DrawRowMarker(Canvas canvas, int x, int y, bool selected, bool focused, Rgb? background,
        Theme theme)
    {
        var style = selected
            ? new CellStyle(focused ? theme.Accent : theme.Muted, background, TextAttr.Bold)
            : theme.FaintStyle;
        canvas.Text(x, y, selected ? "▸" : " ", style, 1);
    }

    public static void RenderNowPlayingSide(
        Canvas canvas,
        Rect area,
        PlaybackStateSnapshot snapshot,
        string quality,
        ImageCache images,
        Theme theme)
    {
        canvas.Box(area, theme.BorderStyle, "正在播放", theme.MutedStyle);
        var inner = area.Inset(2, 1);
        if (inner.IsEmpty)
        {
            return;
        }

        var song = snapshot.CurrentSong;
        var cover = images.Get(song?.Cover);
        var accent = cover != null ? theme.AdaptAccent(cover.RawAccent) : theme.Accent;
        var y = inner.Y;

        if (canvas.ImageMode != TerminalImageMode.Off && inner.H >= 15)
        {
            var artRows = Math.Clamp((inner.H - 11) / 2, 5, 11);
            var artBox = new Rect(inner.X, y, inner.W, artRows);
            if (cover != null)
            {
                canvas.Image("side-cover", artBox, cover);
            }
            else
            {
                var frame = Canvas.FitImage(artBox, 1.0, canvas.CellAspect);
                canvas.Box(frame, theme.FaintStyle);
                canvas.TextAligned(frame, frame.Y + frame.H / 2, song == null ? "NO TRACK" : "LOADING",
                    theme.FaintStyle, 1);
            }

            y += artRows + 1;
        }

        if (song == null)
        {
            canvas.TextAligned(inner, y, "尚未播放歌曲", theme.MutedStyle, 1);
            y += 2;
        }
        else
        {
            canvas.TextAligned(inner, y++, song.Name, new CellStyle(accent, Attr: TextAttr.Bold), 1);
            canvas.TextAligned(inner, y++, song.Singer, theme.MutedStyle, 1);
            y++;
        }

        // 歌词窗口
        var metaRows = 4;
        var lyricHeight = Math.Max(0, inner.Bottom - y - metaRows);
        if (lyricHeight >= 3)
        {
            var lyricArea = new Rect(inner.X, y, inner.W, lyricHeight);
            VisualizerView.RenderLyrics(canvas, lyricArea, snapshot, accent, theme);
            y += lyricHeight;
        }

        if (inner.Bottom - y >= 3)
        {
            var audioBadge = string.IsNullOrWhiteSpace(snapshot.AudioInfoText) ? quality : snapshot.AudioInfoText;
            canvas.HLine(inner.X, inner.Bottom - 3, inner.W, theme.FaintStyle);
            canvas.Text(inner.X, inner.Bottom - 2,
                $"{audioBadge}  音量 {(int)Math.Round(snapshot.Volume * 100)}%  队列 {snapshot.Queue.Count}",
                theme.MutedStyle, inner.W);
            var playMode = snapshot.IsRepeatOne ? "单曲循环" : snapshot.IsShuffle ? "随机" : "顺序";
            var flags =
                $"模式 {playMode} · EQ {snapshot.EqPreset} · 过渡 {(snapshot.EnableSeamlessTransition ? "开" : "关")}";
            canvas.Text(inner.X, inner.Bottom - 1, flags, theme.FaintStyle, inner.W);
        }
    }

    public static void RenderPlaybackBar(
        Canvas canvas,
        Rect area,
        PlaybackStateSnapshot snapshot,
        string playbackStatus,
        string pageStatus,
        TerminalImageMode effectiveImageMode,
        Theme theme)
    {
        canvas.Box(area, theme.BorderStyle);
        var inner = area.Inset(2, 1);
        if (inner.IsEmpty)
        {
            return;
        }

        var stateIcon = snapshot.IsPlaying
            ? (snapshot.IsRepeatOne ? "▶ 单曲" : "▶ 播放")
            : snapshot.IsPaused
                ? (snapshot.IsRepeatOne ? "⏸ 单曲" : "⏸ 暂停")
                : "⏹ 停止";
        var stateColor = snapshot.IsPlaying ? theme.Playing : snapshot.IsPaused ? theme.Warning : theme.Muted;
        var songText = snapshot.CurrentSong == null
            ? "未选择曲目"
            : $"{snapshot.CurrentSong.Name} - {snapshot.CurrentSong.Singer}";

        var leftW = Math.Clamp(inner.W / 4, 18, 36);
        canvas.Spans(inner.X, inner.Y, leftW,
            (stateIcon, new CellStyle(stateColor, Attr: TextAttr.Bold)),
            ("  ", theme.TextStyle),
            (songText, theme.Bold));

        var progressX = inner.X + leftW + 2;
        var progressW = Math.Max(12, inner.Right - progressX);
        VisualizerView.DrawProgressLine(canvas, progressX, inner.Y, progressW, snapshot.Position, snapshot.Duration,
            theme.Accent, theme);

        if (inner.H >= 2)
        {
            var status = $"{playbackStatus} · {pageStatus}";
            var rightParts = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(snapshot.SleepTimerBadge))
                rightParts.Add($"🌙 {snapshot.SleepTimerBadge}");
            if (snapshot.EffectiveLyricOffsetMs != 0)
                rightParts.Add($"词{LyricOffsetStore.FormatOffsetSeconds(snapshot.EffectiveLyricOffsetMs)}");
            rightParts.Add($"图片:{TerminalCapabilities.DisplayName(effectiveImageMode)}");
            rightParts.Add("Ctrl+K 命令  ? 帮助");
            var rightTag = string.Join("  ", rightParts);
            var rightW = TextWidth.Of(rightTag);
            canvas.Text(inner.X, inner.Y + 1, status, theme.MutedStyle, Math.Max(10, inner.W - rightW - 2));
            canvas.Text(inner.Right - rightW, inner.Y + 1, rightTag, theme.FaintStyle, rightW);
        }
    }

    public static void RenderSearchModal(Canvas canvas, TextField input, Theme theme)
    {
        var modal = canvas.Bounds.Center(Math.Min(64, canvas.Width - 6), 5);
        if (modal.IsEmpty)
        {
            return;
        }

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Accent, theme.PanelBg), "搜索歌曲、歌单、专辑与歌手",
            new CellStyle(theme.Accent, theme.PanelBg, TextAttr.Bold));
        input.Render(canvas, modal.X + 2, modal.Y + 2, modal.W - 4, true, theme);
        canvas.Text(modal.X + 2, modal.Y + 3, "Enter 搜索   Esc 取消   在搜索结果页按 v 或 [ / ] 切换分类",
            new CellStyle(theme.Muted, theme.PanelBg), modal.W - 4);
    }

    public static void RenderSearchPage(
        Canvas canvas,
        Rect area,
        string keyword,
        TerminalSearchTab activeTab,
        IReadOnlyList<TerminalSongItem> songs,
        IReadOnlyList<TerminalPlaylistItem> playlists,
        IReadOnlyList<TerminalPlaylistItem> albums,
        IReadOnlyList<SearchAuthorItem> singers,
        int selectedIndex,
        bool focused,
        bool isLoading,
        ImageCache images,
        Theme theme)
    {
        var border = focused ? new CellStyle(theme.Accent) : theme.BorderStyle;
        var header = string.IsNullOrWhiteSpace(keyword)
            ? "搜索 · 按 / 输入关键词"
            : $"搜索：{keyword} · v 或 [ / ] 切换分类 · / 重新搜索";
        canvas.Box(area, border, header, focused ? theme.AccentBold : theme.Bold);
        var inner = area.Inset(2, 1);
        if (inner.H < 3 || inner.W < 16)
        {
            return;
        }

        var y = inner.Y;
        var col = inner.X;
        (TerminalSearchTab Tab, string Label)[] tabs =
        [
            (TerminalSearchTab.Songs, $" [歌曲 {songs.Count}] "),
            (TerminalSearchTab.Playlists, $" [歌单 {playlists.Count}] "),
            (TerminalSearchTab.Albums, $" [专辑 {albums.Count}] "),
            (TerminalSearchTab.Singers, $" [歌手 {singers.Count}] ")
        ];

        foreach (var (tab, label) in tabs)
        {
            var style = tab == activeTab
                ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
                : theme.MutedStyle;
            var w = TextWidth.Of(label);
            if (col + w > inner.Right)
                break;
            canvas.Text(col, y, label, style, w);
            col += w + 1;
        }

        y++;
        canvas.HLine(inner.X, y++, inner.W, theme.FaintStyle);
        var contentArea = new Rect(inner.X, y, inner.W, Math.Max(0, inner.Bottom - y));
        if (contentArea.H < 2)
        {
            return;
        }

        if (isLoading)
        {
            canvas.TextAligned(contentArea, contentArea.Y + contentArea.H / 2, "正在搜索...", theme.AccentStyle, 1);
            return;
        }

        if (string.IsNullOrWhiteSpace(keyword))
        {
            canvas.TextAligned(contentArea, contentArea.Y + contentArea.H / 2, "按 / 或 Enter 输入关键词，同时检索本地与在线曲库", theme.MutedStyle, 1);
            return;
        }

        switch (activeTab)
        {
            case TerminalSearchTab.Songs:
                RenderSongsTable(canvas, contentArea, songs, selectedIndex, focused, theme);
                break;
            case TerminalSearchTab.Playlists:
                RenderSearchPlaylistList(canvas, contentArea, playlists, "歌单名称", "暂无匹配歌单", selectedIndex, focused, images, theme);
                break;
            case TerminalSearchTab.Albums:
                RenderSearchPlaylistList(canvas, contentArea, albums, "专辑名称", "暂无匹配专辑", selectedIndex, focused, images, theme);
                break;
            case TerminalSearchTab.Singers:
                RenderSearchSingers(canvas, contentArea, singers, selectedIndex, focused, theme);
                break;
        }
    }

    public static TerminalSearchTab? HitTestSearchTab(
        Rect contentRect,
        int mouseX,
        int mouseY,
        int songCount,
        int playlistCount,
        int albumCount,
        int singerCount)
    {
        var inner = contentRect.Inset(2, 1);
        if (mouseY != inner.Y)
            return null;

        (TerminalSearchTab Tab, string Label)[] tabs =
        [
            (TerminalSearchTab.Songs, $" [歌曲 {songCount}] "),
            (TerminalSearchTab.Playlists, $" [歌单 {playlistCount}] "),
            (TerminalSearchTab.Albums, $" [专辑 {albumCount}] "),
            (TerminalSearchTab.Singers, $" [歌手 {singerCount}] ")
        ];

        var col = inner.X;
        foreach (var (tab, label) in tabs)
        {
            var w = TextWidth.Of(label);
            if (mouseX >= col && mouseX < col + w)
                return tab;
            col += w + 1;
        }

        return null;
    }

    private static void RenderSearchPlaylistList(
        Canvas canvas,
        Rect area,
        IReadOnlyList<TerminalPlaylistItem> items,
        string nameHeader,
        string emptyMessage,
        int selectedIndex,
        bool focused,
        ImageCache images,
        Theme theme)
    {
        var listArea = area;
        if (selectedIndex >= 0 && selectedIndex < items.Count && area.H >= 12 &&
            canvas.ImageMode != TerminalImageMode.Off)
        {
            var current = items[selectedIndex];
            var preview = area.TakeTop(5);
            var artBox = new Rect(preview.X, preview.Y, 10, 5);
            var cover = images.Get(current.Cover);
            if (cover != null)
            {
                canvas.Image("search-preview", artBox, cover);
            }
            else
            {
                canvas.Box(artBox, theme.FaintStyle);
                canvas.TextAligned(artBox, artBox.Y + 2, "COVER", theme.FaintStyle, 1);
            }

            var infoX = artBox.Right + 2;
            var infoW = Math.Max(0, preview.Right - infoX);
            canvas.Text(infoX, preview.Y + 1, current.Name, theme.Bold, infoW);
            canvas.Text(infoX, preview.Y + 2, current.Subtitle, theme.MutedStyle, infoW);
            canvas.Text(infoX, preview.Y + 3,
                current.Count > 0 ? $"共 {current.Count} 首 · Enter 打开" : "按 Enter 打开详情",
                theme.AccentStyle, infoW);
            canvas.HLine(area.X, preview.Bottom, area.W, theme.FaintStyle);
            listArea = area.SkipTop(6);
        }

        var numW = 4;
        var countW = 7;
        var rest = Math.Max(10, listArea.W - numW - countW - 3);
        var subW = Math.Clamp(rest / 3, 12, 26);
        var nameW = Math.Max(10, rest - subW);

        var x = listArea.X;
        canvas.Text(x, listArea.Y, "#", theme.MutedStyle, numW);
        x += numW + 1;
        canvas.Text(x, listArea.Y, nameHeader, theme.MutedStyle, nameW);
        x += nameW + 1;
        canvas.Text(x, listArea.Y, "说明", theme.MutedStyle, subW);
        x += subW + 1;
        canvas.Text(x, listArea.Y, "曲目", theme.MutedStyle, countW);
        canvas.HLine(listArea.X, listArea.Y + 1, listArea.W, theme.FaintStyle);

        var rowsArea = listArea.SkipTop(2);
        if (items.Count == 0)
        {
            canvas.TextAligned(rowsArea, rowsArea.Y + rowsArea.H / 2, emptyMessage, theme.MutedStyle, 1);
            return;
        }

        var visible = Math.Max(1, rowsArea.H);
        var start = ComputeScrollStart(selectedIndex, items.Count, visible);
        for (var row = 0; row < visible && start + row < items.Count; row++)
        {
            var idx = start + row;
            var item = items[idx];
            var selected = idx == selectedIndex;
            var y = rowsArea.Y + row;
            var bg = selected ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;
            if (bg.HasValue)
                canvas.Fill(new Rect(rowsArea.X - 1, y, rowsArea.W + 2, 1), new CellStyle(Bg: bg));

            var primary = new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None);
            var secondary = new CellStyle(theme.Muted, bg);
            var col = rowsArea.X;
            canvas.Text(col, y, selected ? "▸" : $"{idx + 1}", primary, numW);
            col += numW + 1;
            canvas.Text(col, y, item.Name, primary, nameW);
            col += nameW + 1;
            canvas.Text(col, y, item.Subtitle, secondary, subW);
            col += subW + 1;
            canvas.Text(col, y, item.Count > 0 ? item.Count.ToString() : "-", secondary, countW);
        }
    }

    private static void RenderSearchSingers(
        Canvas canvas,
        Rect area,
        IReadOnlyList<SearchAuthorItem> singers,
        int selectedIndex,
        bool focused,
        Theme theme)
    {
        var numW = 4;
        var countW = 10;
        var heatW = 12;
        var nameW = Math.Max(10, area.W - numW - countW - heatW - 3);

        var x = area.X;
        canvas.Text(x, area.Y, "#", theme.MutedStyle, numW);
        x += numW + 1;
        canvas.Text(x, area.Y, "歌手名称", theme.MutedStyle, nameW);
        x += nameW + 1;
        canvas.Text(x, area.Y, "收录歌曲", theme.MutedStyle, countW);
        x += countW + 1;
        canvas.Text(x, area.Y, "热度", theme.MutedStyle, heatW);
        canvas.HLine(area.X, area.Y + 1, area.W, theme.FaintStyle);

        var rowsArea = area.SkipTop(2);
        if (singers.Count == 0)
        {
            canvas.TextAligned(rowsArea, rowsArea.Y + rowsArea.H / 2, "暂无匹配歌手", theme.MutedStyle, 1);
            return;
        }

        var visible = Math.Max(1, rowsArea.H);
        var start = ComputeScrollStart(selectedIndex, singers.Count, visible);
        for (var row = 0; row < visible && start + row < singers.Count; row++)
        {
            var idx = start + row;
            var singer = singers[idx];
            var selected = idx == selectedIndex;
            var y = rowsArea.Y + row;
            var bg = selected ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;
            if (bg.HasValue)
                canvas.Fill(new Rect(rowsArea.X - 1, y, rowsArea.W + 2, 1), new CellStyle(Bg: bg));

            var primary = new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None);
            var secondary = new CellStyle(theme.Muted, bg);
            var col = rowsArea.X;
            canvas.Text(col, y, selected ? "▸" : $"{idx + 1}", primary, numW);
            col += numW + 1;
            canvas.Text(col, y, singer.Name, primary, nameW);
            col += nameW + 1;
            canvas.Text(col, y, singer.AudioCount > 0 ? $"{singer.AudioCount} 首" : "-", secondary, countW);
            col += countW + 1;
            canvas.Text(col, y, singer.Heat > 0 ? FormatCompactNumber(singer.Heat) : "-", secondary, heatW);
        }
    }

    public static void RenderCommentModal(
        Canvas canvas,
        string songTitle,
        MusicCommentOrder order,
        TerminalCommentPage? page,
        int selectedIndex,
        bool isLoading,
        Theme theme)
    {
        var modalW = Math.Min(86, canvas.Width - 4);
        var modalH = Math.Min(26, canvas.Height - 2);
        var modal = canvas.Bounds.Center(modalW, modalH);
        if (modal.IsEmpty)
            return;

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        var totalText = page is { TotalCount: > 0 } ? $" ({page.TotalCount} 条)" : "";
        var title = $"歌曲评论 · 《{songTitle}》{totalText}";
        canvas.Box(modal, new CellStyle(theme.Accent, theme.PanelBg), title,
            new CellStyle(theme.Accent, theme.PanelBg, TextAttr.Bold));

        var inner = modal.Inset(2, 1);
        if (inner.H < 4 || inner.W < 20)
            return;

        var y = inner.Y;
        var hotStyle = order == MusicCommentOrder.Hot
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : new CellStyle(theme.Muted, theme.PanelBg);
        var newStyle = order == MusicCommentOrder.New
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : new CellStyle(theme.Muted, theme.PanelBg);
        var allStyle = order == MusicCommentOrder.All
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : new CellStyle(theme.Muted, theme.PanelBg);

        var tabX = inner.X;
        canvas.Text(tabX, y, " [热评] ", hotStyle, 8);
        tabX += 9;
        canvas.Text(tabX, y, " [最新] ", newStyle, 8);
        tabX += 9;
        canvas.Text(tabX, y, " [全部] ", allStyle, 8);
        tabX += 10;

        var pageInfo = page != null ? $"第 {page.Page} 页{(page.HasMore ? " · n 下一页" : "")}" : "";
        var hint = $"{pageInfo}  [ / ] 切排序 · ↑/↓ 浏览 · Esc/w 关闭".Trim();
        if (inner.Right - tabX > 6)
            canvas.Text(tabX, y, hint, new CellStyle(theme.Faint, theme.PanelBg), inner.Right - tabX);

        y++;
        canvas.HLine(inner.X, y++, inner.W, new CellStyle(theme.Faint, theme.PanelBg));
        var listArea = new Rect(inner.X, y, inner.W, Math.Max(0, inner.Bottom - y));
        if (listArea.H < 2)
            return;

        if (isLoading)
        {
            canvas.TextAligned(listArea, listArea.Y + listArea.H / 2, "正在加载评论...",
                new CellStyle(theme.Accent, theme.PanelBg), 1);
            return;
        }

        if (page == null || (!page.Success && page.Comments.Count == 0))
        {
            var err = string.IsNullOrWhiteSpace(page?.ErrorMessage) ? "暂无评论" : page.ErrorMessage;
            canvas.TextAligned(listArea, listArea.Y + listArea.H / 2, err,
                new CellStyle(theme.Muted, theme.PanelBg), 1);
            return;
        }

        if (page.Comments.Count == 0)
        {
            canvas.TextAligned(listArea, listArea.Y + listArea.H / 2, "当前分类暂无评论",
                new CellStyle(theme.Muted, theme.PanelBg), 1);
            return;
        }

        // 每条评论占 3 行（1 行作者/赞/时间 + 最多 2 行正文）
        const int blockHeight = 3;
        var visibleItems = Math.Max(1, listArea.H / blockHeight);
        var start = ComputeScrollStart(selectedIndex, page.Comments.Count, visibleItems);
        var curY = listArea.Y;

        for (var i = 0; i < visibleItems && start + i < page.Comments.Count && curY + 2 <= listArea.Bottom; i++)
        {
            var idx = start + i;
            var item = page.Comments[idx];
            var selected = idx == selectedIndex;
            var bg = selected ? theme.SelectionBg : theme.PanelBg;
            var linesToFill = Math.Min(blockHeight, listArea.Bottom - curY);
            canvas.Fill(new Rect(listArea.X, curY, listArea.W, linesToFill), new CellStyle(Bg: bg));

            var badge = item.IsStar ? "[精选] " : item.IsHot ? "[热评] " : "";
            var metaRight = $"♥ {item.LikeCount}{(item.ReplyCount > 0 ? $" · {item.ReplyCount}回复" : "")}" +
                            $"{(string.IsNullOrWhiteSpace(item.TimeText) ? "" : $" · {item.TimeText}")}";
            var rightW = Math.Min(listArea.W / 2, TextWidth.Of(metaRight));
            var leftW = Math.Max(8, listArea.W - rightW - 2);
            var marker = selected ? "▸ " : "  ";
            var userHeader = $"{marker}{badge}{item.UserName}" +
                             (string.IsNullOrWhiteSpace(item.Location) ? "" : $" ({item.Location})");
            canvas.Text(listArea.X, curY, userHeader,
                new CellStyle(item.IsHot || item.IsStar ? theme.Accent : theme.Text, bg, TextAttr.Bold), leftW);
            canvas.Text(listArea.Right - rightW, curY, metaRight, new CellStyle(theme.Muted, bg), rightW);

            var wrapped = WrapText(item.Content, Math.Max(10, listArea.W - 3), maxLines: 2);
            for (var lineIdx = 0; lineIdx < wrapped.Count && curY + 1 + lineIdx < listArea.Bottom; lineIdx++)
            {
                canvas.Text(listArea.X + 2, curY + 1 + lineIdx, wrapped[lineIdx],
                    new CellStyle(theme.Text, bg), listArea.W - 2);
            }

            curY += blockHeight;
        }
    }

    public static void RenderConfirmModal(
        Canvas canvas,
        string title,
        string message,
        string confirmLabel,
        bool confirmSelected,
        Theme theme)
    {
        var modal = canvas.Bounds.Center(Math.Min(56, canvas.Width - 6), 7);
        if (modal.IsEmpty)
            return;

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Warning, theme.PanelBg), title,
            new CellStyle(theme.Warning, theme.PanelBg, TextAttr.Bold));

        canvas.TextAligned(modal, modal.Y + 2, message,
            new CellStyle(theme.Text, theme.PanelBg, TextAttr.Bold), 1);

        var yesStyle = confirmSelected
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : new CellStyle(theme.Muted, theme.InputBg);
        var noStyle = !confirmSelected
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : new CellStyle(theme.Muted, theme.InputBg);

        var btnY = modal.Y + 4;
        var centerX = modal.X + modal.W / 2;
        var yesText = $"  {confirmLabel} (Enter/y)  ";
        var yesW = TextWidth.Of(yesText);
        canvas.Text(centerX - yesW - 2, btnY, yesText, yesStyle, yesW);
        canvas.Text(centerX + 2, btnY, "  取消 (Esc)  ", noStyle, 14);
    }

    private static List<string> WrapText(string text, int maxCols, int maxLines)
    {
        var result = new List<string>(maxLines);
        if (string.IsNullOrWhiteSpace(text) || maxCols <= 2)
            return result;

        var start = 0;
        while (start < text.Length && result.Count < maxLines)
        {
            var isLastLine = result.Count == maxLines - 1;
            var limit = isLastLine ? maxCols : maxCols;
            var width = 0;
            var idx = start;
            while (idx < text.Length)
            {
                var rune = System.Text.Rune.GetRuneAt(text, idx);
                var cw = TextWidth.Of(rune);
                if (width + cw > limit)
                    break;
                width += cw;
                idx += rune.Utf16SequenceLength;
            }

            if (idx == start)
                idx = Math.Min(text.Length, start + 1);

            var slice = text[start..idx];
            if (isLastLine && idx < text.Length)
                slice = TextWidth.Truncate(slice, Math.Max(2, maxCols - 1)) + "…";
            result.Add(slice);
            start = idx;
        }

        return result;
    }

    private static string FormatCompactNumber(long count) => count switch
    {
        >= 100_000_000 => $"{count / 100_000_000.0:0.#}亿",
        >= 10_000 => $"{count / 10_000.0:0.#}万",
        _ => count.ToString()
    };

    public static void RenderLocalInputModal(Canvas canvas, string title, string hint, TextField input, Theme theme)
    {
        var modal = canvas.Bounds.Center(Math.Min(70, canvas.Width - 6), 6);
        if (modal.IsEmpty)
        {
            return;
        }

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Accent, theme.PanelBg), title,
            new CellStyle(theme.Accent, theme.PanelBg, TextAttr.Bold));
        input.Render(canvas, modal.X + 2, modal.Y + 2, modal.W - 4, true, theme);
        canvas.Text(modal.X + 2, modal.Y + 4, hint,
            new CellStyle(theme.Muted, theme.PanelBg), modal.W - 4);
    }

    public static void RenderLoginRequiredModal(Canvas canvas, string? songName, Theme theme)
    {
        var modal = canvas.Bounds.Center(Math.Min(58, canvas.Width - 6), 8);
        if (modal.IsEmpty)
        {
            return;
        }

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Warning, theme.PanelBg), "请先登录",
            new CellStyle(theme.Warning, theme.PanelBg, TextAttr.Bold));

        var prompt = string.IsNullOrWhiteSpace(songName)
            ? "需要登录酷狗账号后才能播放在线音乐"
            : $"需要先登录账号才能播放《{songName}》";
        canvas.TextAligned(modal, modal.Y + 2, prompt,
            new CellStyle(theme.Text, theme.PanelBg, TextAttr.Bold), 1);
        canvas.TextAligned(modal, modal.Y + 3, "（本地音乐页面中的本地音频文件无需登录即可直接播放）",
            new CellStyle(theme.Muted, theme.PanelBg), 1);

        var btnY = modal.Y + 5;
        var centerX = modal.X + modal.W / 2;
        canvas.Text(centerX - 24, btnY, " 扫码登录 (Enter/F5) ",
            new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold), 21);
        canvas.Text(centerX - 1, btnY, " 短信登录 (F6) ",
            new CellStyle(theme.Accent, theme.InputBg, TextAttr.Bold), 15);
        canvas.Text(centerX + 16, btnY, " 取消 (Esc) ",
            new CellStyle(theme.Muted, theme.InputBg), 12);
    }

    public static void RenderHelpModal(Canvas canvas, Theme theme)
    {
        var modal = canvas.Bounds.Center(Math.Min(76, canvas.Width - 4), Math.Min(24, canvas.Height - 2));
        if (modal.IsEmpty)
        {
            return;
        }

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Accent, theme.PanelBg), "快捷键说明（按任意键关闭）",
            new CellStyle(theme.Accent, theme.PanelBg, TextAttr.Bold));

        (string Key, string Desc)[] rows =
        [
            ("↑ / ↓ / ← / → (h/j/k/l)", "列表上下选择；探索发现页中二维移动卡片焦点"),
            ("[ / ] 与 , / .", "探索/歌手/搜索/历史切标签；其他页快退快进 / 调倍速"),
            ("PgUp / PgDn / Home / End", "翻页 / 跳到首尾"),
            ("Tab", "切换焦点区域（导航栏 ↔ 内容区）"),
            ("1 - 9 / 0", "直接切换页面（0 听歌历史与统计 / 3 探索 / 4 本地）"),
            ("Enter", "播放歌曲 / 打开卡片、歌单或专辑 / 打开歌手主页"),
            ("Backspace / Esc", "从歌手主页、歌单或卡片详情返回上一层 / 关闭弹窗"),
            ("o / c / x（本地 & 歌单）", "本地导入 / 新建歌单（含在线歌单）/ 删除歌单或移除曲目"),
            ("J/K  P  C  z（队列页）", "上下调序(Shift+↑/↓) / 定位当前曲 / 清空队列 / 撤回清空"),
            ("m / v / d / c（FM & 历史）", "FM切模式·历史切周期 / 切池子或标签 / 不喜欢 / 红心收藏"),
            ("Space / n / b", "播放暂停 / 下一首 / 上一首（>3秒重头播）"),
            ("- / +", "调整音量（设置页调整输出设备、倍速、EQ 预设与增益）"),
            ("a / f / g / w", "插入下一首 / 添加到歌单 / 跳转歌手主页 / 查看歌曲热评"),
            ("s / R / t / l", "随机播放（歌手页排序）/ 单曲循环 / 智能过渡 / 歌词模式"),
            ("Ctrl+K 或 ;", "打开统一动作/命令面板（睡眠定时、歌词偏移、排序、主题预设）"),
            ("\\ 或 Ctrl+F", "当前列表页内模糊与拼音首字母实时筛选（不覆盖 / 全局搜索）"),
            ("沉浸页 j/k + Enter / <>", "手动上下浏览歌词按 Enter 跳进度 / < > 微调单曲偏移 / 0 归零"),
            ("i / p / u / ? / q", "沉浸页 / 图片协议 / 检查更新 / 帮助 / 返回或退出")
        ];

        var inner = modal.Inset(3, 2);
        for (var i = 0; i < rows.Length && i < inner.H; i++)
        {
            canvas.Text(inner.X, inner.Y + i, rows[i].Key,
                new CellStyle(theme.Accent, theme.PanelBg, TextAttr.Bold), 26);
            canvas.Text(inner.X + 27, inner.Y + i, rows[i].Desc,
                new CellStyle(theme.Text, theme.PanelBg), inner.W - 27);
        }
    }

    public static void RenderInlineFilterBar(
        Canvas canvas,
        Rect barArea,
        TextField filterInput,
        bool editing,
        string sortLabel,
        int matchedCount,
        int totalCount,
        Theme theme)
    {
        if (barArea.IsEmpty || barArea.W < 20)
            return;

        var barBg = editing ? theme.InputFocusBg : theme.InputBg;
        canvas.Fill(barArea, new CellStyle(theme.Text, barBg));

        var prefix = editing ? " 筛选(Enter确认 Esc清除): " : " 筛选(\\ 编辑 Esc 清除): ";
        var prefixW = TextWidth.Of(prefix);
        canvas.Text(barArea.X, barArea.Y, prefix, new CellStyle(theme.Accent, barBg, TextAttr.Bold), prefixW);

        var rightText = string.IsNullOrWhiteSpace(sortLabel)
            ? $" {matchedCount}/{totalCount} "
            : $" 排序:{sortLabel} · {matchedCount}/{totalCount} ";
        var rightW = TextWidth.Of(rightText);
        var inputX = barArea.X + prefixW;
        var inputW = Math.Max(8, barArea.W - prefixW - rightW - 1);

        if (editing)
        {
            filterInput.Render(canvas, inputX, barArea.Y, inputW, true, theme);
        }
        else
        {
            var display = string.IsNullOrWhiteSpace(filterInput.Text) ? "(未筛选)" : filterInput.Text;
            var style = string.IsNullOrWhiteSpace(filterInput.Text)
                ? new CellStyle(theme.Muted, barBg)
                : new CellStyle(theme.Text, barBg, TextAttr.Bold);
            canvas.Text(inputX, barArea.Y, display, style, inputW);
        }

        canvas.Text(barArea.Right - rightW, barArea.Y, rightText, new CellStyle(theme.Muted, barBg), rightW);
    }

    public static void RenderCommandPaletteModal(
        Canvas canvas,
        TextField queryInput,
        IReadOnlyList<CommandPaletteEntry> items,
        int selectedIndex,
        Theme theme)
    {
        var modalW = Math.Min(78, canvas.Width - 4);
        var modalH = Math.Min(22, Math.Max(10, canvas.Height - 4));
        var modal = canvas.Bounds.Center(modalW, modalH);
        if (modal.IsEmpty)
            return;

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Accent, theme.PanelBg), "命令面板 · 输入关键词或拼音首字母筛选",
            new CellStyle(theme.Accent, theme.PanelBg, TextAttr.Bold));

        var inner = modal.Inset(2, 1);
        if (inner.H < 4 || inner.W < 20)
            return;

        queryInput.Render(canvas, inner.X, inner.Y, inner.W, true, theme);
        canvas.HLine(inner.X, inner.Y + 1, inner.W, new CellStyle(theme.Faint, theme.PanelBg));

        var listY = inner.Y + 2;
        var visible = Math.Max(1, inner.H - 3);
        if (items.Count == 0)
        {
            canvas.TextAligned(new Rect(inner.X, listY, inner.W, visible), listY + visible / 2,
                "未匹配到命令", new CellStyle(theme.Muted, theme.PanelBg), 1);
        }
        else
        {
            var start = ComputeScrollStart(selectedIndex, items.Count, visible);
            for (var row = 0; row < visible && start + row < items.Count; row++)
            {
                var idx = start + row;
                var entry = items[idx];
                var y = listY + row;
                var selected = idx == selectedIndex;
                var bg = selected ? theme.SelectionBg : theme.PanelBg;
                canvas.Fill(new Rect(inner.X, y, inner.W, 1), new CellStyle(theme.Text, bg));

                var markerStyle = selected
                    ? new CellStyle(theme.Accent, bg, TextAttr.Bold)
                    : new CellStyle(theme.Faint, bg);
                canvas.Text(inner.X, y, selected ? "▸ " : "  ", markerStyle, 2);

                var catTag = $"[{entry.Category}] ";
                var catW = TextWidth.Of(catTag);
                canvas.Text(inner.X + 2, y, catTag, new CellStyle(theme.Accent, bg), catW);

                var hintW = string.IsNullOrWhiteSpace(entry.Hint) ? 0 : Math.Min(26, TextWidth.Of(entry.Hint) + 2);
                var titleX = inner.X + 2 + catW;
                var titleW = Math.Max(8, inner.Right - titleX - hintW);
                canvas.Text(titleX, y, entry.Title,
                    new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None), titleW);

                if (hintW > 0)
                {
                    canvas.Text(inner.Right - hintW + 1, y, entry.Hint,
                        new CellStyle(theme.Muted, bg), hintW - 1);
                }
            }
        }

        canvas.Text(inner.X, inner.Bottom - 1, "↑/↓ 选择   Enter 执行   Esc 关闭",
            new CellStyle(theme.Faint, theme.PanelBg), inner.W);
    }

    public static void RenderExitConfirmModal(Canvas canvas, bool confirmSelected, Theme theme)
    {
        var modal = canvas.Bounds.Center(Math.Min(46, canvas.Width - 6), 7);
        if (modal.IsEmpty)
        {
            return;
        }

        canvas.ClearImages(modal);
        canvas.Fill(modal, new CellStyle(theme.Text, theme.PanelBg));
        canvas.Box(modal, new CellStyle(theme.Warning, theme.PanelBg), "确认退出",
            new CellStyle(theme.Warning, theme.PanelBg, TextAttr.Bold));

        canvas.TextAligned(modal, modal.Y + 2, "确定要退出 Kugou TUI 播放器吗？",
            new CellStyle(theme.Text, theme.PanelBg, TextAttr.Bold), 1);

        var yesStyle = confirmSelected
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : new CellStyle(theme.Muted, theme.InputBg);
        var noStyle = !confirmSelected
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : new CellStyle(theme.Muted, theme.InputBg);

        var btnY = modal.Y + 4;
        var centerX = modal.X + modal.W / 2;
        canvas.Text(centerX - 16, btnY, "  确认退出 (q/Enter)  ", yesStyle, 22);
        canvas.Text(centerX + 4, btnY, "  取消 (Esc)  ", noStyle, 14);
    }

    public static string PageTitle(TerminalPage page) => page switch
    {
        TerminalPage.Daily => "每日推荐",
        TerminalPage.PersonalFm => "私人 FM",
        TerminalPage.Discover => "探索发现",
        TerminalPage.LocalMusic => "本地音乐",
        TerminalPage.Search => "搜索",
        TerminalPage.MyPlaylists => "我的歌单",
        TerminalPage.Queue => "播放队列",
        TerminalPage.Settings => "设置",
        TerminalPage.Account => "账号与登录",
        TerminalPage.History => "听歌历史",
        _ => page.ToString()
    };

    private static void DrawEqSlider(Canvas canvas, int x, int y, int width, float gain, Rgb? bg, Theme theme)
    {
        var center = width / 2;
        var pos = (int)Math.Round((gain + 12f) / 24f * (width - 1));
        pos = Math.Clamp(pos, 0, width - 1);
        for (var i = 0; i < width; i++)
        {
            if (i == pos)
            {
                canvas.Set(x + i, y, '●', new CellStyle(theme.Accent, bg, TextAttr.Bold));
            }
            else if (i == center)
            {
                canvas.Set(x + i, y, '┼', new CellStyle(theme.Muted, bg));
            }
            else
            {
                canvas.Set(x + i, y, '─', new CellStyle(theme.Faint, bg));
            }
        }
    }

    public static int ComputeScrollStart(int selectedIndex, int total, int visible)
    {
        if (total <= visible)
        {
            return 0;
        }

        var half = visible / 2;
        return Math.Clamp(selectedIndex - half, 0, total - visible);
    }
}
