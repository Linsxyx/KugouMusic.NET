using KaMusic.Core.Library;

namespace KaMusic.Core.Contracts;

/// <summary>
///     旧版基于 JSON 的本地文件夹导入元数据（供一次性向 SQLite 迁移使用）。
/// </summary>
public sealed record LegacyLocalFolderEntry(
    string FolderPath,
    string? DisplayName,
    string? CoverPath,
    IReadOnlyDictionary<string, string>? SongCoverPaths = null);

/// <summary>
///     纯核心层所需的最小宿主偏好契约，替代对 Avalonia 静态 SettingsManager 的直接耦合。
/// </summary>
public interface ICorePreferences
{
    bool IsLocalDailyRecommendEnabled { get; }

    JellyfinConnectionOptions? TryGetJellyfinServer(string fingerprint);

    IReadOnlyList<LegacyLocalFolderEntry> GetLegacyLocalFolders();

    void RemoveLegacyLocalFolder(string folderPath);

    void Save();
}

/// <summary>
///     默认空偏好实现（供 CLI、独立工具与隔离并发单测开箱使用）。
/// </summary>
public sealed class NullCorePreferences : ICorePreferences
{
    public static NullCorePreferences Instance { get; } = new();

    private NullCorePreferences()
    {
    }

    public bool IsLocalDailyRecommendEnabled => false;

    public JellyfinConnectionOptions? TryGetJellyfinServer(string fingerprint) => null;

    public IReadOnlyList<LegacyLocalFolderEntry> GetLegacyLocalFolders() => [];

    public void RemoveLegacyLocalFolder(string folderPath)
    {
    }

    public void Save()
    {
    }
}
