using System.Globalization;
using Microsoft.Data.Sqlite;

// 统计时间范围：全部基于写入时固定下来的 local_day（yyyy-MM-dd 字符串）比较，跨时区 / 夏令时不会漂移。

namespace KugouPlayer.ListeningHistory;

public enum ListeningRangeKind
{
    Last7Days,
    Last30Days,
    ThisYear,
    All
}

/// <summary>按本地日期的闭区间范围，FromDay / ToDay 为 null 表示不限。</summary>
public readonly record struct ListeningRange(DateOnly? FromDay, DateOnly? ToDay)
{
    public static ListeningRange All => new(null, null);

    /// <summary>按范围类型和「今天」生成范围。</summary>
    public static ListeningRange Create(ListeningRangeKind kind, DateOnly today) => kind switch
    {
        ListeningRangeKind.Last7Days => new ListeningRange(today.AddDays(-6), today),
        ListeningRangeKind.Last30Days => new ListeningRange(today.AddDays(-29), today),
        ListeningRangeKind.ThisYear => new ListeningRange(new DateOnly(today.Year, 1, 1), today),
        _ => All
    };

    /// <summary>用于环比的上一周期；「全部」没有上一周期。</summary>
    public static ListeningRange? CreatePrevious(ListeningRangeKind kind, DateOnly today) => kind switch
    {
        ListeningRangeKind.Last7Days => new ListeningRange(today.AddDays(-13), today.AddDays(-7)),
        ListeningRangeKind.Last30Days => new ListeningRange(today.AddDays(-59), today.AddDays(-30)),
        ListeningRangeKind.ThisYear => new ListeningRange(new DateOnly(today.Year - 1, 1, 1), today.AddYears(-1)),
        _ => null
    };

    public static ListeningRange SingleDay(DateOnly day) => new(day, day);

    public static string FormatDay(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static DateOnly ParseDay(string text) =>
        DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>生成 SQL 过滤片段（参数名固定为 $rangeFrom / $rangeTo），不限时返回 <c>1 = 1</c>。</summary>
    internal string SqlFilter(string column)
    {
        return (FromDay, ToDay) switch
        {
            ({ }, { }) => $"({column} >= $rangeFrom AND {column} <= $rangeTo)",
            ({ }, null) => $"({column} >= $rangeFrom)",
            (null, { }) => $"({column} <= $rangeTo)",
            _ => "(1 = 1)"
        };
    }

    internal void AddParameters(SqliteCommand command)
    {
        if (FromDay is { } from)
            command.Parameters.AddWithValue("$rangeFrom", FormatDay(from));
        if (ToDay is { } to)
            command.Parameters.AddWithValue("$rangeTo", FormatDay(to));
    }
}
