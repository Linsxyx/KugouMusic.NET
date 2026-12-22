using System;
using System.Collections.Generic;
using System.Globalization;
using KugouPlayer.ListeningHistory;

// 播放历史页的展示模型（指标卡、排行行、时间线条目）与时长 / 日期格式化规则。

namespace KugouAvaloniaPlayer.ViewModels;

public enum HistoryDeltaTone
{
    Neutral,
    Accent,
    Success,
    Warning
}

public readonly record struct HistoryDailyHeatmapEntry(DateTime Day, int Value);
public readonly record struct HistoryChartPoint(string Label, double Value);

/// <summary>一张指标卡的展示数据。</summary>
public sealed record HistoryMetric(
    string Label,
    double Value,
    string Suffix,
    int Decimals,
    string? Delta,
    HistoryDeltaTone DeltaTone,
    string Caption)
{
    public string DisplayValue => Value.ToString(Decimals == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + Suffix;

    public bool HasDelta => !string.IsNullOrWhiteSpace(Delta);
}

public sealed record HistoryArtistRow(
    int Rank,
    long SingerId,
    string Name,
    string? Cover,
    string Detail,
    double Ratio)
{
    public bool CanNavigate => SingerId > 0;
    public bool HasCover => !string.IsNullOrWhiteSpace(Cover);
}

public sealed record HistoryTopSongRow(int Rank, SongItem Song, string Detail);

public sealed record HistoryAlbumCard(int Rank, string Name, string Artist, string? Cover, string Detail)
{
    public bool HasCover => !string.IsNullOrWhiteSpace(Cover);

    public string Subtitle => string.IsNullOrWhiteSpace(Artist) ? Detail : $"{Artist} · {Detail}";
}

/// <summary>时间线分组头（今天 / 昨天 / 12月1日 周一）。</summary>
public sealed record HistoryDayHeaderItem(DateOnly Day, string Title, string Caption);

/// <summary>时间线中的一首歌（当天本机与云端记录已归并）。</summary>
public sealed record HistorySongRowItem(
    string SongKey,
    SongItem Song,
    string TimeText,
    string PlaysText,
    string? LocalSongKey = null,
    long CloudMixSongId = 0,
    bool HasLocal = true,
    bool HasCloud = false)
{
    public bool IsCloudOnly => !HasLocal && HasCloud;
    public string SourceBadgeText => IsCloudOnly ? "云端" : "";
    public bool HasSourceBadge => IsCloudOnly;
}

/// <summary>听歌时长、环比与日期的格式化规则。</summary>
public static class ListeningFormat
{
    private static readonly string[] WeekdayNames = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    /// <summary>时长 → (数值, 单位, 小数位)：不足 1 小时用分钟，不足 100 小时用小时，再往上用天。</summary>
    public static (double Value, string Suffix, int Decimals) Duration(long milliseconds)
    {
        var minutes = milliseconds / 60_000.0;
        if (minutes < 60)
            return (Math.Floor(minutes), " 分钟", 0);

        var hours = minutes / 60;
        if (hours < 100)
            return (Math.Round(hours, 1), " 小时", 1);

        return (Math.Round(hours / 24, 1), " 天", 1);
    }

    public static string DurationText(long milliseconds)
    {
        var (value, suffix, decimals) = Duration(milliseconds);
        return value.ToString(decimals == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + suffix;
    }

    /// <summary>环比文本与色调；没有上一周期时返回 null。</summary>
    public static (string? Text, HistoryDeltaTone Tone) Delta(double current, double? previous)
    {
        if (previous is null)
            return (null, HistoryDeltaTone.Neutral);

        if (previous.Value <= 0)
            return current > 0 ? ("新增", HistoryDeltaTone.Accent) : (null, HistoryDeltaTone.Neutral);

        var ratio = (current - previous.Value) / previous.Value;
        var percent = Math.Round(ratio * 100);
        if (percent == 0)
            return ("持平", HistoryDeltaTone.Neutral);

        return percent > 0
            ? ($"+{percent:0}%", HistoryDeltaTone.Success)
            : ($"{percent:0}%", HistoryDeltaTone.Neutral);
    }

    public static string DayTitle(DateOnly day, DateOnly today)
    {
        if (day == DateOnly.MinValue)
            return "较早的云端记录";
        if (day == today)
            return "今天";
        if (day == today.AddDays(-1))
            return "昨天";

        var weekday = WeekdayNames[(int)day.DayOfWeek];
        return day.Year == today.Year
            ? $"{day.Month}月{day.Day}日 {weekday}"
            : $"{day.Year}年{day.Month}月{day.Day}日 {weekday}";
    }

    public static string HeatmapTooltip(DateTime date, int minutes)
    {
        var day = $"{date.Month}月{date.Day}日 {WeekdayNames[(int)date.DayOfWeek]}";
        return minutes <= 0 ? $"{day} · 没有听歌" : $"{day} · 约 {minutes} 分钟";
    }

    /// <summary>热力图格子数值：实听分钟，有播放但时长为 0（迁移数据）时记 1 以便显示足迹。</summary>
    public static int HeatmapValue(DailyListening daily)
    {
        var minutes = (int)Math.Round(daily.ListenedMs / 60_000.0);
        return minutes > 0 ? minutes : daily.Plays > 0 ? 1 : 0;
    }
}
