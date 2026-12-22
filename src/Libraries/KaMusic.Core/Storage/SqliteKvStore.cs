namespace KaMusic.Core.Storage;

/// <summary>
///     实例化 SQLite KV 存储（按作用域与键隔离），绑定至指定的 <see cref="CoreStorageContext" />。
/// </summary>
public sealed class SqliteKvStore(CoreStorageContext storage)
{
    private readonly object _syncRoot = new();

    public static SqliteKvStore Default { get; } = new(CoreStorageContext.Default);

    public string? LoadValue(string scope, string key)
    {
        lock (_syncRoot)
        {
            storage.EnsureDatabaseCreated();
            using var connection = storage.CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM kv_store WHERE scope = $scope AND key = $key LIMIT 1;";
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }
    }

    public void SaveValue(string scope, string key, string value)
    {
        lock (_syncRoot)
        {
            storage.EnsureDatabaseCreated();
            using var connection = storage.CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO kv_store (scope, key, value, updated_at)
                VALUES ($scope, $key, $value, $updatedAt)
                ON CONFLICT(scope, key) DO UPDATE SET
                    value = excluded.value,
                    updated_at = excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            command.Parameters.AddWithValue("$updatedAt", CoreStorageContext.FormatDateTime(DateTime.UtcNow));
            command.ExecuteNonQuery();
        }
    }

    public void DeleteValue(string scope, string key)
    {
        lock (_syncRoot)
        {
            storage.EnsureDatabaseCreated();
            using var connection = storage.CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM kv_store WHERE scope = $scope AND key = $key;";
            command.Parameters.AddWithValue("$scope", scope);
            command.Parameters.AddWithValue("$key", key);
            command.ExecuteNonQuery();
        }
    }

    public static void DeleteFileIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best effort cleanup for migrated legacy JSON files.
        }
    }
}
