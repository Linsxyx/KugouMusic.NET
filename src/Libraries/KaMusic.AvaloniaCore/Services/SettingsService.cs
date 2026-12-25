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
    private static Func<int, bool>? _outputDeviceAvailabilityValidator;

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

    /// <summary>
    ///     配置可选的音频输出设备可用性校验器。默认未配置，以保证纯配置加载与单元测试不隐式探测底层音频硬件。
    /// </summary>
    public static void ConfigureOutputDeviceValidator(Func<int, bool>? validator)
    {
        lock (SaveGate)
        {
            _outputDeviceAvailabilityValidator = validator;
        }
    }

    /// <summary>
    ///     使用指定校验器（或已配置的默认校验器）校验当前音频输出设备设置；不可用时回退到系统默认设备并返回是否发生了回退。
    /// </summary>
    public static bool ValidateAudioOutputDevice(Func<int, bool>? validator = null)
    {
        lock (SaveGate)
        {
            return NormalizeAudioOutputDevice(Settings, validator ?? _outputDeviceAvailabilityValidator);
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
                NormalizeSettingsLocked(Settings, _outputDeviceAvailabilityValidator);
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

    internal static void NormalizeSettings()
    {
        lock (SaveGate)
        {
            NormalizeSettingsLocked(Settings, _outputDeviceAvailabilityValidator);
        }
    }

    private static void NormalizeSettingsLocked(AppSettings settings, Func<int, bool>? outputDeviceValidator)
    {
        settings.LocalMusicFolders ??= new List<string>();
        settings.LocalPlaylistMetas ??= new Dictionary<string, LocalPlaylistMeta>();
        settings.JellyfinServers ??= new Dictionary<string, JellyfinServerSettings>();
        settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        settings.CustomDailyRecommend.Mode = CustomDailyRecommendSettings.NormalizeMode(
            settings.CustomDailyRecommend.Mode);
        settings.CustomDailyRecommend.Url = settings.CustomDailyRecommend.Url?.Trim() ?? string.Empty;
        settings.CustomDailyRecommend.BearerToken = settings.CustomDailyRecommend.BearerToken?.Trim() ?? string.Empty;
        settings.CustomDailyRecommend.DefaultSource = CustomDailyRecommendClient.NormalizeSource(
            settings.CustomDailyRecommend.DefaultSource);
        settings.GlobalShortcuts ??= new GlobalShortcutSettings();
        settings.MainWindowState ??= new MainWindowStateSettings();
        settings.DesktopLyricWindowPosition ??= new DesktopLyricWindowPositionSettings();
        settings.VerticalDesktopLyricWindowPosition ??= new DesktopLyricWindowPositionSettings();
        settings.WaylandDesktopLyricPosition ??= new();
        settings.WaylandVerticalDesktopLyricPosition ??= new();
        settings.AppTheme = NormalizeAppTheme(settings.AppTheme);
        if (!Enum.IsDefined(settings.MainWindowState.State))
            settings.MainWindowState.State = SavedMainWindowState.Normal;
        if (!Enum.IsDefined(settings.PlaybackMode))
            settings.PlaybackMode = PlayMode.Normal;
        if (!Enum.IsDefined(settings.UserPlaylistSongSortMode))
            settings.UserPlaylistSongSortMode = PlaylistSongSortMode.Default;
        if (!Enum.IsDefined(settings.LocalPlaylistSongSortMode))
            settings.LocalPlaylistSongSortMode = PlaylistSongSortMode.Default;
        if (!settings.HasDesktopLyricAlignmentPreference || !Enum.IsDefined(settings.DesktopLyricAlignment))
            settings.DesktopLyricAlignment = LyricAlignmentOption.Center;
        if (!Enum.IsDefined(settings.DesktopLyricLayoutMode))
            settings.DesktopLyricLayoutMode = DesktopLyricLayoutMode.Horizontal;
        settings.CustomBackgroundImagePath = string.IsNullOrWhiteSpace(settings.CustomBackgroundImagePath)
            ? null
            : settings.CustomBackgroundImagePath;
        settings.CustomBackgroundImageOpacity = Math.Clamp(settings.CustomBackgroundImageOpacity, 0.1, 1.0);
        settings.CustomBackgroundImageBlurRadius = Math.Clamp(settings.CustomBackgroundImageBlurRadius, 0.0, 30.0);
        if (!Enum.IsDefined(settings.CustomBackgroundSurfaceStyle))
            settings.CustomBackgroundSurfaceStyle = CustomBackgroundSurfaceStyle.Clear;
        if (!Enum.IsDefined(settings.BottomPlaybackBarMaterial))
            settings.BottomPlaybackBarMaterial = PlaybackBarMaterial.LiquidGlass;
        settings.MusicVolume = Math.Clamp(settings.MusicVolume, 0f, 1f);
        settings.PlaybackSpeed = Math.Clamp(settings.PlaybackSpeed, 0.5f, 2.0f);
        NormalizeAudioOutputDevice(settings, outputDeviceValidator);
        if (!Enum.IsDefined(settings.AudioChannelMode))
            settings.AudioChannelMode = AudioChannelMode.Auto;
        settings.CustomEqGains = NormalizeCustomEqGains(settings.CustomEqGains);
    }

    private static bool NormalizeAudioOutputDevice(AppSettings settings, Func<int, bool>? validator)
    {
        if (settings.AudioOutputDeviceId < AppSettings.SystemDefaultAudioOutputDeviceId)
        {
            settings.AudioOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
            return true;
        }

        if (settings.AudioOutputDeviceId == AppSettings.SystemDefaultAudioOutputDeviceId || validator is null)
            return false;

        try
        {
            if (!validator(settings.AudioOutputDeviceId))
            {
                settings.AudioOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "校验音频输出设备 {DeviceId} 可用性失败，已回退到系统默认设备。", settings.AudioOutputDeviceId);
            settings.AudioOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
            return true;
        }

        return false;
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
