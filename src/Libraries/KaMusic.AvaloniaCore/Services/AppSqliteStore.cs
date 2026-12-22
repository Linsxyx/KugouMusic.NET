using KaMusic.Core.Storage;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     兼容层：转发至 <see cref="SqliteKvStore.Default" />。
/// </summary>
public static class AppSqliteStore
{
    public static string? LoadValue(string scope, string key) => SqliteKvStore.Default.LoadValue(scope, key);

    public static void SaveValue(string scope, string key, string value) =>
        SqliteKvStore.Default.SaveValue(scope, key, value);

    public static void DeleteValue(string scope, string key) => SqliteKvStore.Default.DeleteValue(scope, key);

    public static void DeleteFileIfExists(string path) => SqliteKvStore.DeleteFileIfExists(path);
}
