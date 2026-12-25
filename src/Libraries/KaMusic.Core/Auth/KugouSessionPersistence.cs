using System.Text.Json;
using System.Text.Json.Serialization;
using KaMusic.Core.Storage;
using KuGou.Net.Protocol.Session;

namespace KaMusic.Core.Auth;

/// <summary>
///     实例化酷狗会话持久化实现（SQLite KV + 兼容迁移旧 session.json），支持宿主自定义加解密器与独立存储隔离。
/// </summary>
public sealed class KugouSessionPersistence : ISessionPersistence
{
    private const string StoreScope = "session";
    private const string StoreKey = "default";

    private readonly CoreStorageContext _storage;
    private readonly SqliteKvStore _kvStore;
    private readonly ISessionProtector _protector;

    private static readonly KugouSessionJsonContext JsonContext = new(new JsonSerializerOptions
    {
        WriteIndented = false
    });

    public KugouSessionPersistence(ISessionProtector? protector = null)
        : this(CoreStorageContext.Default, SqliteKvStore.Default, protector)
    {
    }

    public KugouSessionPersistence(
        CoreStorageContext storage,
        SqliteKvStore kvStore,
        ISessionProtector? protector = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(kvStore);
        _storage = storage;
        _kvStore = kvStore;
        _protector = protector ?? new PassThroughSessionProtector();
        ProtectedSecretCodec.BindStoreProtector(kvStore, _protector);
    }

    private string SessionPath => Path.Combine(_storage.DataDirectory, "session.json");

    public KgSession? Load()
    {
        try
        {
            var content = _kvStore.LoadValue(StoreScope, StoreKey);
            if (string.IsNullOrWhiteSpace(content))
            {
                if (!File.Exists(SessionPath))
                    return null;

                content = File.ReadAllText(SessionPath);
                _kvStore.SaveValue(StoreScope, StoreKey, content);
                SqliteKvStore.DeleteFileIfExists(SessionPath);
            }

            var json = _protector.Unprotect(content);
            return JsonSerializer.Deserialize(json, JsonContext.KgSession);
        }
        catch
        {
            return null;
        }
    }

    public void Save(KgSession session)
    {
        try
        {
            var dir = Path.GetDirectoryName(SessionPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            RestrictDirectoryAccess(dir);

            var json = JsonSerializer.Serialize(session, JsonContext.KgSession);
            var content = _protector.Protect(json);
            _kvStore.SaveValue(StoreScope, StoreKey, content);
            SqliteKvStore.DeleteFileIfExists(SessionPath);
        }
        catch
        {
            // Ignore persistence failures to avoid breaking core playback/login flows.
        }
    }

    public void Clear()
    {
        try
        {
            _kvStore.DeleteValue(StoreScope, StoreKey);
            SqliteKvStore.DeleteFileIfExists(SessionPath);
        }
        catch
        {
            // Ignore deletion failures.
        }
    }

    private static void RestrictDirectoryAccess(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || OperatingSystem.IsWindows())
            return;

        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            // Best effort: older file systems may not support Unix file modes.
        }
    }
}

[JsonSerializable(typeof(KgSession))]
internal partial class KugouSessionJsonContext : JsonSerializerContext;
