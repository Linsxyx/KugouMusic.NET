using System;
using System.Collections.Generic;
using System.Globalization;
using KugouAvaloniaPlayer.Services;

// 播放主题专属设置的通用存取层：统一读写 AppSettings.ThemeOptions 并广播实时变更事件，新增主题不再需要修改 AppSettings

namespace KugouAvaloniaPlayer.Models;

public static class ThemeSettingsStore
{
    public static event Action<string, string>? OptionChanged;

    public static string GetString(string themeId, string key, string defaultValue)
    {
        var map = SettingsManager.Settings.ThemeOptions;
        if (map is not null &&
            map.TryGetValue(themeId, out var themeMap) &&
            themeMap is not null &&
            themeMap.TryGetValue(key, out var raw) &&
            raw is not null)
        {
            return raw;
        }
        return defaultValue;
    }

    public static int GetInt(string themeId, string key, int defaultValue, int min = int.MinValue, int max = int.MaxValue)
    {
        var raw = GetString(themeId, key, string.Empty);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : defaultValue;
    }

    public static double GetDouble(string themeId, string key, double defaultValue, double min = double.NegativeInfinity, double max = double.PositiveInfinity)
    {
        var raw = GetString(themeId, key, string.Empty);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? Math.Clamp(parsed, min, max)
            : defaultValue;
    }

    public static bool GetBool(string themeId, string key, bool defaultValue)
    {
        var raw = GetString(themeId, key, string.Empty);
        return bool.TryParse(raw, out var parsed) ? parsed : defaultValue;
    }

    public static void Set(string themeId, string key, string value)
    {
        var map = SettingsManager.Settings.ThemeOptions ??= new Dictionary<string, Dictionary<string, string>>();
        if (!map.TryGetValue(themeId, out var themeMap) || themeMap is null)
        {
            themeMap = new Dictionary<string, string>();
            map[themeId] = themeMap;
        }

        if (themeMap.TryGetValue(key, out var existing) && string.Equals(existing, value, StringComparison.Ordinal))
            return;

        themeMap[key] = value;
        SettingsManager.Save();
        OptionChanged?.Invoke(themeId, key);
    }

    public static void SetInt(string themeId, string key, int value) =>
        Set(themeId, key, value.ToString(CultureInfo.InvariantCulture));

    public static void SetDouble(string themeId, string key, double value) =>
        Set(themeId, key, value.ToString("0.###", CultureInfo.InvariantCulture));

    public static void SetBool(string themeId, string key, bool value) =>
        Set(themeId, key, value ? bool.TrueString : bool.FalseString);
}
