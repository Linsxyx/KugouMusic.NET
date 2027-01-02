using System.Globalization;
using Avalonia;
using Avalonia.Controls.Notifications;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;
using SimpleAudio;
using Vela.Avalonia;
using Vela.Avalonia.Tokens;
using KaMusic.Core.Playback;

namespace KaMusic.Mobile.ViewModels;

public sealed record AccentOption(VelaAccent Accent, string Name)
{
    public IBrush Swatch { get; } = new SolidColorBrush(VelaAccentPalettes.Get(Accent, false).Accent);
}

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed partial class MobileSettingsViewModel : PageViewModelBase
{
    private const string AppearanceScope = "KaMusic.Mobile";
    private readonly PlaybackSettingsService _playback;
    private readonly MobileAppUpdateService _updates;
    private readonly IKugouToastManager _toasts;
    private readonly IKugouDialogManager _dialogs;
    private readonly IMobilePlatformServices _platform;
    private readonly DualTrackAudioPlayer _audio;
    private readonly EqSettingsViewModel _equalizer;
    private readonly MobileNavigationService _navigation;
    private readonly MobileCustomDailySettingsViewModel _customDaily;
    private readonly MobileMultiPlatformDailyViewModel _multiPlatformDaily;
    private readonly DispatcherTimer _effectsSave = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly SemaphoreSlim _cacheGate = new(1, 1);
    private string _previousPreset = "自定义";

    public MobileSettingsViewModel(PlaybackSettingsService playback, MobileAppUpdateService updates,
        IKugouToastManager toasts, IKugouDialogManager dialogs, IMobilePlatformServices platform,
        IPlaybackCoordinator coordinator, EqSettingsViewModel equalizer, PlayerViewModel player,
        MobileNavigationService navigation, MobileCustomDailySettingsViewModel customDaily,
        MobileMultiPlatformDailyViewModel multiPlatformDaily)
    {
        _playback = playback;
        _updates = updates;
        _toasts = toasts;
        _dialogs = dialogs;
        _platform = platform;
        _audio = coordinator.Player;
        _equalizer = equalizer;
        _navigation = navigation;
        _customDaily = customDaily;
        _multiPlatformDaily = multiPlatformDaily;
        _customDaily.SettingsSaved += RefreshCustomDailyEntry;
        _multiPlatformDaily.SettingsSaved += RefreshCustomDailyEntry;
        Player = player;
        Player.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(PlayerViewModel.GlobalLyricOffsetMs) or nameof(PlayerViewModel.GlobalLyricOffsetDisplay))
            {
                OnPropertyChanged(nameof(GlobalLyricOffsetDisplay));
                OnPropertyChanged(nameof(HasGlobalLyricOffset));
            }
        };
        _updates.PropertyChanged += (_, change) => OnPropertyChanged(change);
        _platform.FloatingLyricsStateChanged += OnPlatformFloatingLyricsStateChanged;
        _effectsSave.Tick += (_, _) => FlushEffects();
        _equalizer.PresetChanged += () => OnPropertyChanged(nameof(EqualizerEnabled));
        var stored = ThemeSettingsStore.GetString(AppearanceScope, "Accent", nameof(VelaAccent.Violet));
        _selectedAccent = AccentOptions.FirstOrDefault(option => option.Accent.ToString() == stored) ?? AccentOptions[0];
        ApplyAccent();
        if (Surround)
            ApplySpatialEffects();
    }

    public override string DisplayName => "设置";
    public override string Icon => "";
    public PlayerViewModel Player { get; }
    public string VersionText => $"版本 {_platform.AppVersion}";

    private int _versionTapCount;
    private DateTimeOffset _lastVersionTapAt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLabUnlockHint))]
    public partial string LabUnlockHint { get; private set; } = string.Empty;

    public bool HasLabUnlockHint => !string.IsNullOrWhiteSpace(LabUnlockHint);
    public bool IsCustomDailyLabVisible => SettingsManager.Settings.CustomDailyRecommend?.LabUnlocked == true;

    public string MultiPlatformDailySummary => SettingsManager.Settings.CustomDailyRecommend is { IsLocalActive: true } cfg
        ? $"已开启 · {DailyRecommendSourceOption.Find(cfg.DefaultSource).DisplayName}"
        : "未开启";

    public string CustomDailySummary => SettingsManager.Settings.CustomDailyRecommend is { IsRemoteActive: true } cfg
        ? $"已开启 · {DailyRecommendSourceOption.Find(cfg.DefaultSource).DisplayName}"
        : "未开启";

    private void RefreshCustomDailyEntry()
    {
        OnPropertyChanged(nameof(MultiPlatformDailySummary));
        OnPropertyChanged(nameof(CustomDailySummary));
        OnPropertyChanged(nameof(IsCustomDailyLabVisible));
        if (!IsCustomDailyLabVisible)
            LabUnlockHint = string.Empty;
    }

    [RelayCommand]
    private void TapVersion()
    {
        if (IsCustomDailyLabVisible)
        {
            LabUnlockHint = "实验室入口已解锁，可在下方「实验室」进入配置。";
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastVersionTapAt > TimeSpan.FromSeconds(2.5))
        {
            _versionTapCount = 0;
            LabUnlockHint = string.Empty;
        }
        _lastVersionTapAt = now;
        const int requiredTaps = 5;
        if (++_versionTapCount < 3)
            return;
        if (_versionTapCount < requiredTaps)
        {
            LabUnlockHint = $"再点击 {requiredTaps - _versionTapCount} 次解锁实验室入口";
            return;
        }

        _versionTapCount = 0;
        var cfg = SettingsManager.Settings.CustomDailyRecommend ??= new();
        cfg.LabUnlocked = true;
        SettingsManager.Save();
        RefreshCustomDailyEntry();
        LabUnlockHint = "已解锁实验室入口，可在下方「实验室」配置自定义每日推荐。";
    }

    [RelayCommand]
    private void OpenMultiPlatformDailySettings()
    {
        _multiPlatformDaily.LoadFromSettings();
        _navigation.PushPage(_multiPlatformDaily);
    }

    [RelayCommand]
    private void OpenCustomDailySettings()
    {
        _customDaily.LoadFromSettings();
        _navigation.PushPage(_customDaily);
    }

    public string[] ThemeOptions { get; } = ["跟随系统", "浅色", "深色"];
    public AccentOption[] AccentOptions { get; } =
    [
        new(VelaAccent.Violet, "紫罗兰"), new(VelaAccent.Blue, "海蓝"),
        new(VelaAccent.Green, "薄荷绿"), new(VelaAccent.Amber, "琥珀"),
        new(VelaAccent.Orange, "橙色"), new(VelaAccent.Coral, "珊瑚红"),
        new(VelaAccent.Rose, "玫瑰粉"), new(VelaAccent.Neutral, "中性灰")
    ];
    public AudioChannelModeOption[] ChannelModes => AudioChannelModeOption.Options;

    [ObservableProperty]
    public partial int ThemeIndex { get; set; } = SettingsManager.Settings.AppTheme switch
    {
        AppSettings.ThemeLight => 1,
        AppSettings.ThemeDark => 2,
        _ => 0
    };

    private AccentOption _selectedAccent;
    public AccentOption SelectedAccent
    {
        get => _selectedAccent;
        set
        {
            if (value is null || !SetProperty(ref _selectedAccent, value))
                return;
            ApplyAccent();
            ThemeSettingsStore.Set(AppearanceScope, "Accent", value.Accent.ToString());
        }
    }

    private void ApplyAccent()
    {
        if (Application.Current?.Styles.OfType<VelaTheme>().FirstOrDefault() is { } theme)
            theme.Accent = SelectedAccent.Accent;
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (value is < 0 or > 2)
            return;
        SettingsManager.Settings.AppTheme = value switch
        {
            1 => AppSettings.ThemeLight,
            2 => AppSettings.ThemeDark,
            _ => AppSettings.ThemeDefault
        };
        SettingsManager.Save();
        if (Application.Current is { } app)
        {
            var previous = app.ActualThemeVariant;
            app.RequestedThemeVariant = value switch
            {
                1 => ThemeVariant.Light,
                2 => ThemeVariant.Dark,
                _ => ThemeVariant.Default
            };
            // MobileApp also listens for actual OS theme changes.
            if (previous == app.ActualThemeVariant || app is not MobileApp)
                _platform.SyncSystemBars(app.ActualThemeVariant == ThemeVariant.Dark);
        }
    }

    [ObservableProperty] public partial bool NormalizeVolume { get; set; } = SettingsManager.Settings.EnableVolumeNormalization;
    [ObservableProperty] public partial bool PauseOnOutputDeviceDisconnect { get; set; } = SettingsManager.Settings.PauseOnOutputDeviceDisconnect;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AudioEffectsSummary), nameof(AudioEffectsBadge))]
    public partial bool Surround { get; set; } = SettingsManager.Settings.EnableSurround;

    partial void OnNormalizeVolumeChanged(bool value) => _playback.SetVolumeNormalization(value);
    partial void OnPauseOnOutputDeviceDisconnectChanged(bool value) => Player.SetPauseOnOutputDeviceDisconnect(value);

    public string GlobalLyricOffsetDisplay => Player.GlobalLyricOffsetDisplay;
    public bool HasGlobalLyricOffset => Player.GlobalLyricOffsetMs != 0;

    [RelayCommand]
    private void DecreaseGlobalLyricOffset() => Player.SetGlobalLyricOffsetMs(Player.GlobalLyricOffsetMs - 200);

    [RelayCommand]
    private void IncreaseGlobalLyricOffset() => Player.SetGlobalLyricOffsetMs(Player.GlobalLyricOffsetMs + 200);

    [RelayCommand]
    private void ResetGlobalLyricOffset() => Player.SetGlobalLyricOffsetMs(0);

    private bool? _pendingFloatingLyricsToggle;

    public bool SupportsFloatingLyrics => _platform.SupportsFloatingLyrics;

    public bool FloatingLyricsEnabled
    {
        get => _pendingFloatingLyricsToggle ?? _platform.IsFloatingLyricsEnabled;
        set
        {
            if (value == FloatingLyricsEnabled)
                return;
            var actual = _platform.SetFloatingLyricsEnabled(value);
            if (actual != value)
            {
                // Expose the rejected toggle state briefly so Avalonia's TwoWay binding
                // observes the subsequent snap-back to the actual platform state.
                _pendingFloatingLyricsToggle = value;
                OnPropertyChanged();
                Dispatcher.UIThread.Post(() =>
                {
                    _pendingFloatingLyricsToggle = null;
                    RefreshFloatingLyricsProperties();
                });
            }
            else
            {
                _pendingFloatingLyricsToggle = null;
                RefreshFloatingLyricsProperties();
            }
        }
    }

    public bool FloatingLyricsLocked
    {
        get => _platform.IsFloatingLyricsLocked;
        set
        {
            if (value == _platform.IsFloatingLyricsLocked)
                return;
            _platform.SetFloatingLyricsLocked(value);
            RefreshFloatingLyricsProperties();
        }
    }

    public bool FloatingLyricsShowTranslation
    {
        get => _platform.IsFloatingLyricsTranslationVisible;
        set
        {
            if (value == _platform.IsFloatingLyricsTranslationVisible)
                return;
            _platform.SetFloatingLyricsTranslationVisible(value);
            RefreshFloatingLyricsProperties();
        }
    }

    public double FloatingLyricsFontSize => _platform.FloatingLyricsFontSizeSp;
    public string FloatingLyricsFontSizeText => $"{(int)Math.Round(FloatingLyricsFontSize)} sp";
    public bool CanDecreaseFloatingLyricsFontSize => FloatingLyricsFontSize > 14.5;
    public bool CanIncreaseFloatingLyricsFontSize => FloatingLyricsFontSize < 29.5;

    [RelayCommand]
    private void DecreaseFloatingLyricsFontSize()
    {
        _platform.SetFloatingLyricsFontSizeSp((float)Math.Max(14, FloatingLyricsFontSize - 2));
        RefreshFloatingLyricsProperties();
    }

    [RelayCommand]
    private void IncreaseFloatingLyricsFontSize()
    {
        _platform.SetFloatingLyricsFontSizeSp((float)Math.Min(30, FloatingLyricsFontSize + 2));
        RefreshFloatingLyricsProperties();
    }

    private void OnPlatformFloatingLyricsStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            RefreshFloatingLyricsProperties();
        else
            Dispatcher.UIThread.Post(RefreshFloatingLyricsProperties);
    }

    private void RefreshFloatingLyricsProperties()
    {
        OnPropertyChanged(nameof(FloatingLyricsEnabled));
        OnPropertyChanged(nameof(FloatingLyricsLocked));
        OnPropertyChanged(nameof(FloatingLyricsShowTranslation));
        OnPropertyChanged(nameof(FloatingLyricsFontSize));
        OnPropertyChanged(nameof(FloatingLyricsFontSizeText));
        OnPropertyChanged(nameof(CanDecreaseFloatingLyricsFontSize));
        OnPropertyChanged(nameof(CanIncreaseFloatingLyricsFontSize));
    }

    // The player restores the saved mode at startup. Read it back from the active deck
    // so the selector, profile and player never have a separate copy of the mode.
    public AudioChannelModeOption ChannelMode
    {
        get => AudioChannelModeOption.Find(_audio.ChannelMode);
        set
        {
            if (value.Mode == _audio.ChannelMode)
                return;
            _playback.SetChannelMode(value.Mode);
            OnPropertyChanged();
            OnPropertyChanged(nameof(AudioEffectsSummary));
            RefreshChannelRouting();
        }
    }

    public string AudioEffectsSummary => $"空间音效{(Surround ? "已开" : "已关")}\n{ChannelMode.Label}";

    public string ChannelModeSummary
    {
        get
        {
            var speakers = SimpleAudioPlayer.GetCurrentOutputDeviceSpeakerCount();
            var explanation = ChannelMode.Mode switch
            {
                AudioChannelMode.HeadphoneSpatial => "通过双耳 HRTF 为多声道歌曲营造 3D 方位感。",
                AudioChannelMode.ForceStereo => "将多声道歌曲混音为 2.0 立体声。",
                AudioChannelMode.Passthrough when speakers <= 2 => "直出可能丢失部分声道，耳机建议使用空间环绕。",
                AudioChannelMode.Passthrough => "保留原始多声道输出，最高支持 7.1。",
                _ => "根据设备支持的声道数自动调整多声道输出。"
            };
            var route = ChannelRouting is null ? "" : $"\n正在播放 · {ChannelRouting}";
            return $"{ChannelMode.Label} · 当前设备 {speakers} 声道\n{explanation}{route}";
        }
    }

    public string? ChannelRouting { get; private set; }

    public string? AudioEffectsBadge
    {
        get
        {
            var route = ChannelRouting ?? ChannelMode.Mode switch
            {
                AudioChannelMode.HeadphoneSpatial => "3D",
                AudioChannelMode.ForceStereo => "2.0",
                AudioChannelMode.Passthrough => "直出",
                _ => null
            };
            return Surround ? route is null ? "空间音效" : $"空间音效 · {route}" : route;
        }
    }

    internal void RefreshChannelRouting(bool changingTrack = false)
    {
        // CurrentPlayingSong changes before the previous stream is unloaded. Wait for the
        // new deck to start before reporting a route, including for uncached streams.
        ChannelRouting = !changingTrack && Player.CurrentPlayingSong is not null && _audio.SourceChannelCount > 2 &&
                         _audio.SourceChannelLayoutName.Length > 0 && _audio.OutputChannelLayoutName.Length > 0
            ? $"{_audio.SourceChannelLayoutName} → {_audio.OutputChannelLayoutName}" : null;
        OnPropertyChanged(nameof(ChannelRouting));
        OnPropertyChanged(nameof(ChannelModeSummary));
        OnPropertyChanged(nameof(AudioEffectsBadge));
    }

    // A flat preset bypasses the EQ without losing the user's ten custom gains.
    public bool EqualizerEnabled
    {
        get => _equalizer.SelectedPreset != "原声";
        set
        {
            if (value == EqualizerEnabled)
                return;
            if (!value)
                _previousPreset = _equalizer.SelectedPreset;
            _equalizer.SelectedPreset = value ? _previousPreset : "原声";
        }
    }

    // AppCore exposes the surround preset. The per-deck controls live on the shared coordinator.
    [ObservableProperty] public partial int ReverbAmount { get; set; } = ReadEffect(nameof(ReverbAmount), 34, 0, 100);
    [ObservableProperty] public partial int ReverbTimeMs { get; set; } = ReadEffect(nameof(ReverbTimeMs), 3000, 100, 3000);
    [ObservableProperty] public partial int StereoWidth { get; set; } = ReadEffect(nameof(StereoWidth), 22, 0, 100);

    partial void OnSurroundChanged(bool value)
    {
        _playback.SetSurround(value);
        if (value)
            ApplySpatialEffects();
    }

    partial void OnReverbAmountChanged(int value) => UpdateEffect(_audio.SetReverbAmount, value / 100f);
    partial void OnReverbTimeMsChanged(int value) => UpdateEffect(_audio.SetReverbTime, value);
    partial void OnStereoWidthChanged(int value) => UpdateEffect(_audio.SetStereoWidth, value / 100f);

    private void ApplySpatialEffects()
    {
        _audio.ApplyProcessingProfile(
            _audio.ProcessingProfile.WithSpatial(
                stereoWidth: StereoWidth / 100f,
                reverbAmount: ReverbAmount / 100f,
                reverbTimeMs: ReverbTimeMs));
    }

    private void UpdateEffect(Action<float> setter, float value)
    {
        if (Surround)
            setter(value);
        _effectsSave.Stop();
        _effectsSave.Start();
    }

    private static int ReadEffect(string key, int fallback, int min, int max)
    {
        try
        {
            return int.TryParse(AppSqliteStore.LoadValue("mobile-fx", key), CultureInfo.InvariantCulture, out var value)
                ? Math.Clamp(value, min, max) : fallback;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "读取音效设置失败 {Key}", key);
            return fallback;
        }
    }

    public void FlushEffects()
    {
        if (!_effectsSave.IsEnabled)
            return;
        _effectsSave.Stop();
        try
        {
            AppSqliteStore.SaveValue("mobile-fx", nameof(ReverbAmount), ReverbAmount.ToString(CultureInfo.InvariantCulture));
            AppSqliteStore.SaveValue("mobile-fx", nameof(ReverbTimeMs), ReverbTimeMs.ToString(CultureInfo.InvariantCulture));
            AppSqliteStore.SaveValue("mobile-fx", nameof(StereoWidth), StereoWidth.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "保存音效设置失败");
            Notify("音效设置未保存", NotificationType.Warning);
        }
    }

    [ObservableProperty] public partial string ImageCacheSize { get; private set; } = "计算中…";
    [ObservableProperty] public partial string AudioCacheSize { get; private set; } = "计算中…";

    [RelayCommand] private Task RefreshCacheSizesAsync() => UpdateCachesAsync(null);

    [RelayCommand]
    private async Task ClearImageCacheAsync()
    {
        var confirmed = await _dialogs.ConfirmDestructiveAsync(
            "清理图片缓存？",
            "将清理已缓存的封面与图片文件，后续浏览时会重新下载，不会影响歌单与本地音乐。",
            "清理缓存");
        if (!confirmed)
            return;

        await UpdateCachesAsync(CacheKind.Image);
    }

    [RelayCommand]
    private async Task ClearAudioCacheAsync()
    {
        var confirmed = await _dialogs.ConfirmDestructiveAsync(
            "清理音频缓存？",
            "将清理已缓存的在线试听音频，下次播放时需要重新缓冲，不会删除本地音乐文件。",
            "清理缓存");
        if (!confirmed)
            return;

        await UpdateCachesAsync(CacheKind.Audio);
    }

    private enum CacheKind { Image, Audio }

    private async Task UpdateCachesAsync(CacheKind? clear)
    {
        await _cacheGate.WaitAsync();
        try
        {
            var images = BoundedDiskCachedWebImageLoader.DefaultCacheDirectory;
            // AppStoragePaths configures SimpleAudio's root. Its analysis files are separate from streams.
            var streams = Path.Combine(AppStoragePaths.CacheDirectory, "simple-audio-cache", "remote-streams");
            var (imageBytes, audioBytes) = await Task.Run(() =>
            {
                if (clear == CacheKind.Image && Directory.Exists(images))
                {
                    foreach (var file in Directory.EnumerateFiles(images))
                        AppSqliteStore.DeleteFileIfExists(file);
                }
                if (clear == CacheKind.Audio)
                {
                    RemoteAudioCache.CleanupAll();
                    ContentStreamCache.Clear();
                }
                return (CacheBytes(images), CacheBytes(streams) + CacheBytes(ContentStreamCache.DirectoryPath));
            });
            ImageCacheSize = FormatBytes(imageBytes);
            AudioCacheSize = FormatBytes(audioBytes);
            if (clear is not null)
            {
                var label = clear == CacheKind.Image ? "图片缓存" : "音频缓存";
                var remaining = clear == CacheKind.Image ? imageBytes : audioBytes;
                if (remaining == 0)
                    Notify($"已清理{label}", NotificationType.Success);
                else
                    Notify($"{label}仍有 {FormatBytes(remaining)}，请稍后重试", NotificationType.Warning);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "读取或清理移动端缓存失败");
            ImageCacheSize = AudioCacheSize = "暂时无法读取";
            Notify("无法访问缓存，请稍后重试", NotificationType.Warning);
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    private static long CacheBytes(string path)
    {
        if (!Directory.Exists(path))
            return 0;
        long size = 0;
        foreach (var file in new DirectoryInfo(path).EnumerateFiles())
        {
            try { size += file.Length; }
            catch (FileNotFoundException) { /* The streaming cache can evict files during enumeration. */ }
        }
        return size;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MB",
        >= 1024 => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} B"
    };

    private void Notify(string title, NotificationType type) =>
        _toasts.CreateToast().OfType(type).WithTitle(title).Dismiss().After(TimeSpan.FromSeconds(3)).Queue();

    [ObservableProperty] public partial bool AutoCheckUpdate { get; set; } = SettingsManager.Settings.AutoCheckUpdate;

    partial void OnAutoCheckUpdateChanged(bool value)
    {
        SettingsManager.Settings.AutoCheckUpdate = value;
        SettingsManager.Save();
    }

    [ObservableProperty] public partial bool AutoPlayOnStartup { get; set; } = SettingsManager.Settings.AutoPlayOnStartup;

    partial void OnAutoPlayOnStartupChanged(bool value)
    {
        SettingsManager.Settings.AutoPlayOnStartup = value;
        SettingsManager.Save();
    }

    public string? UpdateMessage => _updates.UpdateMessage;
    public bool IsCheckingUpdate => _updates.IsCheckingUpdate;
    public bool IsDownloadingUpdate => _updates.IsDownloadingUpdate;
    public int DownloadProgress => _updates.DownloadProgress;
    public bool HasPendingInstallApk => _updates.HasPendingInstallApk;
    public bool CanOpenRelease => _updates.CanOpenRelease;

    internal Task<UpdateCheckResult?> TryCheckForUpdatesOnStartupAsync() =>
        !AutoCheckUpdate || _platform.SupportedAbis.Count == 0
            ? Task.FromResult<UpdateCheckResult?>(null)
            : CheckSilentlyAsync();

    private async Task<UpdateCheckResult?> CheckSilentlyAsync() =>
        await _updates.CheckForUpdatesSilentlyAsync();

    [RelayCommand] private Task CheckForUpdatesAsync() => _updates.CheckForUpdatesAsync(true);
    [RelayCommand] private Task ContinueInstallAsync() => _updates.ContinueInstallAsync();
    [RelayCommand] private Task OpenReleaseAsync() => _updates.OpenReleaseAsync();
}
