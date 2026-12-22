using System.Collections.Generic;
using KaMusic.Core.Contracts;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.Models;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     将 Avalonia 的静态 <see cref="SettingsManager" /> 适配为纯核心偏好契约 <see cref="ICorePreferences" />。
/// </summary>
public sealed class SettingsCorePreferences : ICorePreferences
{
    public bool IsLocalDailyRecommendEnabled =>
        SettingsManager.Settings.CustomDailyRecommend is { Enabled: true, IsLocalMode: true };

    public JellyfinConnectionOptions? TryGetJellyfinServer(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            return null;

        return SettingsManager.Settings.JellyfinServers.TryGetValue(fingerprint, out var settings)
            ? new JellyfinConnectionOptions(settings.ServerUrl, settings.UserId, settings.ApiKey)
            : null;
    }

    public IReadOnlyList<LegacyLocalFolderEntry> GetLegacyLocalFolders()
    {
        var folders = SettingsManager.Settings.LocalMusicFolders;
        if (folders is not { Count: > 0 })
            return [];

        var entries = new List<LegacyLocalFolderEntry>(folders.Count);
        foreach (var folder in folders)
        {
            var meta = SettingsManager.Settings.LocalPlaylistMetas.GetValueOrDefault(folder);
            entries.Add(new LegacyLocalFolderEntry(
                folder,
                meta?.Name,
                meta?.CoverPath,
                meta?.SongCoverPaths));
        }

        return entries;
    }

    public void RemoveLegacyLocalFolder(string folderPath)
    {
        SettingsManager.Settings.LocalMusicFolders.Remove(folderPath);
        SettingsManager.Settings.LocalPlaylistMetas.Remove(folderPath);
    }

    public void Save() => SettingsManager.Save();
}
