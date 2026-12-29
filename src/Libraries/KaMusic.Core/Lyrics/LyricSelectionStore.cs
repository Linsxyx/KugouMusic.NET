using System.Collections.Concurrent;
using System.Text.Json;
using KaMusic.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Lyrics;

/// <summary>
///     单曲自定义歌词版本选择持久化存储（基于 SQLite KV 表按歌曲身份键保存，带轻量内存缓存避免切歌热路径重复查库）。
/// </summary>
public sealed class LyricSelectionStore(
    SqliteKvStore? kvStore = null,
    ILogger<LyricSelectionStore>? logger = null)
{
    private const string StoreScope = "lyric_selection";

    private readonly SqliteKvStore _kvStore = kvStore ?? SqliteKvStore.Default;
    private readonly ILogger<LyricSelectionStore> _logger = logger ?? NullLogger<LyricSelectionStore>.Instance;
    private readonly ConcurrentDictionary<string, OnlineLyricCandidate?> _cache = new(StringComparer.Ordinal);

    public static LyricSelectionStore Default { get; } = new(SqliteKvStore.Default);

    public OnlineLyricCandidate? Load(string? trackIdentityKey)
    {
        if (string.IsNullOrWhiteSpace(trackIdentityKey))
            return null;

        var normalizedKey = trackIdentityKey.Trim();
        if (_cache.TryGetValue(normalizedKey, out var cached))
            return cached;

        try
        {
            var json = _kvStore.LoadValue(StoreScope, normalizedKey);
            if (string.IsNullOrWhiteSpace(json))
            {
                _cache[normalizedKey] = null;
                return null;
            }

            var candidate = JsonSerializer.Deserialize(json, LyricSelectionJsonContext.Default.OnlineLyricCandidate);
            if (candidate is null || !candidate.IsValid)
            {
                _cache[normalizedKey] = null;
                return null;
            }

            _cache[normalizedKey] = candidate;
            return candidate;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取自定义歌词选择失败: {TrackKey}", normalizedKey);
            return null;
        }
    }

    public void Save(string? trackIdentityKey, OnlineLyricCandidate candidate)
    {
        if (string.IsNullOrWhiteSpace(trackIdentityKey) || !candidate.IsValid)
            return;

        var normalizedKey = trackIdentityKey.Trim();
        try
        {
            var json = JsonSerializer.Serialize(candidate, LyricSelectionJsonContext.Default.OnlineLyricCandidate);
            _kvStore.SaveValue(StoreScope, normalizedKey, json);
            _cache[normalizedKey] = candidate;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存自定义歌词选择失败: {TrackKey}", normalizedKey);
        }
    }

    public void Remove(string? trackIdentityKey)
    {
        if (string.IsNullOrWhiteSpace(trackIdentityKey))
            return;

        var normalizedKey = trackIdentityKey.Trim();
        try
        {
            _kvStore.DeleteValue(StoreScope, normalizedKey);
            _cache[normalizedKey] = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除自定义歌词选择失败: {TrackKey}", normalizedKey);
        }
    }
}
