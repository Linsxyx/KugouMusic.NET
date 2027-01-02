using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KaMusic.Cli.Tui;
using KugouPlayer.ListeningHistory;

namespace KaMusic.Cli.Views;

// 听歌历史与统计看板视图：顶部统计摘要 + 24 小时时段分布 + 最近播放/常听歌曲/常听歌手三标签切换。

internal static class HistoryView
{
    private static readonly char[] SparkChars = ['▁', '▂', '▃', '▄', '▅', '▆', '▇', '█'];

    public static string RangeLabel(ListeningRangeKind kind) => kind switch
    {
        ListeningRangeKind.Last7Days => "近 7 天",
        ListeningRangeKind.Last30Days => "近 30 天",
        ListeningRangeKind.ThisYear => "今年",
        _ => "全部时间"
    };

    public static ListeningRangeKind NextRange(ListeningRangeKind kind) => kind switch
    {
        ListeningRangeKind.Last7Days => ListeningRangeKind.Last30Days,
        ListeningRangeKind.Last30Days => ListeningRangeKind.ThisYear,
        ListeningRangeKind.ThisYear => ListeningRangeKind.All,
        _ => ListeningRangeKind.Last7Days
    };

    public static void Render(
        Canvas canvas,
        Rect area,
        TerminalHistorySnapshot snapshot,
        TerminalHistoryTab activeTab,
        int selectedIndex,
        bool focused,
        bool isLoading,
        Theme theme)
    {
        var border = focused ? new CellStyle(theme.Accent) : theme.BorderStyle;
        var header = $"听歌历史与统计 · {RangeLabel(snapshot.RangeKind)} · m 切范围 · [ / ] 切标签";
        canvas.Box(area, border, header, focused ? theme.AccentBold : theme.Bold);
        var inner = area.Inset(2, 1);
        if (inner.H < 5 || inner.W < 20)
        {
            return;
        }

        var y = inner.Y;
        RenderSummaryStrip(canvas, new Rect(inner.X, y, inner.W, 2), snapshot, theme);
        y += 2;
        canvas.HLine(inner.X, y++, inner.W, theme.FaintStyle);

        RenderTabBar(canvas, inner.X, y++, inner.W, activeTab, snapshot, theme);
        canvas.HLine(inner.X, y++, inner.W, theme.FaintStyle);

        var contentArea = new Rect(inner.X, y, inner.W, Math.Max(0, inner.Bottom - y));
        if (contentArea.H < 2)
        {
            return;
        }

        if (isLoading)
        {
            canvas.TextAligned(contentArea, contentArea.Y + contentArea.H / 2, "正在汇总听歌历史...", theme.AccentStyle, 1);
            return;
        }

        switch (activeTab)
        {
            case TerminalHistoryTab.Timeline:
                RenderHistorySongs(canvas, contentArea, snapshot.Timeline, "最近播放时间", selectedIndex, focused, theme);
                break;
            case TerminalHistoryTab.TopSongs:
                RenderHistorySongs(canvas, contentArea, snapshot.TopSongs, "累计时长", selectedIndex, focused, theme);
                break;
            case TerminalHistoryTab.TopArtists:
                RenderTopArtists(canvas, contentArea, snapshot.TopArtists, selectedIndex, focused, theme);
                break;
        }
    }

    public static Rect GetListArea(Rect contentRect)
    {
        var inner = contentRect.Inset(2, 1);
        return inner.SkipTop(7);
    }

    public static int GetTabBarY(Rect contentRect) => contentRect.Inset(2, 1).Y + 3;

    public static TerminalHistoryTab? HitTestTab(Rect contentRect, int mouseX, int mouseY)
    {
        var inner = contentRect.Inset(2, 1);
        if (mouseY != inner.Y + 3)
            return null;

        var relX = mouseX - inner.X;
        if (relX is >= 0 and < 14)
            return TerminalHistoryTab.Timeline;
        if (relX is >= 15 and < 29)
            return TerminalHistoryTab.TopSongs;
        if (relX is >= 30 and < 44)
            return TerminalHistoryTab.TopArtists;
        return null;
    }

    public static bool HitTestRangeToggle(Rect contentRect, int mouseX, int mouseY)
    {
        var inner = contentRect.Inset(2, 1);
        return mouseY == inner.Y && mouseX >= inner.X && mouseX < inner.Right;
    }

    private static void RenderSummaryStrip(Canvas canvas, Rect area, TerminalHistorySnapshot snapshot, Theme theme)
    {
        var s = snapshot.Summary;
        var duration = TerminalDataService.FormatDurationCompact(s.ListenedMs);
        canvas.Spans(area.X, area.Y, area.W,
            ($"[{RangeLabel(snapshot.RangeKind)}]  ", theme.AccentBold),
            ("听歌时长 ", theme.MutedStyle),
            ($"{duration}   ", theme.Bold),
            ("播放 ", theme.MutedStyle),
            ($"{s.Plays} 次   ", theme.Bold),
            ("曲目 ", theme.MutedStyle),
            ($"{s.DistinctSongs} 首   ", theme.Bold),
            ("歌手 ", theme.MutedStyle),
            ($"{s.DistinctArtists} 位", theme.Bold));

        if (area.H >= 2)
        {
            var spark = BuildHourlySparkline(snapshot.Hourly);
            canvas.Spans(area.X, area.Y + 1, area.W,
                ("24h 节律 ", theme.FaintStyle),
                ("00 ", theme.FaintStyle),
                (spark, theme.AccentStyle),
                (" 23", theme.FaintStyle));
        }
    }

    private static string BuildHourlySparkline(IReadOnlyList<HourlyListening> hourly)
    {
        var counts = new long[24];
        long max = 0;
        foreach (var item in hourly)
        {
            if (item.Hour is >= 0 and < 24)
            {
                var value = item.ListenedMs > 0 ? item.ListenedMs : item.Plays;
                counts[item.Hour] = value;
                if (value > max)
                    max = value;
            }
        }

        var chars = new char[24];
        for (var h = 0; h < 24; h++)
        {
            if (max <= 0 || counts[h] <= 0)
            {
                chars[h] = '·';
                continue;
            }

            var idx = (int)Math.Round((counts[h] / (double)max) * (SparkChars.Length - 1));
            chars[h] = SparkChars[Math.Clamp(idx, 0, SparkChars.Length - 1)];
        }

        return new string(chars);
    }

    private static void RenderTabBar(
        Canvas canvas,
        int x,
        int y,
        int width,
        TerminalHistoryTab activeTab,
        TerminalHistorySnapshot snapshot,
        Theme theme)
    {
        var t1Style = activeTab == TerminalHistoryTab.Timeline
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : theme.MutedStyle;
        var t2Style = activeTab == TerminalHistoryTab.TopSongs
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : theme.MutedStyle;
        var t3Style = activeTab == TerminalHistoryTab.TopArtists
            ? new CellStyle(theme.Text, theme.SelectionBg, TextAttr.Bold)
            : theme.MutedStyle;

        var col = x;
        canvas.Text(col, y, $" [最近播放 {snapshot.Timeline.Count}] ", t1Style, 15);
        col += 16;
        canvas.Text(col, y, $" [常听歌曲 {snapshot.TopSongs.Count}] ", t2Style, 15);
        col += 16;
        canvas.Text(col, y, $" [常听歌手 {snapshot.TopArtists.Count}] ", t3Style, 15);
        col += 16;
        if (width > col - x + 10)
        {
            canvas.Text(col, y, "Enter 播放/看歌手 · m 换周期 · r 刷新", theme.FaintStyle, x + width - col);
        }
    }

    private static void RenderHistorySongs(
        Canvas canvas,
        Rect area,
        IReadOnlyList<TerminalHistorySongEntry> entries,
        string rightHeader,
        int selectedIndex,
        bool focused,
        Theme theme)
    {
        var numW = 4;
        var playsW = 7;
        var timeW = 10;
        var rest = Math.Max(12, area.W - numW - playsW - timeW - 4);
        var singerW = Math.Clamp(rest / 3, 10, 22);
        var nameW = Math.Max(8, rest - singerW);

        var x = area.X;
        canvas.Text(x, area.Y, "#", theme.MutedStyle, numW);
        x += numW + 1;
        canvas.Text(x, area.Y, "歌曲", theme.MutedStyle, nameW);
        x += nameW + 1;
        canvas.Text(x, area.Y, "歌手", theme.MutedStyle, singerW);
        x += singerW + 1;
        canvas.Text(x, area.Y, "次数", theme.MutedStyle, playsW);
        x += playsW + 1;
        canvas.Text(x, area.Y, rightHeader, theme.MutedStyle, timeW);
        canvas.HLine(area.X, area.Y + 1, area.W, theme.FaintStyle);

        var listArea = area.SkipTop(2);
        if (entries.Count == 0)
        {
            canvas.TextAligned(listArea, listArea.Y + listArea.H / 2, "当前时间范围暂无听歌记录", theme.MutedStyle, 1);
            return;
        }

        var visible = Math.Max(1, listArea.H);
        var start = WorkspaceViews.ComputeScrollStart(selectedIndex, entries.Count, visible);
        for (var row = 0; row < visible && start + row < entries.Count; row++)
        {
            var idx = start + row;
            var entry = entries[idx];
            var song = entry.Song;
            var selected = idx == selectedIndex;
            var y = listArea.Y + row;
            var bg = selected ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;
            if (bg.HasValue)
                canvas.Fill(new Rect(area.X - 1, y, area.W + 2, 1), new CellStyle(Bg: bg));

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
            canvas.Text(col, y, $"{entry.Plays}次", new CellStyle(theme.Accent, bg), playsW);
            col += playsW + 1;
            canvas.Text(col, y, entry.TimeLabel, secondary, timeW);
        }
    }

    private static void RenderTopArtists(
        Canvas canvas,
        Rect area,
        IReadOnlyList<ArtistRank> artists,
        int selectedIndex,
        bool focused,
        Theme theme)
    {
        var numW = 4;
        var playsW = 8;
        var songsW = 8;
        var timeW = 10;
        var nameW = Math.Max(10, area.W - numW - playsW - songsW - timeW - 4);

        var x = area.X;
        canvas.Text(x, area.Y, "#", theme.MutedStyle, numW);
        x += numW + 1;
        canvas.Text(x, area.Y, "歌手", theme.MutedStyle, nameW);
        x += nameW + 1;
        canvas.Text(x, area.Y, "曲目", theme.MutedStyle, songsW);
        x += songsW + 1;
        canvas.Text(x, area.Y, "播放", theme.MutedStyle, playsW);
        x += playsW + 1;
        canvas.Text(x, area.Y, "累计时长", theme.MutedStyle, timeW);
        canvas.HLine(area.X, area.Y + 1, area.W, theme.FaintStyle);

        var listArea = area.SkipTop(2);
        if (artists.Count == 0)
        {
            canvas.TextAligned(listArea, listArea.Y + listArea.H / 2, "当前时间范围暂无歌手统计", theme.MutedStyle, 1);
            return;
        }

        var visible = Math.Max(1, listArea.H);
        var start = WorkspaceViews.ComputeScrollStart(selectedIndex, artists.Count, visible);
        for (var row = 0; row < visible && start + row < artists.Count; row++)
        {
            var idx = start + row;
            var artist = artists[idx];
            var selected = idx == selectedIndex;
            var y = listArea.Y + row;
            var bg = selected ? focused ? theme.SelectionBg : theme.SelectionDimBg : (Rgb?)null;
            if (bg.HasValue)
                canvas.Fill(new Rect(area.X - 1, y, area.W + 2, 1), new CellStyle(Bg: bg));

            var primary = new CellStyle(theme.Text, bg, selected ? TextAttr.Bold : TextAttr.None);
            var secondary = new CellStyle(theme.Muted, bg);
            var col = area.X;
            canvas.Text(col, y, selected ? "▸" : $"{idx + 1}", primary, numW);
            col += numW + 1;
            canvas.Text(col, y, artist.Name, primary, nameW);
            col += nameW + 1;
            canvas.Text(col, y, $"{artist.Songs}首", secondary, songsW);
            col += songsW + 1;
            canvas.Text(col, y, $"{artist.Plays}次", new CellStyle(theme.Accent, bg), playsW);
            col += playsW + 1;
            canvas.Text(col, y, TerminalDataService.FormatDurationCompact(artist.ListenedMs), secondary, timeW);
        }
    }
}
