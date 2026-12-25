using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using KaMusic.Core.Auth;
using KaMusic.Core.Recommendations;
using KugouAvaloniaPlayer.Models;
using Serilog;
using SimpleAudio;

namespace KugouAvaloniaPlayer.Services;

[JsonSerializable(typeof(GlobalShortcutSettings))]
[JsonSerializable(typeof(AudioChannelMode))]
[JsonSerializable(typeof(PlayMode))]
[JsonSerializable(typeof(LyricAlignmentOption))]
[JsonSerializable(typeof(DesktopLyricLayoutMode))]
[JsonSerializable(typeof(NowPlayingLyricDisplayMode))]
[JsonSerializable(typeof(NowPlayingBackgroundSource))]
[JsonSerializable(typeof(CustomBackgroundSurfaceStyle))]
[JsonSerializable(typeof(PlaybackBarMaterial))]
[JsonSerializable(typeof(SavedMainWindowState))]
[JsonSerializable(typeof(MainWindowStateSettings))]
[JsonSerializable(typeof(DesktopLyricWindowPositionSettings))]
[JsonSerializable(typeof(LocalPlaylistMeta))]
[JsonSerializable(typeof(JellyfinServerSettings))]
[JsonSerializable(typeof(CustomDailyRecommendSettings))]
[JsonSerializable(typeof(Dictionary<string, LocalPlaylistMeta>))]
[JsonSerializable(typeof(Dictionary<string, JellyfinServerSettings>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(AppSettings))]
internal partial class AppSettingsJsonContext : JsonSerializerContext
{
}

// 设置管理器
public static class SettingsManager
{
    private const string StoreScope = "settings";
    private const string StoreKey = "app";
    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(250);

    private static readonly Lock SaveGate = new();
    private static readonly Lock ScheduleGate = new();
    private static CancellationTokenSource? _pendingSaveCts;
    private static bool _hasPendingSave;
    private static long _saveVersion;
    private static ISessionProtector _sessionProtector = new PassThroughSessionProtector();

    private static string SettingsPath => Path.Combine(AppStoragePaths.DataDirectory, "AvaloniaPlayerSettings.json");

    private static readonly AppSettingsJsonContext JsonContext = new(new JsonSerializerOptions
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public static AppSettings Settings { get; private set; } = new();

    /// <summary>
    ///     配置应用设置中的敏感字段加解密保护器（BearerToken、Jellyfin ApiKey），并透明解密内存中已加载的密文。
    /// </summary>
    public static void ConfigureProtector(ISessionProtector? protector)
    {
        lock (SaveGate)
        {
            _sessionProtector = protector ?? new PassThroughSessionProtector();
            UnprotectLoadedSecrets(Settings, _sessionProtector);
        }
    }

    public static void Load()
    {
        CancelPendingScheduledSave();

        lock (SaveGate)
        {
            try
            {
                var json = AppSqliteStore.LoadValue(StoreScope, StoreKey);
                if (string.IsNullOrWhiteSpace(json) && File.Exists(SettingsPath))
                {
                    json = File.ReadAllText(SettingsPath);
                    AppSqliteStore.SaveValue(StoreScope, StoreKey, json);
                    AppSqliteStore.DeleteFileIfExists(SettingsPath);
                }

                if (string.IsNullOrWhiteSpace(json))
                    return;

                Settings = JsonSerializer.Deserialize(json, JsonContext.AppSettings) ?? new AppSettings();
                UnprotectLoadedSecrets(Settings, _sessionProtector);
                NormalizeSettings();
            }
            catch (Exception ex)
            {
                Settings = new AppSettings();
                Log.Warning(ex, "加载应用设置失败，已使用默认设置。");
            }
        }
    }

    /// <summary>
    ///     同步持久化当前设置（保持 100% 向后兼容；若存在已排队的防抖保存将一并合并取消）。
    /// </summary>
    public static void Save()
    {
        CancelPendingScheduledSave();

        lock (SaveGate)
        {
            SaveCoreLocked();
        }
    }

    /// <summary>
    ///     安排防抖异步落盘（默认 250ms），适用于音量拖拽、滑块调节等高频交互场景，避免阻塞 UI 线程。
    /// </summary>
    public static void ScheduleSave(TimeSpan? delay = null)
    {
        var effectiveDelay = delay is { } customDelay && customDelay >= TimeSpan.Zero
            ? customDelay
            : DefaultDebounceDelay;

        CancellationTokenSource? previousCts;
        CancellationTokenSource nextCts;
        long scheduledVersion;
        lock (ScheduleGate)
        {
            _saveVersion++;
            scheduledVersion = _saveVersion;
            _hasPendingSave = true;
            previousCts = _pendingSaveCts;
            nextCts = new CancellationTokenSource();
            _pendingSaveCts = nextCts;
        }

        if (previousCts != null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _ = RunDebouncedSaveAsync(effectiveDelay, scheduledVersion, nextCts);
    }

    /// <summary>
    ///     立即同步刷盘所有待处理的防抖设置写入（应用退出生命周期调用，确保不丢失最后一次修改）。
    /// </summary>
    public static void FlushPendingSave()
    {
        CancellationTokenSource? ctsToCancel;
        var shouldSave = false;
        lock (ScheduleGate)
        {
            ctsToCancel = _pendingSaveCts;
            _pendingSaveCts = null;
            if (_hasPendingSave)
            {
                _hasPendingSave = false;
                _saveVersion++;
                shouldSave = true;
            }
        }

        if (ctsToCancel != null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        lock (SaveGate)
        {
            if (shouldSave)
            {
                SaveCoreLocked();
            }
        }
    }

    private static async Task RunDebouncedSaveAsync(
        TimeSpan delay,
        long scheduledVersion,
        CancellationTokenSource cts)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            lock (ScheduleGate)
            {
                if (ReferenceEquals(_pendingSaveCts, cts))
                    _pendingSaveCts = null;
            }

            cts.Dispose();
        }

        lock (SaveGate)
        {
            lock (ScheduleGate)
            {
                if (!_hasPendingSave || _saveVersion != scheduledVersion)
                    return;

                _hasPendingSave = false;
            }

            SaveCoreLocked();
        }
    }

    private static void CancelPendingScheduledSave()
    {
        CancellationTokenSource? ctsToCancel;
        lock (ScheduleGate)
        {
            ctsToCancel = _pendingSaveCts;
            _pendingSaveCts = null;
            _hasPendingSave = false;
            _saveVersion++;
        }

        if (ctsToCancel != null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static void SaveCoreLocked()
    {
        try
        {
            var plainJson = JsonSerializer.Serialize(Settings, JsonContext.AppSettings);
            var jsonToStore = ProtectSecretsInSettingsJson(plainJson, _sessionProtector);
            AppSqliteStore.SaveValue(StoreScope, StoreKey, jsonToStore);
            AppSqliteStore.DeleteFileIfExists(SettingsPath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "保存应用设置失败。");
        }
    }

    private static string ProtectSecretsInSettingsJson(string plainJson, ISessionProtector protector)
    {
        if (protector is PassThroughSessionProtector)
            return plainJson;

        using var doc = JsonDocument.Parse(plainJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return plainJson;

        using var buffer = new MemoryStream(plainJson.Length + 256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals(nameof(AppSettings.CustomDailyRecommend)) &&
                    prop.Value.ValueKind == JsonValueKind.Object)
                {
                    writer.WritePropertyName(prop.Name);
                    WriteObjectWithProtectedProperty(
                        writer,
                        prop.Value,
                        nameof(CustomDailyRecommendSettings.BearerToken),
                        protector);
                }
                else if (prop.NameEquals(nameof(AppSettings.JellyfinServers)) &&
                         prop.Value.ValueKind == JsonValueKind.Object)
                {
                    writer.WritePropertyName(prop.Name);
                    writer.WriteStartObject();
                    foreach (var serverProp in prop.Value.EnumerateObject())
                    {
                        writer.WritePropertyName(serverProp.Name);
                        if (serverProp.Value.ValueKind == JsonValueKind.Object)
                        {
                            WriteObjectWithProtectedProperty(
                                writer,
                                serverProp.Value,
                                nameof(JellyfinServerSettings.ApiKey),
                                protector);
                        }
                        else
                        {
                            serverProp.Value.WriteTo(writer);
                        }
                    }

                    writer.WriteEndObject();
                }
                else
                {
                    prop.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void WriteObjectWithProtectedProperty(
        Utf8JsonWriter writer,
        JsonElement obj,
        string secretPropertyName,
        ISessionProtector protector)
    {
        writer.WriteStartObject();
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.NameEquals(secretPropertyName) && prop.Value.ValueKind == JsonValueKind.String)
            {
                var raw = prop.Value.GetString() ?? string.Empty;
                var protectedValue = string.IsNullOrEmpty(raw)
                    ? raw
                    : ProtectedSecretCodec.ProtectIfNeeded(protector, raw);
                writer.WriteString(prop.Name, protectedValue);
            }
            else
            {
                prop.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void UnprotectLoadedSecrets(AppSettings settings, ISessionProtector protector)
    {
        if (settings.CustomDailyRecommend != null &&
            !string.IsNullOrEmpty(settings.CustomDailyRecommend.BearerToken))
        {
            if (ProtectedSecretCodec.TryUnprotectOrPlaintext(
                    protector,
                    settings.CustomDailyRecommend.BearerToken,
                    out var plainToken))
            {
                settings.CustomDailyRecommend.BearerToken = plainToken;
            }
            else
            {
                Log.Warning("解密自定义每日推荐 BearerToken 失败，已清空该凭据。");
                settings.CustomDailyRecommend.BearerToken = string.Empty;
            }
        }

        if (settings.JellyfinServers != null)
        {
            foreach (var (serverKey, server) in settings.JellyfinServers)
            {
                if (server == null || string.IsNullOrEmpty(server.ApiKey))
                    continue;

                if (ProtectedSecretCodec.TryUnprotectOrPlaintext(protector, server.ApiKey, out var plainApiKey))
                {
                    server.ApiKey = plainApiKey;
                }
                else
                {
                    Log.Warning("解密 Jellyfin 服务器 ApiKey 失败，已清空该凭据。 server={Server}", serverKey);
                    server.ApiKey = string.Empty;
                }
            }
        }
    }

    private static string NormalizeAppTheme(string? theme)
    {
        return theme switch
        {
            AppSettings.ThemeDark => AppSettings.ThemeDark,
            AppSettings.ThemeLight => AppSettings.ThemeLight,
            _ => AppSettings.ThemeDefault
        };
    }

    public static void ResetSettings()
    {
        try
        {
            var localFolders = Settings.LocalMusicFolders;
            var localMetas = Settings.LocalPlaylistMetas;
            var jellyfinServers = Settings.JellyfinServers;
            var lastJellyfinServerFingerprint = Settings.LastJellyfinServerFingerprint;
            var customDailyRecommend = Settings.CustomDailyRecommend;
            Settings = new AppSettings
            {
                LocalMusicFolders = localFolders,
                LocalPlaylistMetas = localMetas,
                JellyfinServers = jellyfinServers,
                LastJellyfinServerFingerprint = lastJellyfinServerFingerprint,
                CustomDailyRecommend = customDailyRecommend
            };
            Save();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "重置应用设置失败。");
        }
    }

    private static void NormalizeSettings()
    {
        Settings.LocalMusicFolders ??= new List<string>();
        Settings.LocalPlaylistMetas ??= new Dictionary<string, LocalPlaylistMeta>();
        Settings.JellyfinServers ??= new Dictionary<string, JellyfinServerSettings>();
        Settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        Settings.CustomDailyRecommend.Mode = CustomDailyRecommendSettings.NormalizeMode(
            Settings.CustomDailyRecommend.Mode);
        Settings.CustomDailyRecommend.Url = Settings.CustomDailyRecommend.Url?.Trim() ?? string.Empty;
        Settings.CustomDailyRecommend.BearerToken = Settings.CustomDailyRecommend.BearerToken?.Trim() ?? string.Empty;
        Settings.CustomDailyRecommend.DefaultSource = CustomDailyRecommendClient.NormalizeSource(
            Settings.CustomDailyRecommend.DefaultSource);
        Settings.GlobalShortcuts ??= new GlobalShortcutSettings();
        Settings.MainWindowState ??= new MainWindowStateSettings();
        Settings.DesktopLyricWindowPosition ??= new DesktopLyricWindowPositionSettings();
        Settings.VerticalDesktopLyricWindowPosition ??= new DesktopLyricWindowPositionSettings();
        Settings.WaylandDesktopLyricPosition ??= new();
        Settings.WaylandVerticalDesktopLyricPosition ??= new();
        Settings.AppTheme = NormalizeAppTheme(Settings.AppTheme);
        if (!Enum.IsDefined(Settings.MainWindowState.State))
            Settings.MainWindowState.State = SavedMainWindowState.Normal;
        if (!Enum.IsDefined(Settings.PlaybackMode))
            Settings.PlaybackMode = PlayMode.Normal;
        if (!Enum.IsDefined(Settings.UserPlaylistSongSortMode))
            Settings.UserPlaylistSongSortMode = PlaylistSongSortMode.Default;
        if (!Enum.IsDefined(Settings.LocalPlaylistSongSortMode))
            Settings.LocalPlaylistSongSortMode = PlaylistSongSortMode.Default;
        if (!Settings.HasDesktopLyricAlignmentPreference || !Enum.IsDefined(Settings.DesktopLyricAlignment))
            Settings.DesktopLyricAlignment = LyricAlignmentOption.Center;
        if (!Enum.IsDefined(Settings.DesktopLyricLayoutMode))
            Settings.DesktopLyricLayoutMode = DesktopLyricLayoutMode.Horizontal;
        Settings.CustomBackgroundImagePath = string.IsNullOrWhiteSpace(Settings.CustomBackgroundImagePath)
            ? null
            : Settings.CustomBackgroundImagePath;
        Settings.CustomBackgroundImageOpacity = Math.Clamp(Settings.CustomBackgroundImageOpacity, 0.1, 1.0);
        Settings.CustomBackgroundImageBlurRadius = Math.Clamp(Settings.CustomBackgroundImageBlurRadius, 0.0, 30.0);
        if (!Enum.IsDefined(Settings.CustomBackgroundSurfaceStyle))
            Settings.CustomBackgroundSurfaceStyle = CustomBackgroundSurfaceStyle.Clear;
        if (!Enum.IsDefined(Settings.BottomPlaybackBarMaterial))
            Settings.BottomPlaybackBarMaterial = PlaybackBarMaterial.LiquidGlass;
        Settings.MusicVolume = Math.Clamp(Settings.MusicVolume, 0f, 1f);
        Settings.PlaybackSpeed = Math.Clamp(Settings.PlaybackSpeed, 0.5f, 2.0f);
        if (!SimpleAudioPlayer.IsOutputDeviceAvailable(Settings.AudioOutputDeviceId))
            Settings.AudioOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
        if (!Enum.IsDefined(Settings.AudioChannelMode))
            Settings.AudioChannelMode = AudioChannelMode.Auto;
        Settings.CustomEqGains = NormalizeCustomEqGains(Settings.CustomEqGains);
    }

    private static float[] NormalizeCustomEqGains(float[]? gains)
    {
        if (gains is { Length: AppSettings.CustomEqBandCount })
            return gains;

        var normalized = new float[AppSettings.CustomEqBandCount];
        if (gains == null)
            return normalized;

        Array.Copy(gains, normalized, Math.Min(gains.Length, normalized.Length));
        return normalized;
    }
}
