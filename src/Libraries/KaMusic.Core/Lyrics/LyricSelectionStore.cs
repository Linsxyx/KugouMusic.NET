using System.Text.Json;
using KaMusic.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Lyrics;

/// <summary>
///     单曲自定义歌词版本选择持久化存储（基于 SQLite KV 表按歌曲身份键保存）。
/// </summary>
public sealed class LyricSelectionStore(
    SqliteKvStore? kvStore = null,
    ILogger<LyricSelectionStore>? logger = null)
{
    private const string StoreScope = "lyric_selection";

    private readonly SqliteKvStore _kvStore = kvStore ?? SqliteKvStore.Default;
    private readonly ILogger<LyricSelectionStore> _logger = logger ?? NullLogger<LyricSelectionStore>.Instance;

    public static LyricSelectionStore Default { get; } = new(SqliteKvStore.Default);

    public OnlineLyricCandidate? Load(string? trackIdentityKey)
    {
        if (string.IsNullOrWhiteSpace(trackIdentityKey))
            return null;

        try
        {
            var json = _kvStore.LoadValue(StoreScope, trackIdentityKey.Trim());
            if (string.IsNullOrWhiteSpace(json))
                return null;

            var candidate = JsonSerializer.Deserialize(json, LyricSelectionJsonContext.Default.OnlineLyricCandidate);
            if (candidate is null ||
                string.IsNullOrWhiteSpace(candidate.Id) ||
                string.IsNullOrWhiteSpace(candidate.AccessKey))
            {
                return null;
            }

            return candidate;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取自定义歌词选择失败: {TrackKey}", trackIdentityKey);
            return null;
        }
    }

    public void Save(string? trackIdentityKey, OnlineLyricCandidate candidate)
    {
        if (string.IsNullOrWhiteSpace(trackIdentityKey) ||
            string.IsNullOrWhiteSpace(candidate.Id) ||
            string.IsNullOrWhiteSpace(candidate.AccessKey))
        {
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(candidate, LyricSelectionJsonContext.Default.OnlineLyricCandidate);
            _kvStore.SaveValue(StoreScope, trackIdentityKey.Trim(), json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存自定义歌词选择失败: {TrackKey}", trackIdentityKey);
        }
    }

    public void Remove(string? trackIdentityKey)
    {
        if (string.IsNullOrWhiteSpace(trackIdentityKey))
            return;

        try
        {
            _kvStore.DeleteValue(StoreScope, trackIdentityKey.Trim());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除自定义歌词选择失败: {TrackKey}", trackIdentityKey);
        }
    }
}
