using System.Collections.Generic;
using KuGou.Net.Abstractions;
using KugouAvaloniaPlayer.Services.DesktopLyric;
using SimpleAudio;
using KaMusic.Core.Library;
using KaMusic.Core.Recommendations;

namespace KugouAvaloniaPlayer.Models;

// 多声道输出适配模式下拉选项。
public sealed record AudioChannelModeOption(AudioChannelMode Mode, string Label)
{
    public static AudioChannelModeOption[] Options { get; } =
    [
        new(AudioChannelMode.Auto, "自动适配设备"),
        new(AudioChannelMode.HeadphoneSpatial, "耳机空间环绕 (3D)"),
        new(AudioChannelMode.ForceStereo, "强制立体声 (2.0)"),
        new(AudioChannelMode.Passthrough, "多声道直出")
    ];

    public static AudioChannelModeOption Find(AudioChannelMode mode)
    {
        foreach (var option in Options)
        {
            if (option.Mode == mode)
                return option;
        }

        return Options[0];
    }
}

// These values are persisted numerically in existing desktop settings.
public enum PlaybackBarMaterial
{
    Solid = 0,
    Frosted = 1,
    LiquidGlass = 2,
    GlassCard = 3
}

public enum PlayMode
{
    Normal,
    RepeatOne,
    Shuffle
}

public enum PlaylistSongSortMode
{
    Default,
    Artist,
    Album
}

public enum LocalLibraryAlbumViewMode
{
    Grid = 0,
    List = 1,
    AlbumWithTracks = 2
}

public enum CloseBehavior
{
    Exit,
    MinimizeToTray
}

public enum GlobalShortcutAction
{
    PlayPause,
    PreviousTrack,
    NextTrack,
    ShowMainWindow,
    ToggleDesktopLyric,
    VolumeUp,
    VolumeDown
}

public enum LyricAlignmentOption
{
    Center,
    Left,
    Right
}

public enum DesktopLyricLayoutMode
{
    Horizontal,
    Vertical
}

public enum NowPlayingLyricDisplayMode
{
    LyricsWithTranslation,
    LyricsOnly,
    LyricsWithRomanization
}

public enum NowPlayingBackgroundSource
{
    Cover,
    CustomImage
}

public enum CustomBackgroundSurfaceStyle
{
    Clear,
    Mist,
    Frosted
}

public enum FoliaVisualizerBackgroundMode
{
    LatentMaterial,
    BlurredCover
}

public enum SavedMainWindowState
{
    Normal,
    Maximized
}

public class MainWindowStateSettings
{
    public bool HasValue { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public SavedMainWindowState State { get; set; } = SavedMainWindowState.Normal;
}

public class DesktopLyricWindowPositionSettings
{
    public bool HasValue { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
}

public class GlobalShortcutSettings
{
    public bool EnableGlobalShortcuts { get; set; } = true;
    public string? PlayPause { get; set; } = "Ctrl+Alt+Space";
    public string? PreviousTrack { get; set; } = "Ctrl+Alt+Left";
    public string? NextTrack { get; set; } = "Ctrl+Alt+Right";
    public string? ShowMainWindow { get; set; } = "Ctrl+Alt+Up";
    public string? ToggleDesktopLyric { get; set; } = "Ctrl+Alt+L";
    public string? VolumeUp { get; set; } = "Ctrl+Alt+Shift+Up";
    public string? VolumeDown { get; set; } = "Ctrl+Alt+Shift+Down";

    public GlobalShortcutSettings Clone()
    {
        return new GlobalShortcutSettings
        {
            EnableGlobalShortcuts = EnableGlobalShortcuts,
            PlayPause = PlayPause,
            PreviousTrack = PreviousTrack,
            NextTrack = NextTrack,
            ShowMainWindow = ShowMainWindow,
            ToggleDesktopLyric = ToggleDesktopLyric,
            VolumeUp = VolumeUp,
            VolumeDown = VolumeDown
        };
    }

    public string? GetShortcut(GlobalShortcutAction action)
    {
        return action switch
        {
            GlobalShortcutAction.PlayPause => PlayPause,
            GlobalShortcutAction.PreviousTrack => PreviousTrack,
            GlobalShortcutAction.NextTrack => NextTrack,
            GlobalShortcutAction.ShowMainWindow => ShowMainWindow,
            GlobalShortcutAction.ToggleDesktopLyric => ToggleDesktopLyric,
            GlobalShortcutAction.VolumeUp => VolumeUp,
            GlobalShortcutAction.VolumeDown => VolumeDown,
            _ => null
        };
    }

    public void SetShortcut(GlobalShortcutAction action, string? shortcut)
    {
        switch (action)
        {
            case GlobalShortcutAction.PlayPause:
                PlayPause = shortcut;
                break;
            case GlobalShortcutAction.PreviousTrack:
                PreviousTrack = shortcut;
                break;
            case GlobalShortcutAction.NextTrack:
                NextTrack = shortcut;
                break;
            case GlobalShortcutAction.ShowMainWindow:
                ShowMainWindow = shortcut;
                break;
            case GlobalShortcutAction.ToggleDesktopLyric:
                ToggleDesktopLyric = shortcut;
                break;
            case GlobalShortcutAction.VolumeUp:
                VolumeUp = shortcut;
                break;
            case GlobalShortcutAction.VolumeDown:
                VolumeDown = shortcut;
                break;
        }
    }
}

public class AppSettings
{
    public const int CustomEqBandCount = 10;
    public const int SystemDefaultAudioOutputDeviceId = -1;

    public const string ThemeDefault = "Default";
    public const string ThemeDark = "Dark";
    public const string ThemeLight = "Light";
    public const string DefaultAppAccent = "Blue";

    public CloseBehavior CloseBehavior { get; set; } = CloseBehavior.MinimizeToTray;
    public string AppTheme { get; set; } = ThemeDefault;
    public string AppAccent { get; set; } = DefaultAppAccent;
    public string GlobalFontFamily { get; set; } = string.Empty;
    /// <summary>主界面缩放，0 表示按屏幕自动。</summary>
    public double UiScale { get; set; }
    public string MusicQuality { get; set; } = AudioQuality.Default;
    public PlayMode PlaybackMode { get; set; } = PlayMode.Normal;
    public PlaylistSongSortMode UserPlaylistSongSortMode { get; set; } = PlaylistSongSortMode.Default;
    public PlaylistSongSortMode LocalPlaylistSongSortMode { get; set; } = PlaylistSongSortMode.Default;
    public bool LocalLibraryEnableFolderWatcher { get; set; }
    public LocalFolderBrowseMode LocalLibraryFolderBrowseMode { get; set; } = LocalFolderBrowseMode.Tree;
    public LocalLibraryAlbumViewMode LocalLibraryAlbumViewMode { get; set; } = LocalLibraryAlbumViewMode.Grid;
    public LocalTrackSortField LocalLibrarySongSortField { get; set; } = LocalTrackSortField.Title;
    public bool LocalLibrarySongSortDescending { get; set; }
    public List<string> LocalMusicFolders { get; set; } = new();
    public Dictionary<string, LocalPlaylistMeta> LocalPlaylistMetas { get; set; } = new();
    public Dictionary<string, JellyfinServerSettings> JellyfinServers { get; set; } = new();
    public string? LastJellyfinServerFingerprint { get; set; }
    public CustomDailyRecommendSettings CustomDailyRecommend { get; set; } = new();
    public bool AutoCheckUpdate { get; set; } = true;
    public bool AutoPlayOnStartup { get; set; }
    public bool LinuxUseFullWindowDecorations { get; set; }
    public bool UseCustomBackgroundImage { get; set; }
    public string? CustomBackgroundImagePath { get; set; }
    public double CustomBackgroundImageOpacity { get; set; } = 0.55;
    public double CustomBackgroundImageBlurRadius { get; set; } = 0;
    public CustomBackgroundSurfaceStyle CustomBackgroundSurfaceStyle { get; set; } = CustomBackgroundSurfaceStyle.Clear;
    public PlaybackBarMaterial BottomPlaybackBarMaterial { get; set; } = PlaybackBarMaterial.LiquidGlass;

    public string EQPreset { get; set; } = "原声";

    public bool EnableSurround { get; set; }

    public bool EnableVolumeNormalization { get; set; }

    public bool PauseOnOutputDeviceDisconnect { get; set; } = true;

    public bool EnableLocalIpcControl { get; set; } = true;

    public bool EnableSeamlessTransition { get; set; } = true;

    public bool PreserveOutro { get; set; }

    public bool EnableNowPlayingVisualizer { get; set; }

    public bool UseLightweightNowPlayingLyricScroll { get; set; }

    public bool EnableTaskbarLyrics { get; set; }

    public bool TaskbarLyricsShowTranslation { get; set; } = true;

    public LyricAlignmentOption TaskbarLyricsAlignment { get; set; } = LyricAlignmentOption.Left;

    public int TaskbarLyricsHorizontalOffset { get; set; }

    public string TaskbarLyricsFontFamily { get; set; } = "Microsoft YaHei UI";

    public int TaskbarLyricsFontSize { get; set; } = 17;

    public string TaskbarLyricsUnplayedColor { get; set; } = "#FF2E2E2E";

    public string TaskbarLyricsPlayedColor { get; set; } = "#FF268EEB";

    public int AudioOutputDeviceId { get; set; } = SystemDefaultAudioOutputDeviceId;

    public bool EnableAsioOutput { get; set; }

    public string? AsioOutputDeviceKey { get; set; }

    public AudioChannelMode AudioChannelMode { get; set; } = AudioChannelMode.Auto;

    public float MusicVolume { get; set; } = 0.8f;

    public float PlaybackSpeed { get; set; } = 1.0f;

    public float[] CustomEqGains { get; set; } = new float[CustomEqBandCount];

    public bool DesktopLyricUseCustomMainColor { get; set; }
    public string DesktopLyricCustomMainColor { get; set; } = "#FFFFFFFF";
    public bool DesktopLyricUseCustomTranslationColor { get; set; }
    public string DesktopLyricCustomTranslationColor { get; set; } = "#CCFFFFFF";
    public bool DesktopLyricUseCustomFont { get; set; }
    public string DesktopLyricCustomFontFamily { get; set; } = string.Empty;
    public DesktopLyricLayoutMode DesktopLyricLayoutMode { get; set; } = DesktopLyricLayoutMode.Horizontal;
    public LyricAlignmentOption DesktopLyricAlignment { get; set; } = LyricAlignmentOption.Center;
    public bool HasDesktopLyricAlignmentPreference { get; set; }
    public double DesktopLyricFontSize { get; set; } = 30;
    public bool DesktopLyricShowTranslation { get; set; } = true;
    public bool DesktopLyricDoubleLineEnabled { get; set; }
    public bool DesktopLyricControlsBelow { get; set; }
    public bool DesktopLyricLocked { get; set; }
    public bool EnableNativeDesktopLyrics { get; set; }
    public bool WaylandDesktopLyricOverFullscreen { get; set; }
    public WaylandLyricPlacement WaylandDesktopLyricPosition { get; set; } = new();
    public WaylandLyricPlacement WaylandVerticalDesktopLyricPosition { get; set; } = new();
    public bool OpenDesktopLyricOnStartup { get; set; }
    public DesktopLyricWindowPositionSettings DesktopLyricWindowPosition { get; set; } = new();
    public DesktopLyricWindowPositionSettings VerticalDesktopLyricWindowPosition { get; set; } = new();

    public bool PlayPageLyricUseCustomMainColor { get; set; }
    public string PlayPageLyricCustomMainColor { get; set; } = "#FFFFFFFF";
    public bool PlayPageLyricUseCustomTranslationColor { get; set; }
    public string PlayPageLyricCustomTranslationColor { get; set; } = "#CCFFFFFF";
    public bool PlayPageLyricUseCustomFont { get; set; }
    public string PlayPageLyricCustomFontFamily { get; set; } = string.Empty;
    public LyricAlignmentOption PlayPageLyricAlignment { get; set; } = LyricAlignmentOption.Left;
    public double PlayPageLyricFontSize { get; set; } = 33;

    public NowPlayingLyricDisplayMode PlayPageLyricDisplayMode { get; set; } =
        NowPlayingLyricDisplayMode.LyricsWithTranslation;

    public NowPlayingThemePreset NowPlayingThemePreset { get; set; } =
        NowPlayingThemePreset.Standard;

    public bool NowPlayingImmersiveMode { get; set; }

    public FoliaVisualizerBackgroundMode FoliaVisualizerBackgroundMode { get; set; } =
        FoliaVisualizerBackgroundMode.LatentMaterial;

    public FumeThemeSettings FumeTheme { get; set; } = new();

    /// <summary>各原生播放主题的声明式专属配置键值表（按主题 ID 分组，AOT 序列化安全）。</summary>
    public Dictionary<string, Dictionary<string, string>> ThemeOptions { get; set; } = new();

    public MouseParallaxSettings PendoloMouseParallax { get; set; } = new() { MaxTilt = 16, OriginX = 0.3 };

    public MouseParallaxSettings FumeMouseParallax { get; set; } = new();

    public double NowPlayingBackgroundBlurRadius { get; set; } = 40;
    public NowPlayingBackgroundSource NowPlayingBackgroundSource { get; set; } =
        NowPlayingBackgroundSource.Cover;

    public MainWindowStateSettings MainWindowState { get; set; } = new();

    public GlobalShortcutSettings GlobalShortcuts { get; set; } = new();
}

public class LocalPlaylistMeta
{
    public string? Name { get; set; }
    public string? CoverPath { get; set; }
    public Dictionary<string, string> SongCoverPaths { get; set; } = new();
}

public class CustomDailyRecommendSettings
{
    public const string ModeRemote = "remote";
    public const string ModeLocal = "local";

    public bool LabUnlocked { get; set; }
    public bool Enabled { get; set; }
    public string Mode { get; set; } = ModeRemote;
    public string Url { get; set; } = string.Empty;
    public string BearerToken { get; set; } = string.Empty;
    public string DefaultSource { get; set; } = "all";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLocalMode => string.Equals(Mode, ModeLocal, System.StringComparison.OrdinalIgnoreCase);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLocalActive => Enabled && IsLocalMode;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRemoteActive => Enabled && !IsLocalMode;

    public static string NormalizeMode(string? mode) =>
        string.Equals(mode?.Trim(), ModeLocal, System.StringComparison.OrdinalIgnoreCase)
            ? ModeLocal
            : ModeRemote;
}

public sealed record DailyRecommendSourceOption(string Key, string DisplayName, string ShortDisplayName)
{
    public static readonly DailyRecommendSourceOption[] All =
    [
        new("all", "全部聚合", "全部"),
        new("netease", "网易云", "网易云"),
        new("qqmusic", "QQ 音乐", "QQ 音乐"),
        new("ytmusic", "YTMusic", "YT Music"),
        new("kugou", "酷狗原生", "酷狗")
    ];

    public static DailyRecommendSourceOption Find(string? key)
    {
        var normalized = CustomDailyRecommendClient.NormalizeSource(key);
        foreach (var option in All)
        {
            if (option.Key == normalized)
                return option;
        }

        return All[0];
    }
}

public class JellyfinServerSettings
{
    public string ServerUrl { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
}
