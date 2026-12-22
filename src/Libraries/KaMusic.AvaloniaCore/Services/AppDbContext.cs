using System;
using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     兼容层：转发至 <see cref="CoreStorageContext.Default" />。
/// </summary>
public static class AppDatabase
{
    public static string DatabasePath => CoreStorageContext.Default.DatabasePath;

    public static SqliteConnection CreateConnection() => CoreStorageContext.Default.CreateConnection();

    public static Task<SqliteConnection> CreateConnectionAsync(CancellationToken cancellationToken = default) =>
        CoreStorageContext.Default.CreateConnectionAsync(cancellationToken);

    public static void EnsureDatabaseCreated() => CoreStorageContext.Default.EnsureDatabaseCreated();

    /// <summary>主动释放所有 SQLite 连接池，避免进程退出阶段在 ProcessExit 中执行阻塞式 WAL checkpoint。</summary>
    public static void CloseAllPools() => CoreStorageContext.Default.CloseAllPools();

    public static string FormatDateTime(DateTime value) => CoreStorageContext.FormatDateTime(value);

    public static DateTime ReadDateTime(SqliteDataReader reader, string name) =>
        CoreStorageContext.ReadDateTime(reader, name);
}
