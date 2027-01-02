using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using KaMusic.Cli.Models;
using KaMusic.Cli.Tui;
using KuGou.Net.Clients;
using SimpleAudio;
using KaMusic.Core.Recommendations;

namespace KaMusic.Cli.Services;

internal sealed class TerminalSettingsStore
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "kugou",
        "KgTestTerminalSettings.json");

    private static readonly TerminalSettingsJsonContext JsonContext = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    });

    private readonly string _settingsPath;

    public TerminalSettingsStore(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? SettingsPath;
    }

    public TerminalAppSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new TerminalAppSettings();
            }

            var json = File.ReadAllText(_settingsPath);
            var settings = JsonSerializer.Deserialize(json, JsonContext.TerminalAppSettings) ?? new TerminalAppSettings();
            if (settings.CustomEqGains.Length != 10)
            {
                settings.CustomEqGains = new float[10];
            }

            settings.EqPreset = TerminalEqualizerPresets.NormalizeName(settings.EqPreset);
            settings.PlaybackSpeed = Math.Clamp(
                float.IsFinite(settings.PlaybackSpeed) ? settings.PlaybackSpeed : 1.0f,
                AudioProcessingProfile.MinPlaybackSpeed,
                AudioProcessingProfile.MaxPlaybackSpeed);
            settings.Volume = Math.Clamp(settings.Volume, 0f, 1f);
            if (!Enum.IsDefined(settings.AudioChannelMode))
            {
                settings.AudioChannelMode = AudioChannelMode.Auto;
            }

            if (!Enum.IsDefined(settings.ThemePreset))
            {
                settings.ThemePreset = TerminalThemePreset.Default;
            }

            if (settings.RepeatOne && settings.Shuffle)
            {
                settings.Shuffle = false;
            }

            settings.CustomDailyRecommendUrl = settings.CustomDailyRecommendUrl?.Trim() ?? string.Empty;
            settings.CustomDailyRecommendToken = settings.CustomDailyRecommendToken?.Trim() ?? string.Empty;
            settings.CustomDailyRecommendSource = CustomDailyRecommendClient.NormalizeSource(settings.CustomDailyRecommendSource);

            return settings;
        }
        catch
        {
            return new TerminalAppSettings();
        }
    }

    public void Save(TerminalAppSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(settings, JsonContext.TerminalAppSettings);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Terminal settings are non-critical.
        }
    }
}

[JsonSerializable(typeof(AudioChannelMode))]
[JsonSerializable(typeof(TerminalThemePreset))]
[JsonSerializable(typeof(TerminalAppSettings))]
internal partial class TerminalSettingsJsonContext : JsonSerializerContext
{
}
