using System.Collections.Concurrent;
using System.Globalization;
using KaMusic.Core.Contracts;
using KaMusic.Core.Playback;
using KaMusic.Core.Storage;

namespace KaMusic.Core.Lyrics;

/// <summary>
///     跨桌面 / 移动 / CLI 共享的歌词时间轴偏移存储（写入共享 SQLite KV）：
///     支持单曲持久化偏移（±30s）与全局偏移（±10s，适配蓝牙耳机延迟），内存缓存保证 60fps 零 IO 延迟读取。
/// </summary>
public sealed class LyricOffsetStore
{
    public const int MinGlobalOffsetMs = -10_000;
    public const int MaxGlobalOffsetMs = 10_000;
    public const int MinTrackOffsetMs = -30_000;
    public const int MaxTrackOffsetMs = 30_000;
    public const int DefaultStepMs = 200;

    private const string StoreScope = "lyric_offset";
    private const string GlobalKey = "global";
    private const string TrackKeyPrefix = "track:";

    private readonly SqliteKvStore _kvStore;
    private readonly ConcurrentDictionary<string, int> _trackOffsets = new(StringComparer.Ordinal);
    private int _globalOffsetLoaded;
    private int _globalOffsetMs;

    public LyricOffsetStore(SqliteKvStore? kvStore = null)
    {
        _kvStore = kvStore ?? SqliteKvStore.Default;
    }

    /// <summary>偏移变化事件；参数为 null 表示全局偏移变化，否则为受影响的 trackKey。</summary>
    public event Action<string?>? OffsetChanged;

    public static string BuildTrackKey(Track? track) => PlaybackQueueCacheStore.BuildTrackKey(track);

    public int GetGlobalOffsetMs()
    {
        if (Volatile.Read(ref _globalOffsetLoaded) == 0)
        {
            var loaded = LoadInt(GlobalKey, MinGlobalOffsetMs, MaxGlobalOffsetMs);
            Interlocked.Exchange(ref _globalOffsetMs, loaded);
            Volatile.Write(ref _globalOffsetLoaded, 1);
        }

        return Volatile.Read(ref _globalOffsetMs);
    }

    public int SetGlobalOffsetMs(int offsetMs)
    {
        var clamped = Math.Clamp(offsetMs, MinGlobalOffsetMs, MaxGlobalOffsetMs);
        Interlocked.Exchange(ref _globalOffsetMs, clamped);
        Volatile.Write(ref _globalOffsetLoaded, 1);
        SaveInt(GlobalKey, clamped);
        OffsetChanged?.Invoke(null);
        return clamped;
    }

    public int AdjustGlobalOffsetMs(int deltaMs) => SetGlobalOffsetMs(GetGlobalOffsetMs() + deltaMs);

    public int GetTrackOffsetMs(string? trackKey)
    {
        if (string.IsNullOrWhiteSpace(trackKey))
            return 0;

        var normalized = trackKey.Trim();
        return _trackOffsets.GetOrAdd(
            normalized,
            key => LoadInt(TrackKeyPrefix + key, MinTrackOffsetMs, MaxTrackOffsetMs));
    }

    public int SetTrackOffsetMs(string? trackKey, int offsetMs)
    {
        if (string.IsNullOrWhiteSpace(trackKey))
            return 0;

        var normalized = trackKey.Trim();
        var clamped = Math.Clamp(offsetMs, MinTrackOffsetMs, MaxTrackOffsetMs);
        _trackOffsets[normalized] = clamped;
        SaveInt(TrackKeyPrefix + normalized, clamped);
        OffsetChanged?.Invoke(normalized);
        return clamped;
    }

    public int AdjustTrackOffsetMs(string? trackKey, int deltaMs) =>
        SetTrackOffsetMs(trackKey, GetTrackOffsetMs(trackKey) + deltaMs);

    public int ResetTrackOffset(string? trackKey) => SetTrackOffsetMs(trackKey, 0);

    public int GetEffectiveOffsetMs(string? trackKey) => GetGlobalOffsetMs() + GetTrackOffsetMs(trackKey);

    public static string FormatOffsetSeconds(int offsetMs)
    {
        if (offsetMs == 0)
            return "0.0s";

        var seconds = offsetMs / 1000.0;
        return string.Create(CultureInfo.InvariantCulture, $"{seconds:+0.0;-0.0;0.0}s");
    }

    private int LoadInt(string key, int min, int max)
    {
        try
        {
            var raw = _kvStore.LoadValue(StoreScope, key);
            if (!string.IsNullOrWhiteSpace(raw) &&
                int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return Math.Clamp(parsed, min, max);
            }
        }
        catch
        {
        }

        return 0;
    }

    private void SaveInt(string key, int value)
    {
        try
        {
            if (value == 0)
                _kvStore.DeleteValue(StoreScope, key);
            else
                _kvStore.SaveValue(StoreScope, key, value.ToString(CultureInfo.InvariantCulture));
        }
        catch
        {
        }
    }
}
