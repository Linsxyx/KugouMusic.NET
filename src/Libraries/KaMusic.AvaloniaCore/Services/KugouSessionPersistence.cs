using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using KuGou.Net.Protocol.Session;

namespace KugouAvaloniaPlayer.Services;

public sealed class KugouSessionPersistence(ISessionProtector? protector = null) : ISessionPersistence
{
    private const string StoreScope = "session";
    private const string StoreKey = "default";
    private readonly ISessionProtector _protector = protector ?? new PassThroughSessionProtector();

    private static string SessionPath => Path.Combine(AppStoragePaths.DataDirectory, "session.json");

    private static readonly KugouSessionJsonContext JsonContext = new(new JsonSerializerOptions
    {
        WriteIndented = false
    });

    public KgSession? Load()
    {
        try
        {
            var content = AppSqliteStore.LoadValue(StoreScope, StoreKey);
            if (string.IsNullOrWhiteSpace(content))
            {
                if (!File.Exists(SessionPath)) return null;

                content = File.ReadAllText(SessionPath);
                AppSqliteStore.SaveValue(StoreScope, StoreKey, content);
                AppSqliteStore.DeleteFileIfExists(SessionPath);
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
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            RestrictDirectoryAccess(dir);

            var json = JsonSerializer.Serialize(session, JsonContext.KgSession);
            var content = _protector.Protect(json);
            AppSqliteStore.SaveValue(StoreScope, StoreKey, content);
            AppSqliteStore.DeleteFileIfExists(SessionPath);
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
            AppSqliteStore.DeleteValue(StoreScope, StoreKey);
            AppSqliteStore.DeleteFileIfExists(SessionPath);
        }
        catch
        {
            // Ignore deletion failures.
        }
    }

    private static void RestrictDirectoryAccess(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || OperatingSystem.IsWindows()) return;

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
internal partial class KugouSessionJsonContext : JsonSerializerContext
{
}
