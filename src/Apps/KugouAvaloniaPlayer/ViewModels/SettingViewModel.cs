using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using ZLinq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Behaviors;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.GlobalShortcutService;
using SimpleAudio;
using KaMusic.Core.Recommendations;
using KaMusic.Core.History;
using Vela.Avalonia.Tokens;

namespace KugouAvaloniaPlayer.ViewModels;

public sealed partial class DesktopAccentOption : ObservableObject
{
    public DesktopAccentOption(VelaAccent accent, string name)
    {
        Accent = accent;
        Name = name;
        Swatch = new SolidColorBrush(VelaAccentPalettes.Get(accent, isDark: false).Accent);
    }

    public VelaAccent Accent { get; }
    public string Name { get; }
    public IBrush Swatch { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public partial class SettingViewModel : PageViewModelBase
{
    private const string SettingsSectionGeneral = "general";
    private const string SettingsSectionPlayback = "playback";
    private const string SettingsSectionShortcuts = "shortcuts";
    private const string SettingsSectionLyrics = "lyrics";
    private const string SettingsSectionUpdate = "about";
    private const string SettingsSectionAccount = "account";
    private const string RepositoryUrl = "https://github.com/Linsxyx/KugouMusic.NET";
    private const string ReleasesUrl = $"{RepositoryUrl}/releases";
    private const string LyricScopeDesktop = "桌面歌词";
    private const string LyricScopePlayPage = "播放页面歌词";
    private const string LyricTargetMain = "歌词";
    private const string LyricTargetTranslation = "歌词翻译";
    private const string LyricAlignmentCenter = "居中";
    private const string LyricAlignmentLeft = "居左";
    private const string LyricAlignmentRight = "居右";
    private const string DesktopLyricLayoutHorizontal = "横向";
    private const string DesktopLyricLayoutVertical = "竖向";
    private const string LyricColorModeDefault = "默认";
    private const string LyricColorModeCustom = "自定义";
    private const string DefaultTaskbarFontFamily = "Microsoft YaHei UI";
    private const string DefaultTaskbarUnplayedColor = "#FF2E2E2E";
    private const string DefaultTaskbarPlayedColor = "#FF268EEB";
    private static readonly Color DefaultTranslationLyricColor = Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF);
    private static readonly Color DefaultTaskbarUnplayedColorValue = Color.Parse(DefaultTaskbarUnplayedColor);
    private static readonly Color DefaultTaskbarPlayedColorValue = Color.Parse(DefaultTaskbarPlayedColor);
    private static readonly PlaybackBarMaterial[] BottomPlaybackBarMaterialOrder =
    [
        PlaybackBarMaterial.LiquidGlass,
        PlaybackBarMaterial.GlassCard,
        PlaybackBarMaterial.Frosted,
        PlaybackBarMaterial.Solid
    ];

    private readonly PlaybackSettingsService _playbackSettings;
    private readonly INavigationService _navigation;
    private readonly LoginClient _authClient;
    private readonly IKugouDialogManager _dialogManager;
    private readonly EqSettingsViewModel _eqSettingsViewModel;
    private readonly IGlobalShortcutService _globalShortcutService;
    private readonly IFolderPickerService _folderPickerService;
    private readonly IGitHubReleaseService _releaseService;
    private readonly KgSessionManager _sessionManager;
    private readonly IDesktopMainWindowService _mainWindowService;
    private readonly IDesktopLyricWindowService _desktopLyricWindowService;
    private readonly IMessenger _messenger;
    private readonly ITaskbarLyricsService _taskbarLyricsService;
    private readonly IAsioOutputService _asioOutputService;
    private readonly IUiPreferencesState _uiPreferencesState;
    private readonly DesktopPlaybackIpcController? _ipcController;
    private readonly UserClient _userClient;
    private readonly CloudListeningSyncService _cloudListeningSyncService;
    private readonly CustomDailyRecommendClient _customDailyRecommendClient;
    private readonly IKugouToastManager _toastManager;
    public LocalDailyBindingController LocalDailyBinding { get; }

    private bool _isApplyingSettingsSnapshot;
    private bool _isUpdatingDailyModeToggle;
    private int _lastAppliedOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
    private DispatcherTimer? _colorSettingsSaveTimer;

    [ObservableProperty] public partial bool AutoCheckUpdate { get; set; }

    [ObservableProperty] public partial bool AutoPlayOnStartup { get; set; }

    [ObservableProperty] public partial string SelectedAppFontFamily { get; set; } = AppFontService.SystemDefaultOption;

    [ObservableProperty] public partial bool LinuxUseFullWindowDecorations { get; set; }

    [ObservableProperty] public partial UiScaleOption SelectedUiScaleOption { get; set; } = UiScale.Options[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CustomBackgroundImageStatus))]
    public partial bool UseCustomBackgroundImage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CustomBackgroundImageStatus))]
    public partial string? CustomBackgroundImagePath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CustomBackgroundImageOpacityDisplay))]
    public partial double CustomBackgroundImageOpacity { get; set; } = 0.55;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CustomBackgroundImageBlurRadiusDisplay))]
    public partial double CustomBackgroundImageBlurRadius { get; set; } = 0;

    [ObservableProperty]
    public partial int CustomBackgroundSurfaceStyleIndex { get; set; } = (int)CustomBackgroundSurfaceStyle.Clear;

    [ObservableProperty]
    public partial int BottomPlaybackBarMaterialIndex { get; set; }

    [ObservableProperty]
    public partial DesktopAccentOption SelectedAppAccent { get; set; } = null!;

    [ObservableProperty] public partial Color DesktopLyricColor { get; set; } = Colors.White;
    [ObservableProperty] public partial string DesktopSelectedLyricColorMode { get; set; } = LyricColorModeDefault;
    [ObservableProperty] public partial string DesktopSelectedLyricColorTarget { get; set; } = LyricTargetMain;
    [ObservableProperty] public partial string? DesktopSelectedLyricFontFamily { get; set; }
    [ObservableProperty] public partial string DesktopSelectedLyricFontMode { get; set; } = LyricColorModeDefault;

    [ObservableProperty] public partial bool DesktopLyricDoubleLineEnabled { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaylandDesktopLyricOptionsVisible))]
    public partial bool EnableNativeDesktopLyrics { get; set; }
    [ObservableProperty] public partial bool WaylandDesktopLyricOverFullscreen { get; set; }

    public bool IsNativeDesktopLyricOptionsVisible => OperatingSystem.IsLinux();

    public bool IsWaylandDesktopLyricOptionsVisible => OperatingSystem.IsLinux()
        && EnableNativeDesktopLyrics
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    [ObservableProperty] public partial string DesktopSelectedLyricAlignment { get; set; } = LyricAlignmentCenter;

    [ObservableProperty] public partial string DesktopSelectedLyricLayout { get; set; } = DesktopLyricLayoutHorizontal;

    [ObservableProperty] public partial bool EnableTaskbarLyrics { get; set; }

    [ObservableProperty] public partial bool TaskbarLyricsShowTranslation { get; set; } = true;

    [ObservableProperty] public partial string TaskbarSelectedLyricAlignment { get; set; } = LyricAlignmentLeft;

    [ObservableProperty] public partial int TaskbarLyricsHorizontalOffset { get; set; }

    [ObservableProperty] public partial string? TaskbarSelectedLyricFontFamily { get; set; }

    [ObservableProperty] public partial int TaskbarLyricsFontSize { get; set; } = 17;

    [ObservableProperty] public partial Color TaskbarUnplayedColor { get; set; } = DefaultTaskbarUnplayedColorValue;

    [ObservableProperty] public partial Color TaskbarPlayedColor { get; set; } = DefaultTaskbarPlayedColorValue;

    [ObservableProperty] public partial bool EnableGlobalShortcuts { get; set; }

    [ObservableProperty] public partial bool EnableNowPlayingVisualizer { get; set; }

    [ObservableProperty] public partial bool UseLightweightNowPlayingLyricScroll { get; set; }

    [ObservableProperty] public partial bool EnableSeamlessTransition { get; set; } = true;
    [ObservableProperty] public partial bool PreserveOutro { get; set; }

    [ObservableProperty] public partial bool EnableSurround { get; set; }

    [ObservableProperty] public partial bool EnableVolumeNormalization { get; set; }
    [ObservableProperty] public partial bool PauseOnOutputDeviceDisconnect { get; set; } = true;
    [ObservableProperty] public partial bool EnableLocalIpcControl { get; set; } = true;
    [ObservableProperty] public partial int GlobalLyricOffsetMs { get; set; }
    public string GlobalLyricOffsetDisplay => KaMusic.Core.Lyrics.LyricOffsetStore.FormatOffsetSeconds(GlobalLyricOffsetMs);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOutputDeviceStatusVisible))]
    public partial string OutputDeviceStatus { get; set; } = string.Empty;

    [ObservableProperty] public partial bool IsCheckingUpdate { get; set; }

    [ObservableProperty] public partial bool IsLoadingReleaseNotes { get; set; }

    private bool _isInitializingLyricColorEditor;
    private bool _isInitializingLyricFontEditor;
    [ObservableProperty] public partial bool IsLoading { get; set; } = true;

    [ObservableProperty] public partial Color PlayPageLyricColor { get; set; } = Colors.White;

    [ObservableProperty] public partial double PlayPageLyricFontSize { get; set; } = 26;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NowPlayingBackgroundBlurRadiusDisplay))]
    public partial double NowPlayingBackgroundBlurRadius { get; set; } = 40;

    [ObservableProperty]
    public partial NowPlayingBackgroundSource SelectedNowPlayingBackgroundSource { get; set; } =
        NowPlayingBackgroundSource.Cover;

    [ObservableProperty] public partial AudioOutputDevice? SelectedOutputDevice { get; set; }

    [ObservableProperty] public partial AudioChannelModeOption SelectedAudioChannelMode { get; set; } =
        AudioChannelModeOption.Options[0];

    [ObservableProperty] public partial string CurrentDeviceChannelSummary { get; set; } = string.Empty;

    [ObservableProperty] public partial string PlayPageSelectedLyricAlignment { get; set; } = LyricAlignmentCenter;

    [ObservableProperty] public partial string PlayPageSelectedLyricColorMode { get; set; } = LyricColorModeDefault;

    [ObservableProperty] public partial string PlayPageSelectedLyricColorTarget { get; set; } = LyricTargetMain;

    [ObservableProperty] public partial string? PlayPageSelectedLyricFontFamily { get; set; }

    [ObservableProperty] public partial string PlayPageSelectedLyricFontMode { get; set; } = LyricColorModeDefault;

    [ObservableProperty] public partial string ReleaseNotesStatus { get; set; } = "正在加载最近版本发布说明...";

    [ObservableProperty] public partial CloseBehavior SelectedCloseBehavior { get; set; }

    [ObservableProperty] public partial string SelectedEQPreset { get; set; }

    [ObservableProperty] public partial string SelectedSettingsSection { get; set; } = "appearance";

    [ObservableProperty] public partial string? UserAvatar { get; set; }

    [ObservableProperty] public partial string UserId { get; set; }

    [ObservableProperty] public partial string UserName { get; set; } = "加载中...";

    [ObservableProperty] public partial string VipStatus { get; set; } = "未开通";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGradeStatus))]
    public partial string GradeStatus { get; set; } = "";

    public bool HasGradeStatus => !string.IsNullOrWhiteSpace(GradeStatus);

    private int _versionTapCount;
    private DateTimeOffset _lastVersionTapAt = DateTimeOffset.MinValue;

    [ObservableProperty] public partial bool IsCustomDailyLabVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLabUnlockHint))]
    public partial string LabUnlockHint { get; set; } = string.Empty;

    public bool HasLabUnlockHint => !string.IsNullOrWhiteSpace(LabUnlockHint);

    [ObservableProperty] public partial bool MultiPlatformDailyEnabled { get; set; }
    [ObservableProperty] public partial bool CustomDailyRecommendEnabled { get; set; }
    [ObservableProperty] public partial string CustomDailyRecommendUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string CustomDailyRecommendToken { get; set; } = string.Empty;
    [ObservableProperty] public partial DailyRecommendSourceOption SelectedCustomDailyRecommendSource { get; set; } = DailyRecommendSourceOption.All[0];
    [ObservableProperty] public partial bool IsTestingCustomDailyRecommend { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomDailyRecommendStatus))]
    public partial string CustomDailyRecommendStatus { get; set; } = string.Empty;

    public bool HasCustomDailyRecommendStatus => !string.IsNullOrWhiteSpace(CustomDailyRecommendStatus);
    public DailyRecommendSourceOption[] AvailableCustomDailyRecommendSources => DailyRecommendSourceOption.All;

    public SettingViewModel(PlayerViewModel player, UserClient userClient, LoginClient authClient,
        IKugouDialogManager dialogManager, EqSettingsViewModel eqSettingsViewModel, KgSessionManager sessionManager,
        IGlobalShortcutService globalShortcutService, IGitHubReleaseService releaseService,
        IFolderPickerService folderPickerService, IUiPreferencesState uiPreferencesState,
        IDesktopMainWindowService mainWindowService, IMessenger messenger, ITaskbarLyricsService taskbarLyricsService,
        IAsioOutputService asioOutputService,
        IDesktopLyricWindowService desktopLyricWindowService, INavigationService navigation,
        CloudListeningSyncService cloudListeningSyncService,
        CustomDailyRecommendClient customDailyRecommendClient,
        LocalDailyRecommendService localDailyRecommendService,
        IKugouToastManager toastManager,
        DesktopPlaybackIpcController? ipcController = null)
    {
        _ipcController = ipcController;
        _navigation = navigation;
        _userClient = userClient;
        _cloudListeningSyncService = cloudListeningSyncService;
        _customDailyRecommendClient = customDailyRecommendClient;
        _toastManager = toastManager;
        LocalDailyBinding = new LocalDailyBindingController(
            localDailyRecommendService,
            notify: (msg, type) => toastManager.CreateToast().OfType(type).WithTitle(msg).Dismiss().After(TimeSpan.FromSeconds(3)).Queue(),
            onBindingChanged: () => messenger.Send(new CustomDailyRecommendSettingsChangedEvent()));
        _authClient = authClient;
        _dialogManager = dialogManager;
        _eqSettingsViewModel = eqSettingsViewModel;
        _sessionManager = sessionManager;
        _globalShortcutService = globalShortcutService;
        _releaseService = releaseService;
        _folderPickerService = folderPickerService;
        _uiPreferencesState = uiPreferencesState;
        _mainWindowService = mainWindowService;
        _desktopLyricWindowService = desktopLyricWindowService;
        _messenger = messenger;
        _taskbarLyricsService = taskbarLyricsService;
        _asioOutputService = asioOutputService;

        Player = player;
        _playbackSettings = new PlaybackSettingsService(player);
        EQPresetOptions = EqualizerPresets.Names;
        _eqSettingsViewModel.PresetChanged += SyncEqPreset;
        LyricFontFamilyOptions = AppFontService.LoadSystemFontFamilies();
        AppFontFamilyOptions = [AppFontService.SystemDefaultOption, .. LyricFontFamilyOptions];
        UserId = _sessionManager.Session.UserId;
        _isApplyingSettingsSnapshot = true;
        try
        {
            SelectedCloseBehavior = SettingsManager.Settings.CloseBehavior;
            AutoCheckUpdate = SettingsManager.Settings.AutoCheckUpdate;
            AutoPlayOnStartup = SettingsManager.Settings.AutoPlayOnStartup;
            SelectedAppFontFamily = AppFontService.FormatGlobalFontSelection(LyricFontFamilyOptions);
            SelectedUiScaleOption = UiScale.FindOption(SettingsManager.Settings.UiScale);
            SelectedAppAccent = FindAppAccentOption(App.ResolveSavedAccent());
            SyncAppAccentSelection();
#if KUGOU_LINUX
            LinuxUseFullWindowDecorations = SettingsManager.Settings.LinuxUseFullWindowDecorations;
#endif
            UseCustomBackgroundImage = SettingsManager.Settings.UseCustomBackgroundImage;
            CustomBackgroundImagePath = SettingsManager.Settings.CustomBackgroundImagePath;
            CustomBackgroundImageOpacity = Math.Clamp(SettingsManager.Settings.CustomBackgroundImageOpacity, 0.1, 1.0);
            CustomBackgroundImageBlurRadius = Math.Clamp(SettingsManager.Settings.CustomBackgroundImageBlurRadius, 0.0, 30.0);
            CustomBackgroundSurfaceStyleIndex = Enum.IsDefined(SettingsManager.Settings.CustomBackgroundSurfaceStyle)
                ? (int)SettingsManager.Settings.CustomBackgroundSurfaceStyle
                : (int)CustomBackgroundSurfaceStyle.Clear;
            BottomPlaybackBarMaterialIndex = ToBottomPlaybackBarMaterialIndex(SettingsManager.Settings.BottomPlaybackBarMaterial);
            EnableGlobalShortcuts = SettingsManager.Settings.GlobalShortcuts.EnableGlobalShortcuts;

            var preset = SettingsManager.Settings.EQPreset;
            SelectedEQPreset = Array.Exists(EQPresetOptions, x => x == preset) ? preset : "原声";

            EnableSurround = SettingsManager.Settings.EnableSurround;
            EnableVolumeNormalization = SettingsManager.Settings.EnableVolumeNormalization;
            PauseOnOutputDeviceDisconnect = SettingsManager.Settings.PauseOnOutputDeviceDisconnect;
            EnableLocalIpcControl = SettingsManager.Settings.EnableLocalIpcControl;
            GlobalLyricOffsetMs = Player.GlobalLyricOffsetMs;
            EnableSeamlessTransition = SettingsManager.Settings.EnableSeamlessTransition;
            PreserveOutro = SettingsManager.Settings.PreserveOutro;
            EnableNowPlayingVisualizer = SettingsManager.Settings.EnableNowPlayingVisualizer;
            UseLightweightNowPlayingLyricScroll = SettingsManager.Settings.UseLightweightNowPlayingLyricScroll;
            RefreshOutputDeviceOptions(SettingsManager.Settings.AudioOutputDeviceId);
            _lastAppliedOutputDeviceId = SelectedOutputDevice?.DeviceId ?? AppSettings.SystemDefaultAudioOutputDeviceId;
            if (IsAsioOutputVisible)
                RefreshAsioDevices();
            SelectedAudioChannelMode = AudioChannelModeOption.Find(SettingsManager.Settings.AudioChannelMode);
            RefreshDeviceChannelSummary();
            DesktopLyricDoubleLineEnabled = SettingsManager.Settings.DesktopLyricDoubleLineEnabled;
            EnableNativeDesktopLyrics = SettingsManager.Settings.EnableNativeDesktopLyrics;
            WaylandDesktopLyricOverFullscreen = SettingsManager.Settings.WaylandDesktopLyricOverFullscreen;
            DesktopSelectedLyricAlignment = FormatAlignment(SettingsManager.Settings.DesktopLyricAlignment);
            DesktopSelectedLyricLayout =
                SettingsManager.Settings.DesktopLyricLayoutMode == DesktopLyricLayoutMode.Vertical
                    ? DesktopLyricLayoutVertical
                    : DesktopLyricLayoutHorizontal;
            EnableTaskbarLyrics = IsTaskbarLyricsSupported && SettingsManager.Settings.EnableTaskbarLyrics;
            TaskbarLyricsShowTranslation = SettingsManager.Settings.TaskbarLyricsShowTranslation;
            TaskbarLyricsHorizontalOffset =
                Math.Clamp(SettingsManager.Settings.TaskbarLyricsHorizontalOffset, -200, 200);
            TaskbarSelectedLyricAlignment =
                SettingsManager.Settings.TaskbarLyricsAlignment == LyricAlignmentOption.Right
                    ? LyricAlignmentRight
                    : LyricAlignmentLeft;
            TaskbarSelectedLyricFontFamily = NormalizeFontName(SettingsManager.Settings.TaskbarLyricsFontFamily)
                                             ?? GetDefaultTaskbarFontFamily();
            TaskbarLyricsFontSize = Math.Clamp(SettingsManager.Settings.TaskbarLyricsFontSize, 12, 24);
            TaskbarUnplayedColor = ParseColorOrDefault(
                SettingsManager.Settings.TaskbarLyricsUnplayedColor,
                DefaultTaskbarUnplayedColorValue);
            TaskbarPlayedColor = ParseColorOrDefault(
                SettingsManager.Settings.TaskbarLyricsPlayedColor,
                DefaultTaskbarPlayedColorValue);
            LoadDesktopLyricColorEditorFromSettings();
            LoadDesktopLyricFontEditorFromSettings();
            LoadPlayPageLyricColorEditorFromSettings();
            LoadPlayPageLyricFontEditorFromSettings();
            LoadPlayPageLyricAlignmentFromSettings();
            NowPlayingBackgroundBlurRadius =
                Math.Clamp(SettingsManager.Settings.NowPlayingBackgroundBlurRadius, 0.0, 80.0);
            SelectedNowPlayingBackgroundSource = SettingsManager.Settings.NowPlayingBackgroundSource;
            LoadCustomDailyRecommendFromSettings();
        }
        finally
        {
            _isApplyingSettingsSnapshot = false;
        }

        ShortcutItems =
        [
            new GlobalShortcutItemViewModel(GlobalShortcutAction.PlayPause, "播放/暂停"),
            new GlobalShortcutItemViewModel(GlobalShortcutAction.PreviousTrack, "上一首"),
            new GlobalShortcutItemViewModel(GlobalShortcutAction.NextTrack, "下一首"),
            new GlobalShortcutItemViewModel(GlobalShortcutAction.ShowMainWindow, "显示窗口"),
            new GlobalShortcutItemViewModel(GlobalShortcutAction.ToggleDesktopLyric, "显示桌面歌词"),
            new GlobalShortcutItemViewModel(GlobalShortcutAction.VolumeUp, "音量加"),
            new GlobalShortcutItemViewModel(GlobalShortcutAction.VolumeDown, "音量减")
        ];
        RefreshShortcutTexts();
        ApplyRegistrationResults(_globalShortcutService.CurrentResults);
        _globalShortcutService.RegistrationChanged += ApplyRegistrationResults;
    }

    public string[] EQPresetOptions { get; }

    public bool IsOutputDeviceSelectionVisible => !OperatingSystem.IsLinux() && !EnableAsioOutput;

    public bool IsTaskbarLyricsSupported => _taskbarLyricsService.IsSupported;

    public string[] SettingsSections { get; } =
    [
        "appearance", SettingsSectionGeneral, SettingsSectionPlayback, SettingsSectionShortcuts, SettingsSectionLyrics,
        SettingsSectionUpdate,
        SettingsSectionAccount
    ];

    public string[] LyricColorTargetOptions { get; } = [LyricTargetMain, LyricTargetTranslation];
    public string[] LyricSettingsScopeOptions { get; } = [LyricScopeDesktop, LyricScopePlayPage];
    public string[] LyricAlignmentOptions { get; } = [LyricAlignmentCenter, LyricAlignmentLeft, LyricAlignmentRight];
    public string[] DesktopLyricLayoutOptions { get; } = [DesktopLyricLayoutHorizontal, DesktopLyricLayoutVertical];
    public string[] TaskbarLyricAlignmentOptions { get; } = [LyricAlignmentLeft, LyricAlignmentRight];
    public int[] TaskbarLyricFontSizeOptions { get; } = [12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24];

    public string[] LyricColorModeOptions { get; } = [LyricColorModeDefault, LyricColorModeCustom];
    public string[] LyricFontModeOptions { get; } = [LyricColorModeDefault, LyricColorModeCustom];

    public NowPlayingBackgroundSource[] NowPlayingBackgroundSourceOptions { get; } =
    [
        NowPlayingBackgroundSource.Cover,
        NowPlayingBackgroundSource.CustomImage
    ];

    public string[] LyricFontFamilyOptions { get; }
    public string[] AppFontFamilyOptions { get; }

    public UiScaleOption[] UiScaleOptions => UiScale.Options;
    public DesktopAccentOption[] AppAccentOptions { get; } =
    [
        new(VelaAccent.Violet, "紫罗兰"),
        new(VelaAccent.Blue, "海蓝"),
        new(VelaAccent.Green, "薄荷绿"),
        new(VelaAccent.Amber, "琥珀"),
        new(VelaAccent.Orange, "橙色"),
        new(VelaAccent.Coral, "珊瑚红")
    ];
    public AudioChannelModeOption[] AudioChannelModeOptions => AudioChannelModeOption.Options;
    public GlobalShortcutItemViewModel[] ShortcutItems { get; }
    public ObservableCollection<ReleaseNoteItemViewModel> RecentReleaseNotes { get; } = [];
    public ObservableCollection<AudioOutputDevice> OutputDeviceOptions { get; } = [];

    public PlayerViewModel Player { get; }

    public override string DisplayName => "设置";
    public override string Icon => "/Assets/gear-svgrepo-com.svg";
    public string AppDisplayName => "KA Music";
    public string AppVersion => $"v {GetCurrentVersion()}";

    public CloseBehavior[] AvailableCloseBehaviors { get; } = Enum.GetValues<CloseBehavior>();

    public bool IsDesktopLyricColorCustomMode => DesktopSelectedLyricColorMode == LyricColorModeCustom;
    public bool IsDesktopLyricFontCustomMode => DesktopSelectedLyricFontMode == LyricColorModeCustom;
    public bool IsPlayPageLyricColorCustomMode => PlayPageSelectedLyricColorMode == LyricColorModeCustom;
    public bool IsPlayPageLyricFontCustomMode => PlayPageSelectedLyricFontMode == LyricColorModeCustom;
    public bool IsGeneralSection => SelectedSettingsSection == SettingsSectionGeneral;
    public bool IsPlaybackSection => SelectedSettingsSection == SettingsSectionPlayback;
    public bool IsShortcutsSection => SelectedSettingsSection == SettingsSectionShortcuts;
    public bool IsLyricsSection => SelectedSettingsSection == SettingsSectionLyrics;
    public bool IsUpdateSection => SelectedSettingsSection == SettingsSectionUpdate;
    public bool IsAccountSection => SelectedSettingsSection == SettingsSectionAccount;
    public bool HasReleaseNotes => RecentReleaseNotes.Count > 0;
    public bool IsReleaseNotesStatusVisible => IsLoadingReleaseNotes || !HasReleaseNotes;
    public bool IsOutputDeviceStatusVisible => !string.IsNullOrWhiteSpace(OutputDeviceStatus);

    public string PlayPageLyricFontSizeDisplay => $"{Math.Round(PlayPageLyricFontSize):0}pt";
    public string NowPlayingBackgroundBlurRadiusDisplay => $"{Math.Round(NowPlayingBackgroundBlurRadius):0}px";
    public string CustomBackgroundImageOpacityDisplay => $"{Math.Round(CustomBackgroundImageOpacity * 100):0}%";

    public string CustomBackgroundImageBlurRadiusDisplay => $"{Math.Round(CustomBackgroundImageBlurRadius):0} px";

    public string CustomBackgroundImageStatus =>
        string.IsNullOrWhiteSpace(CustomBackgroundImagePath)
            ? "未选择图片"
            : Path.GetFileName(CustomBackgroundImagePath);

    public bool IsDarkMode
    {
        get => Avalonia.Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        set
        {
            if (Avalonia.Application.Current is { } app)
                app.RequestedThemeVariant = value ? ThemeVariant.Dark : ThemeVariant.Light;
            SettingsManager.Settings.AppTheme = value ? AppSettings.ThemeDark : AppSettings.ThemeLight;
            SettingsManager.Save();
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void SelectAppAccent(DesktopAccentOption? option)
    {
        if (option is not null)
            SelectedAppAccent = option;
    }

    partial void OnSelectedAppAccentChanged(DesktopAccentOption value)
    {
        if (value is null)
            return;

        SyncAppAccentSelection();
        if (_isApplyingSettingsSnapshot)
            return;

        SettingsManager.Settings.AppAccent = value.Accent.ToString();
        SettingsManager.Save();
        App.ApplyAccent(value.Accent);
    }

    private DesktopAccentOption FindAppAccentOption(VelaAccent accent)
    {
        foreach (var option in AppAccentOptions)
        {
            if (option.Accent == accent)
                return option;
        }

        return AppAccentOptions[1]; // Default Blue
    }

    private void SyncAppAccentSelection()
    {
        foreach (var option in AppAccentOptions)
            option.IsSelected = ReferenceEquals(option, SelectedAppAccent);
    }

#if KUGOU_LINUX
    public bool IsLinuxWindowDecorationToggleVisible => true;
#else
    public bool IsLinuxWindowDecorationToggleVisible => false;
#endif

    public async Task LoadUserInfoAsync()
    {
        IsLoading = true;
        try
        {
            var userInfo = await _userClient.GetUserInfoAsync();
            if (userInfo != null)
            {
                UserName = userInfo.Name;
                UserAvatar = string.IsNullOrWhiteSpace(userInfo.Pic) ? null : userInfo.Pic;
                UserId = _sessionManager.Session.UserId;
            }

            var vipInfo = await _userClient.GetVipInfoAsync();
            if (vipInfo != null) VipStatus = vipInfo.IsVip is 1 ? "VIP会员" : "普通用户";

            var grade = await _cloudListeningSyncService.RefreshGradeInfoAsync();
            if (grade is { IsSuccess: true })
            {
                var totalSeconds = grade.EffectiveListenSeconds ?? 0;
                var duration = totalSeconds > 0 ? ListeningFormat.DurationText(totalSeconds * 1000L) : "";
                GradeStatus = (grade.Grade, duration) switch
                {
                    (> 0 and var level, { Length: > 0 }) => $"Lv.{level} · 云端 {duration}",
                    (> 0 and var level, _) => $"Lv.{level}",
                    (_, { Length: > 0 }) => $"云端 {duration}",
                    _ => ""
                };
            }
            else
            {
                GradeStatus = "";
            }
        }
        catch
        {
            UserName = "加载失败";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void UnlockDesktopLyric()
    {
        _desktopLyricWindowService.Unlock();
    }

    [RelayCommand]
    private void Logout()
    {
        ShowSettingsConfirmation("退出当前账户？", "退出后可重新登录，本地音乐记录和个人设置会保留。", "退出登录", () =>
        {
            _authClient.LogOutAsync();
            _messenger.Send(new AuthStateChangedEvent(false));
        });
    }

    [RelayCommand]
    private async Task CheckForUpdate()
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        UpdateStatus = "正在检查新版本…";
        CheckForUpdateRequested?.Invoke();
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task RefreshReleaseNotes()
    {
        await LoadReleaseNotesAsync(forceRefresh: true);
    }

    [RelayCommand]
    private void OpenRepository()
    {
        OpenUrl(RepositoryUrl);
    }

    [RelayCommand]
    private void OpenAllReleases()
    {
        OpenUrl(ReleasesUrl);
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "kugou",
            "logs");

        Directory.CreateDirectory(logDirectory);
        OpenPath(logDirectory);
    }

    [RelayCommand]
    private void ResetTaskbarLyricsAppearance()
    {
        var fontFamily = GetDefaultTaskbarFontFamily();
        _colorSettingsSaveTimer?.Stop();
        _isApplyingSettingsSnapshot = true;
        try
        {
            TaskbarSelectedLyricFontFamily = fontFamily;
            TaskbarLyricsFontSize = 17;
            TaskbarLyricsHorizontalOffset = 0;
            TaskbarUnplayedColor = DefaultTaskbarUnplayedColorValue;
            TaskbarPlayedColor = DefaultTaskbarPlayedColorValue;
        }
        finally
        {
            _isApplyingSettingsSnapshot = false;
        }

        SettingsManager.Settings.TaskbarLyricsFontFamily = fontFamily;
        SettingsManager.Settings.TaskbarLyricsFontSize = 17;
        SettingsManager.Settings.TaskbarLyricsHorizontalOffset = 0;
        SettingsManager.Settings.TaskbarLyricsUnplayedColor = DefaultTaskbarUnplayedColor;
        SettingsManager.Settings.TaskbarLyricsPlayedColor = DefaultTaskbarPlayedColor;
        SettingsManager.Save();
        _taskbarLyricsService.Refresh();
    }

    public event Action? CheckForUpdateRequested;

    [RelayCommand]
    private void SwitchSettingsSection(string? section)
    {
        if (string.IsNullOrWhiteSpace(section)) return;
        if (SettingsSections.Contains(section)) SelectedSettingsSection = section;
    }

    partial void OnSelectedCloseBehaviorChanged(CloseBehavior value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.CloseBehavior = value;
        SettingsManager.Save();
    }

    partial void OnAutoCheckUpdateChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.AutoCheckUpdate = value;
        SettingsManager.Save();
    }

    partial void OnAutoPlayOnStartupChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.AutoPlayOnStartup = value;
        SettingsManager.Save();
    }

    partial void OnSelectedUiScaleOptionChanged(UiScaleOption value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.UiScale = value.Value;
        SettingsManager.Save();
        _mainWindowService.ApplyUiScale();
    }

#if KUGOU_LINUX
    partial void OnLinuxUseFullWindowDecorationsChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.LinuxUseFullWindowDecorations = value;
        SettingsManager.Save();
        _mainWindowService.ApplyLinuxWindowDecorations(value);
    }
#endif

    partial void OnUseCustomBackgroundImageChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.UseCustomBackgroundImage = value;
        SaveAndNotifyBackgroundSettings();
    }

    partial void OnCustomBackgroundImageOpacityChanged(double value)
    {
        OnPropertyChanged(nameof(CustomBackgroundImageOpacityDisplay));
        if (_isApplyingSettingsSnapshot) return;

        var clamped = Math.Clamp(value, 0.1, 1.0);
        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            CustomBackgroundImageOpacity = clamped;
            return;
        }

        SettingsManager.Settings.CustomBackgroundImageOpacity = clamped;
        SaveAndNotifyBackgroundSettings();
    }

    partial void OnCustomBackgroundImageBlurRadiusChanged(double value)
    {
        OnPropertyChanged(nameof(CustomBackgroundImageBlurRadiusDisplay));
        if (_isApplyingSettingsSnapshot) return;

        var clamped = Math.Clamp(Math.Round(value), 0.0, 30.0);
        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            CustomBackgroundImageBlurRadius = clamped;
            return;
        }

        SettingsManager.Settings.CustomBackgroundImageBlurRadius = clamped;
        SaveAndNotifyBackgroundSettings();
    }

    partial void OnCustomBackgroundSurfaceStyleIndexChanged(int value)
    {
        if (_isApplyingSettingsSnapshot) return;

        var clamped = Math.Clamp(value, 0, 2);
        if (clamped != value)
        {
            CustomBackgroundSurfaceStyleIndex = clamped;
            return;
        }

        SettingsManager.Settings.CustomBackgroundSurfaceStyle = (CustomBackgroundSurfaceStyle)clamped;
        SaveAndNotifyBackgroundSettings();
    }

    partial void OnBottomPlaybackBarMaterialIndexChanged(int value)
    {
        if (_isApplyingSettingsSnapshot) return;

        var clamped = Math.Clamp(value, 0, BottomPlaybackBarMaterialOrder.Length - 1);
        if (clamped != value)
        {
            BottomPlaybackBarMaterialIndex = clamped;
            return;
        }

        SettingsManager.Settings.BottomPlaybackBarMaterial = BottomPlaybackBarMaterialOrder[clamped];
        SaveAndNotifyBackgroundSettings();
    }

    private static int ToBottomPlaybackBarMaterialIndex(PlaybackBarMaterial material)
    {
        var index = Array.IndexOf(BottomPlaybackBarMaterialOrder, material);
        return index >= 0 ? index : 0;
    }

    partial void OnEnableGlobalShortcutsChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        if (ShortcutItems == null)
            return;

        var candidate = BuildShortcutSettingsSnapshot();
        candidate.EnableGlobalShortcuts = value;
        var applyResult = _globalShortcutService.TryApplySettings(candidate);
        if (!applyResult.Success)
        {
            EnableGlobalShortcuts = !value;
            return;
        }

        SettingsManager.Settings.GlobalShortcuts = candidate;
        SettingsManager.Save();
        ApplyRegistrationResults(applyResult.Results);
    }

    partial void OnSelectedEQPresetChanged(string value)
    {
        if (_isApplyingSettingsSnapshot) return;

        _playbackSettings.SetEqualizerPreset(value);
    }

    partial void OnEnableSurroundChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        _playbackSettings.SetSurround(value);
    }

    partial void OnEnableVolumeNormalizationChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        _playbackSettings.SetVolumeNormalization(value);
    }

    partial void OnPauseOnOutputDeviceDisconnectChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        Player.SetPauseOnOutputDeviceDisconnect(value);
    }

    partial void OnEnableLocalIpcControlChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.EnableLocalIpcControl = value;
        SettingsManager.Save();
        _ipcController?.SetEnabled(value);
    }

    partial void OnGlobalLyricOffsetMsChanged(int value)
    {
        OnPropertyChanged(nameof(GlobalLyricOffsetDisplay));
        if (_isApplyingSettingsSnapshot) return;

        Player.SetGlobalLyricOffsetMs(value);
    }

    [RelayCommand]
    private void AdjustGlobalLyricOffset(int deltaMs)
    {
        GlobalLyricOffsetMs = Math.Clamp(
            GlobalLyricOffsetMs + deltaMs,
            KaMusic.Core.Lyrics.LyricOffsetStore.MinGlobalOffsetMs,
            KaMusic.Core.Lyrics.LyricOffsetStore.MaxGlobalOffsetMs);
    }

    [RelayCommand]
    private void ResetGlobalLyricOffset()
    {
        GlobalLyricOffsetMs = 0;
    }

    partial void OnEnableSeamlessTransitionChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        _playbackSettings.SetSeamlessTransition(value);
    }

    partial void OnPreserveOutroChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        _playbackSettings.SetPreserveOutro(value);
    }

    partial void OnEnableNowPlayingVisualizerChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        _playbackSettings.SetNowPlayingVisualizer(value);
    }

    partial void OnSelectedOutputDeviceChanged(AudioOutputDevice? value)
    {
        if (_isApplyingSettingsSnapshot || value == null) return;

        OutputDeviceStatus = string.Empty;
        if (Player.SetOutputDevice(value.DeviceId))
        {
            _lastAppliedOutputDeviceId = value.DeviceId;
            SettingsManager.Settings.AudioOutputDeviceId = value.DeviceId;
            SettingsManager.Save();
            RefreshDeviceChannelSummary();
            return;
        }

        OutputDeviceStatus = "输出设备切换失败，已尝试恢复到系统默认设备。";
        if (Player.SetOutputDevice(AppSettings.SystemDefaultAudioOutputDeviceId))
        {
            _lastAppliedOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
            SettingsManager.Settings.AudioOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
            SettingsManager.Save();
            RefreshDeviceChannelSummary();
        }

        SelectOutputDeviceSilently(_lastAppliedOutputDeviceId);
    }

    partial void OnSelectedAudioChannelModeChanged(AudioChannelModeOption value)
    {
        if (_isApplyingSettingsSnapshot || value == null) return;

        _playbackSettings.SetChannelMode(value.Mode);
        RefreshDeviceChannelSummary();
    }

    private void RefreshDeviceChannelSummary()
    {
        var speakers = SimpleAudioPlayer.GetCurrentOutputDeviceSpeakerCount();
        var mode = SelectedAudioChannelMode?.Mode ?? SettingsManager.Settings.AudioChannelMode;
        if (EnableAsioOutput && mode == AudioChannelMode.Passthrough)
        {
            CurrentDeviceChannelSummary = "当前使用 ASIO 立体声输出，多声道曲目将混音为立体声。";
            return;
        }

        CurrentDeviceChannelSummary = mode switch
        {
            AudioChannelMode.HeadphoneSpatial => $"当前输出设备支持 {speakers} 声道，多声道曲目将通过双耳 HRTF 虚拟环绕渲染出 3D 方位感。",
            AudioChannelMode.ForceStereo => $"当前输出设备支持 {speakers} 声道，多声道曲目将统一混音为立体声输出。",
            AudioChannelMode.Passthrough => speakers <= 2
                ? $"当前输出设备仅报告 {speakers} 声道，直出模式可能导致部分驱动截断额外声道（耳机推荐改用“耳机空间环绕”）。"
                : $"当前输出设备支持 {speakers} 声道，优先保留多声道原样直出（最高 7.1）。",
            _ => $"当前输出设备支持 {speakers} 声道，多声道曲目将自动适配设备拓扑。"
        };
    }

    partial void OnUseLightweightNowPlayingLyricScrollChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.UseLightweightNowPlayingLyricScroll = value;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnDesktopLyricDoubleLineEnabledChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.DesktopLyricDoubleLineEnabled = value;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnWaylandDesktopLyricOverFullscreenChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;
        SettingsManager.Settings.WaylandDesktopLyricOverFullscreen = value;
        SettingsManager.Save();
    }

    partial void OnEnableNativeDesktopLyricsChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;
        SettingsManager.Settings.EnableNativeDesktopLyrics = value;
        SettingsManager.Save();
        _desktopLyricWindowService.RefreshBackend();
    }

    partial void OnEnableTaskbarLyricsChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        if (!IsTaskbarLyricsSupported)
        {
            EnableTaskbarLyrics = false;
            return;
        }

        _taskbarLyricsService.SetEnabled(value);
        SettingsManager.Settings.EnableTaskbarLyrics = _taskbarLyricsService.IsEnabled;
        if (value != _taskbarLyricsService.IsEnabled)
            EnableTaskbarLyrics = _taskbarLyricsService.IsEnabled;
        SettingsManager.Save();
    }

    partial void OnTaskbarLyricsShowTranslationChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.TaskbarLyricsShowTranslation = value;
        SettingsManager.Save();
        _taskbarLyricsService.Refresh();
    }

    partial void OnTaskbarLyricsHorizontalOffsetChanged(int value)
    {
        if (_isApplyingSettingsSnapshot) return;

        var normalized = Math.Clamp(value, -200, 200);
        if (normalized != value)
        {
            TaskbarLyricsHorizontalOffset = normalized;
            return;
        }

        SettingsManager.Settings.TaskbarLyricsHorizontalOffset = normalized;
        SettingsManager.Save();
        _taskbarLyricsService.Refresh();
    }

    partial void OnTaskbarSelectedLyricAlignmentChanged(string value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.TaskbarLyricsAlignment = value == LyricAlignmentRight
            ? LyricAlignmentOption.Right
            : LyricAlignmentOption.Left;
        SettingsManager.Save();
        _taskbarLyricsService.Refresh();
    }

    partial void OnTaskbarSelectedLyricFontFamilyChanged(string? value)
    {
        if (_isApplyingSettingsSnapshot) return;

        var normalized = NormalizeFontName(value);
        if (normalized == null) return;

        SettingsManager.Settings.TaskbarLyricsFontFamily = normalized;
        SettingsManager.Save();
        _taskbarLyricsService.Refresh();
    }

    partial void OnTaskbarLyricsFontSizeChanged(int value)
    {
        if (_isApplyingSettingsSnapshot) return;

        var normalized = Math.Clamp(value, 12, 24);
        if (normalized != value)
        {
            TaskbarLyricsFontSize = normalized;
            return;
        }

        SettingsManager.Settings.TaskbarLyricsFontSize = normalized;
        SettingsManager.Save();
        _taskbarLyricsService.Refresh();
    }

    partial void OnDesktopSelectedLyricColorTargetChanged(string value)
    {
        LoadDesktopLyricColorEditorFromSettings();
    }

    partial void OnDesktopSelectedLyricAlignmentChanged(string value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.DesktopLyricAlignment = ParseAlignment(value);
        SettingsManager.Settings.HasDesktopLyricAlignmentPreference = true;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnDesktopSelectedLyricLayoutChanged(string value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.DesktopLyricLayoutMode = value == DesktopLyricLayoutVertical
            ? DesktopLyricLayoutMode.Vertical
            : DesktopLyricLayoutMode.Horizontal;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnPlayPageSelectedLyricColorTargetChanged(string value)
    {
        LoadPlayPageLyricColorEditorFromSettings();
    }

    partial void OnDesktopSelectedLyricColorModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsDesktopLyricColorCustomMode));
        if (_isInitializingLyricColorEditor) return;

        SetDesktopTargetCustomEnabled(value == LyricColorModeCustom);
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnPlayPageSelectedLyricColorModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsPlayPageLyricColorCustomMode));
        if (_isInitializingLyricColorEditor) return;

        SetPlayPageTargetCustomEnabled(value == LyricColorModeCustom);
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnDesktopLyricColorChanged(Color value)
    {
        if (_isApplyingSettingsSnapshot || _isInitializingLyricColorEditor) return;

        if (!IsDesktopLyricColorCustomMode)
        {
            _isInitializingLyricColorEditor = true;
            DesktopSelectedLyricColorMode = LyricColorModeCustom;
            _isInitializingLyricColorEditor = false;
            SetDesktopTargetCustomEnabled(true);
            OnPropertyChanged(nameof(IsDesktopLyricColorCustomMode));
        }

        SetDesktopTargetCustomColor(FormatColorHex(value));
        NotifyUiPreferencesChanged();
        ScheduleColorSettingsSave();
    }

    partial void OnPlayPageLyricColorChanged(Color value)
    {
        if (_isApplyingSettingsSnapshot || _isInitializingLyricColorEditor) return;

        if (!IsPlayPageLyricColorCustomMode)
        {
            _isInitializingLyricColorEditor = true;
            PlayPageSelectedLyricColorMode = LyricColorModeCustom;
            _isInitializingLyricColorEditor = false;
            SetPlayPageTargetCustomEnabled(true);
            OnPropertyChanged(nameof(IsPlayPageLyricColorCustomMode));
        }

        SetPlayPageTargetCustomColor(FormatColorHex(value));
        NotifyUiPreferencesChanged();
        ScheduleColorSettingsSave();
    }

    partial void OnTaskbarUnplayedColorChanged(Color value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.TaskbarLyricsUnplayedColor = FormatColorHex(value);
        _taskbarLyricsService.Refresh();
        ScheduleColorSettingsSave();
    }

    partial void OnTaskbarPlayedColorChanged(Color value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.TaskbarLyricsPlayedColor = FormatColorHex(value);
        _taskbarLyricsService.Refresh();
        ScheduleColorSettingsSave();
    }

    partial void OnDesktopSelectedLyricFontModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsDesktopLyricFontCustomMode));
        if (_isInitializingLyricFontEditor) return;

        SettingsManager.Settings.DesktopLyricUseCustomFont = value == LyricColorModeCustom;
        if (SettingsManager.Settings.DesktopLyricUseCustomFont &&
            !string.IsNullOrWhiteSpace(DesktopSelectedLyricFontFamily))
            SettingsManager.Settings.DesktopLyricCustomFontFamily = DesktopSelectedLyricFontFamily;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnPlayPageSelectedLyricFontModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsPlayPageLyricFontCustomMode));
        if (_isInitializingLyricFontEditor) return;

        SettingsManager.Settings.PlayPageLyricUseCustomFont = value == LyricColorModeCustom;
        if (SettingsManager.Settings.PlayPageLyricUseCustomFont &&
            !string.IsNullOrWhiteSpace(PlayPageSelectedLyricFontFamily))
            SettingsManager.Settings.PlayPageLyricCustomFontFamily = PlayPageSelectedLyricFontFamily;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnDesktopSelectedLyricFontFamilyChanged(string? value)
    {
        if (_isInitializingLyricFontEditor) return;

        var normalized = NormalizeFontName(value);
        if (normalized == null)
            return;

        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            _isInitializingLyricFontEditor = true;
            DesktopSelectedLyricFontFamily = normalized;
            _isInitializingLyricFontEditor = false;
        }

        SettingsManager.Settings.DesktopLyricCustomFontFamily = normalized;
        SettingsManager.Settings.DesktopLyricUseCustomFont = DesktopSelectedLyricFontMode == LyricColorModeCustom;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnPlayPageSelectedLyricFontFamilyChanged(string? value)
    {
        if (_isInitializingLyricFontEditor) return;

        var normalized = NormalizeFontName(value);
        if (normalized == null)
            return;

        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            _isInitializingLyricFontEditor = true;
            PlayPageSelectedLyricFontFamily = normalized;
            _isInitializingLyricFontEditor = false;
        }

        SettingsManager.Settings.PlayPageLyricCustomFontFamily = normalized;
        SettingsManager.Settings.PlayPageLyricUseCustomFont = PlayPageSelectedLyricFontMode == LyricColorModeCustom;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnPlayPageSelectedLyricAlignmentChanged(string value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.PlayPageLyricAlignment = ParseAlignment(value);
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnPlayPageLyricFontSizeChanged(double value)
    {
        if (_isApplyingSettingsSnapshot)
        {
            OnPropertyChanged(nameof(PlayPageLyricFontSizeDisplay));
            return;
        }

        var clamped = Math.Clamp(value, 18, 42);
        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            PlayPageLyricFontSize = clamped;
            return;
        }

        SettingsManager.Settings.PlayPageLyricFontSize = clamped;
        SettingsManager.Save();
        OnPropertyChanged(nameof(PlayPageLyricFontSizeDisplay));
        NotifyUiPreferencesChanged();
    }

    partial void OnNowPlayingBackgroundBlurRadiusChanged(double value)
    {
        OnPropertyChanged(nameof(NowPlayingBackgroundBlurRadiusDisplay));
        if (_isApplyingSettingsSnapshot) return;

        var clamped = Math.Clamp(value, 0.0, 80.0);
        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            NowPlayingBackgroundBlurRadius = clamped;
            return;
        }

        SettingsManager.Settings.NowPlayingBackgroundBlurRadius = clamped;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    partial void OnSelectedNowPlayingBackgroundSourceChanged(NowPlayingBackgroundSource value)
    {
        if (_isApplyingSettingsSnapshot) return;

        SettingsManager.Settings.NowPlayingBackgroundSource = value;
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    public void SetCheckingUpdateState(bool isChecking)
    {
        IsCheckingUpdate = isChecking;
    }

    [RelayCommand]
    private void RefreshOutputDevices()
    {
        var preferredDeviceId = SelectedOutputDevice?.DeviceId ?? SettingsManager.Settings.AudioOutputDeviceId;
        RefreshOutputDeviceOptions(preferredDeviceId);
        if (SelectedOutputDevice?.DeviceId != preferredDeviceId)
        {
            OutputDeviceStatus = "原输出设备不可用，已回到系统默认设备。";
            SettingsManager.Settings.AudioOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
            SettingsManager.Save();
            ApplySavedOutputDevice();
            RefreshDeviceChannelSummary();
            return;
        }

        OutputDeviceStatus = "输出设备列表已刷新。";
        RefreshDeviceChannelSummary();
    }

    [RelayCommand]
    private void OpenEqSettings()
    {
        _eqSettingsViewModel.ReloadFromSettings();
        _navigation.Navigate(_eqSettingsViewModel);
    }

    [RelayCommand]
    private async Task PickCustomBackgroundImage()
    {
        var path = await _folderPickerService.PickSingleImageFileAsync("选择自定义背景图");
        if (string.IsNullOrWhiteSpace(path)) return;

        CustomBackgroundImagePath = path;
        UseCustomBackgroundImage = true;
        SettingsManager.Settings.CustomBackgroundImagePath = path;
        SettingsManager.Settings.UseCustomBackgroundImage = true;
        SaveAndNotifyBackgroundSettings();
    }

    [RelayCommand]
    private void ClearCustomBackgroundImage()
    {
        CustomBackgroundImagePath = null;
        UseCustomBackgroundImage = false;
        SettingsManager.Settings.CustomBackgroundImagePath = null;
        SettingsManager.Settings.UseCustomBackgroundImage = false;
        SaveAndNotifyBackgroundSettings();
    }

    [RelayCommand]
    private void ResetAllSettings()
    {
        ShowSettingsConfirmation("恢复默认设置？", "将恢复外观、歌词、快捷键和播放设置。本地音乐记录、歌单资料和 Jellyfin 服务器配置会保留。", "恢复默认设置", () =>
        {
            SettingsManager.ResetSettings();
            ApplySettingsSnapshot();
            if (IsAsioOutputVisible)
                _ = ResetAsioOutputSafelyAsync();
            UpdateStatus = "设置已恢复默认。";
        });
    }

    private void ShowSettingsConfirmation(string title, string description, string action, Action confirm)
    {
        var focused = _mainWindowService.MainWindow?.FocusManager?.GetFocusedElement();
        var builder = _dialogManager.CreateDialog();
        var content = new Views.Settings.SettingsConfirmation(title, description, action,
            () => { _dialogManager.TryDismissDialog(builder.Dialog); confirm(); },
            () => _dialogManager.TryDismissDialog(builder.Dialog));
        builder.WithViewModel(_ => content)
            .ShowCardBackground(false)
            .OnDismissed(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => focused?.Focus()))
            .TryShow();
    }

    private void ApplySettingsSnapshot()
    {
        StopRecording(true);

        _isApplyingSettingsSnapshot = true;
        try
        {
            SelectedCloseBehavior = SettingsManager.Settings.CloseBehavior;
            AutoCheckUpdate = SettingsManager.Settings.AutoCheckUpdate;
            AutoPlayOnStartup = SettingsManager.Settings.AutoPlayOnStartup;
            SelectedAppFontFamily = AppFontService.FormatGlobalFontSelection(LyricFontFamilyOptions);
            SelectedUiScaleOption = UiScale.FindOption(SettingsManager.Settings.UiScale);
            SelectedAppAccent = FindAppAccentOption(App.ResolveSavedAccent());
            SyncAppAccentSelection();
            UseCustomBackgroundImage = SettingsManager.Settings.UseCustomBackgroundImage;
            CustomBackgroundImagePath = SettingsManager.Settings.CustomBackgroundImagePath;
            CustomBackgroundImageOpacity = Math.Clamp(SettingsManager.Settings.CustomBackgroundImageOpacity, 0.1, 1.0);
            CustomBackgroundImageBlurRadius = Math.Clamp(SettingsManager.Settings.CustomBackgroundImageBlurRadius, 0.0, 30.0);
            CustomBackgroundSurfaceStyleIndex = Enum.IsDefined(SettingsManager.Settings.CustomBackgroundSurfaceStyle)
                ? (int)SettingsManager.Settings.CustomBackgroundSurfaceStyle
                : (int)CustomBackgroundSurfaceStyle.Clear;
            BottomPlaybackBarMaterialIndex = ToBottomPlaybackBarMaterialIndex(SettingsManager.Settings.BottomPlaybackBarMaterial);
            EnableGlobalShortcuts = SettingsManager.Settings.GlobalShortcuts.EnableGlobalShortcuts;
            SelectedEQPreset = Array.Exists(EQPresetOptions, x => x == SettingsManager.Settings.EQPreset)
                ? SettingsManager.Settings.EQPreset
                : "原声";
            EnableSurround = SettingsManager.Settings.EnableSurround;
            EnableVolumeNormalization = SettingsManager.Settings.EnableVolumeNormalization;
            PauseOnOutputDeviceDisconnect = SettingsManager.Settings.PauseOnOutputDeviceDisconnect;
            EnableLocalIpcControl = SettingsManager.Settings.EnableLocalIpcControl;
            GlobalLyricOffsetMs = Player.GlobalLyricOffsetMs;
            EnableSeamlessTransition = SettingsManager.Settings.EnableSeamlessTransition;
            PreserveOutro = SettingsManager.Settings.PreserveOutro;
            EnableNowPlayingVisualizer = SettingsManager.Settings.EnableNowPlayingVisualizer;
            UseLightweightNowPlayingLyricScroll = SettingsManager.Settings.UseLightweightNowPlayingLyricScroll;
            RefreshOutputDeviceOptions(SettingsManager.Settings.AudioOutputDeviceId);
            _lastAppliedOutputDeviceId = SelectedOutputDevice?.DeviceId ?? AppSettings.SystemDefaultAudioOutputDeviceId;
            if (IsAsioOutputVisible)
                RefreshAsioDevices();
            SelectedAudioChannelMode = AudioChannelModeOption.Find(SettingsManager.Settings.AudioChannelMode);
            RefreshDeviceChannelSummary();
            DesktopLyricDoubleLineEnabled = SettingsManager.Settings.DesktopLyricDoubleLineEnabled;
            EnableNativeDesktopLyrics = SettingsManager.Settings.EnableNativeDesktopLyrics;
            WaylandDesktopLyricOverFullscreen = SettingsManager.Settings.WaylandDesktopLyricOverFullscreen;
            DesktopSelectedLyricAlignment = FormatAlignment(SettingsManager.Settings.DesktopLyricAlignment);
            DesktopSelectedLyricLayout = SettingsManager.Settings.DesktopLyricLayoutMode == DesktopLyricLayoutMode.Vertical
                ? DesktopLyricLayoutVertical : DesktopLyricLayoutHorizontal;
            EnableTaskbarLyrics = IsTaskbarLyricsSupported && SettingsManager.Settings.EnableTaskbarLyrics;
            TaskbarLyricsShowTranslation = SettingsManager.Settings.TaskbarLyricsShowTranslation;
            TaskbarLyricsHorizontalOffset = SettingsManager.Settings.TaskbarLyricsHorizontalOffset;
            TaskbarSelectedLyricAlignment = SettingsManager.Settings.TaskbarLyricsAlignment == LyricAlignmentOption.Right ? LyricAlignmentRight : LyricAlignmentLeft;
            TaskbarSelectedLyricFontFamily = NormalizeFontName(SettingsManager.Settings.TaskbarLyricsFontFamily) ?? GetDefaultTaskbarFontFamily();
            TaskbarLyricsFontSize = SettingsManager.Settings.TaskbarLyricsFontSize;
            _colorSettingsSaveTimer?.Stop();
            TaskbarUnplayedColor = ParseColorOrDefault(
                SettingsManager.Settings.TaskbarLyricsUnplayedColor,
                DefaultTaskbarUnplayedColorValue);
            TaskbarPlayedColor = ParseColorOrDefault(
                SettingsManager.Settings.TaskbarLyricsPlayedColor,
                DefaultTaskbarPlayedColorValue);
#if KUGOU_LINUX
            LinuxUseFullWindowDecorations = SettingsManager.Settings.LinuxUseFullWindowDecorations;
#endif

            LoadDesktopLyricColorEditorFromSettings();
            LoadDesktopLyricFontEditorFromSettings();
            LoadPlayPageLyricColorEditorFromSettings();
            LoadPlayPageLyricFontEditorFromSettings();
            LoadPlayPageLyricAlignmentFromSettings();
            NowPlayingBackgroundBlurRadius =
                Math.Clamp(SettingsManager.Settings.NowPlayingBackgroundBlurRadius, 0.0, 80.0);
            SelectedNowPlayingBackgroundSource = SettingsManager.Settings.NowPlayingBackgroundSource;
            LoadCustomDailyRecommendFromSettings();
        }
        finally
        {
            _isApplyingSettingsSnapshot = false;
        }

        Player.MusicQuality = SettingsManager.Settings.MusicQuality;
        Player.UpdateAudioEffects(SelectedEQPreset, EnableSurround);
        Player.SetVolumeNormalizationEnabled(EnableVolumeNormalization);
        Player.SetPauseOnOutputDeviceDisconnect(PauseOnOutputDeviceDisconnect);
        _ipcController?.SetEnabled(EnableLocalIpcControl);
        Player.SetSeamlessTransitionEnabled(EnableSeamlessTransition);
        Player.SetPreserveOutro(PreserveOutro);
        Player.SetNowPlayingVisualizerEnabled(EnableNowPlayingVisualizer);
        Player.SetChannelMode(SelectedAudioChannelMode.Mode);
        ApplySavedOutputDevice();
        RefreshDeviceChannelSummary();
        _eqSettingsViewModel.ReloadFromSettings();

        var shortcutApplyResult = _globalShortcutService.TryApplySettings(SettingsManager.Settings.GlobalShortcuts);
        RefreshShortcutTexts();
        ApplyRegistrationResults(shortcutApplyResult.Results);

        _taskbarLyricsService.SetEnabled(EnableTaskbarLyrics);
        _taskbarLyricsService.Refresh();
#if KUGOU_LINUX
        _mainWindowService.ApplyLinuxWindowDecorations(LinuxUseFullWindowDecorations);
#endif
        _mainWindowService.ApplyUiScale();
        App.ApplyAccent(SelectedAppAccent.Accent);
        NotifyUiPreferencesChanged();
        OnPropertyChanged(nameof(IsDarkMode));
    }

    private void SaveAndNotifyBackgroundSettings()
    {
        SettingsManager.Save();
        NotifyUiPreferencesChanged();
    }

    private void RefreshOutputDeviceOptions(int preferredDeviceId)
    {
        OutputDeviceOptions.Clear();
        foreach (var device in SimpleAudioPlayer.GetOutputDevices())
        {
            OutputDeviceOptions.Add(device);
        }

        var selected = OutputDeviceOptions.AsValueEnumerable().FirstOrDefault(x => x.DeviceId == preferredDeviceId) ??
                       OutputDeviceOptions.AsValueEnumerable().FirstOrDefault(x =>
                           x.DeviceId == AppSettings.SystemDefaultAudioOutputDeviceId) ??
                       AudioOutputDevice.SystemDefault;
        SelectOutputDeviceSilently(selected.DeviceId);
    }

    public void SyncOutputDeviceSelection()
    {
        var configuredDeviceId = SettingsManager.Settings.AudioOutputDeviceId;
        if (SelectedOutputDevice?.DeviceId == configuredDeviceId &&
            _lastAppliedOutputDeviceId == configuredDeviceId)
            return;

        _lastAppliedOutputDeviceId = configuredDeviceId;
        SelectOutputDeviceSilently(configuredDeviceId);
    }

    private void SelectOutputDeviceSilently(int deviceId)
    {
        var selected = OutputDeviceOptions.AsValueEnumerable().FirstOrDefault(x => x.DeviceId == deviceId) ??
                       OutputDeviceOptions.AsValueEnumerable().FirstOrDefault(x =>
                           x.DeviceId == AppSettings.SystemDefaultAudioOutputDeviceId) ??
                       AudioOutputDevice.SystemDefault;

        var wasApplyingSettingsSnapshot = _isApplyingSettingsSnapshot;
        _isApplyingSettingsSnapshot = true;
        try
        {
            SelectedOutputDevice = selected;
        }
        finally
        {
            _isApplyingSettingsSnapshot = wasApplyingSettingsSnapshot;
        }
    }

    private void ApplySavedOutputDevice()
    {
        var deviceId = SettingsManager.Settings.AudioOutputDeviceId;
        if (Player.SetOutputDevice(deviceId))
        {
            _lastAppliedOutputDeviceId = deviceId;
            OutputDeviceStatus = string.Empty;
            SelectOutputDeviceSilently(deviceId);
            return;
        }

        _lastAppliedOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
        SettingsManager.Settings.AudioOutputDeviceId = AppSettings.SystemDefaultAudioOutputDeviceId;
        SettingsManager.Save();
        Player.SetOutputDevice(AppSettings.SystemDefaultAudioOutputDeviceId);
        OutputDeviceStatus = "保存的输出设备不可用，已回到系统默认设备。";
        SelectOutputDeviceSilently(AppSettings.SystemDefaultAudioOutputDeviceId);
    }

    private void LoadDesktopLyricColorEditorFromSettings()
    {
        _isInitializingLyricColorEditor = true;
        try
        {
            if (IsEditingDesktopMainLyricColor())
            {
                DesktopSelectedLyricColorMode = SettingsManager.Settings.DesktopLyricUseCustomMainColor
                    ? LyricColorModeCustom
                    : LyricColorModeDefault;
                DesktopLyricColor = ParseColorOrDefault(
                    SettingsManager.Settings.DesktopLyricCustomMainColor,
                    Colors.White);
            }
            else
            {
                DesktopSelectedLyricColorMode = SettingsManager.Settings.DesktopLyricUseCustomTranslationColor
                    ? LyricColorModeCustom
                    : LyricColorModeDefault;
                DesktopLyricColor = ParseColorOrDefault(
                    SettingsManager.Settings.DesktopLyricCustomTranslationColor,
                    DefaultTranslationLyricColor);
            }
        }
        finally
        {
            _isInitializingLyricColorEditor = false;
        }

        OnPropertyChanged(nameof(IsDesktopLyricColorCustomMode));
    }

    private void LoadPlayPageLyricColorEditorFromSettings()
    {
        _isInitializingLyricColorEditor = true;
        try
        {
            if (IsEditingPlayPageMainLyricColor())
            {
                PlayPageSelectedLyricColorMode = SettingsManager.Settings.PlayPageLyricUseCustomMainColor
                    ? LyricColorModeCustom
                    : LyricColorModeDefault;
                PlayPageLyricColor = ParseColorOrDefault(
                    SettingsManager.Settings.PlayPageLyricCustomMainColor,
                    Colors.White);
            }
            else
            {
                PlayPageSelectedLyricColorMode = SettingsManager.Settings.PlayPageLyricUseCustomTranslationColor
                    ? LyricColorModeCustom
                    : LyricColorModeDefault;
                PlayPageLyricColor = ParseColorOrDefault(
                    SettingsManager.Settings.PlayPageLyricCustomTranslationColor,
                    DefaultTranslationLyricColor);
            }
        }
        finally
        {
            _isInitializingLyricColorEditor = false;
        }

        OnPropertyChanged(nameof(IsPlayPageLyricColorCustomMode));
    }

    private void LoadDesktopLyricFontEditorFromSettings()
    {
        _isInitializingLyricFontEditor = true;

        DesktopSelectedLyricFontMode = SettingsManager.Settings.DesktopLyricUseCustomFont
            ? LyricColorModeCustom
            : LyricColorModeDefault;
        DesktopSelectedLyricFontFamily = NormalizeFontName(SettingsManager.Settings.DesktopLyricCustomFontFamily);

        _isInitializingLyricFontEditor = false;
        OnPropertyChanged(nameof(IsDesktopLyricFontCustomMode));
    }

    private void LoadPlayPageLyricFontEditorFromSettings()
    {
        _isInitializingLyricFontEditor = true;

        PlayPageSelectedLyricFontMode = SettingsManager.Settings.PlayPageLyricUseCustomFont
            ? LyricColorModeCustom
            : LyricColorModeDefault;
        PlayPageSelectedLyricFontFamily = NormalizeFontName(SettingsManager.Settings.PlayPageLyricCustomFontFamily);

        _isInitializingLyricFontEditor = false;
        OnPropertyChanged(nameof(IsPlayPageLyricFontCustomMode));
    }

    private void LoadPlayPageLyricAlignmentFromSettings()
    {
        PlayPageSelectedLyricAlignment = FormatAlignment(SettingsManager.Settings.PlayPageLyricAlignment);
        PlayPageLyricFontSize = Math.Clamp(SettingsManager.Settings.PlayPageLyricFontSize, 18, 42);
    }

    private bool IsEditingDesktopMainLyricColor()
    {
        return DesktopSelectedLyricColorTarget == LyricTargetMain;
    }

    private bool IsEditingPlayPageMainLyricColor()
    {
        return PlayPageSelectedLyricColorTarget == LyricTargetMain;
    }

    private void SetDesktopTargetCustomEnabled(bool enabled)
    {
        if (IsEditingDesktopMainLyricColor())
            SettingsManager.Settings.DesktopLyricUseCustomMainColor = enabled;
        else
            SettingsManager.Settings.DesktopLyricUseCustomTranslationColor = enabled;
    }

    private void SetPlayPageTargetCustomEnabled(bool enabled)
    {
        if (IsEditingPlayPageMainLyricColor())
            SettingsManager.Settings.PlayPageLyricUseCustomMainColor = enabled;
        else
            SettingsManager.Settings.PlayPageLyricUseCustomTranslationColor = enabled;
    }

    private void SetDesktopTargetCustomColor(string normalizedHex)
    {
        if (IsEditingDesktopMainLyricColor())
            SettingsManager.Settings.DesktopLyricCustomMainColor = normalizedHex;
        else
            SettingsManager.Settings.DesktopLyricCustomTranslationColor = normalizedHex;
    }

    private void SetPlayPageTargetCustomColor(string normalizedHex)
    {
        if (IsEditingPlayPageMainLyricColor())
            SettingsManager.Settings.PlayPageLyricCustomMainColor = normalizedHex;
        else
            SettingsManager.Settings.PlayPageLyricCustomTranslationColor = normalizedHex;
    }

    private static string FormatColorHex(Color color)
    {
        return $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private void ScheduleColorSettingsSave()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            SettingsManager.Save();
            return;
        }

        if (_colorSettingsSaveTimer == null)
        {
            _colorSettingsSaveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            _colorSettingsSaveTimer.Tick += (_, _) =>
            {
                _colorSettingsSaveTimer.Stop();
                SettingsManager.Save();
            };
        }

        _colorSettingsSaveTimer.Stop();
        _colorSettingsSaveTimer.Start();
    }

    private string? NormalizeFontName(string? fontName)
    {
        return AppFontService.NormalizeSystemFontName(fontName, LyricFontFamilyOptions);
    }

    private static Color ParseColorOrDefault(string? colorText, Color fallback)
    {
        return Color.TryParse(colorText, out var parsed) ? parsed : fallback;
    }

    private void NotifyUiPreferencesChanged()
    {
        _uiPreferencesState.RefreshFromSettings();
    }

    private static LyricAlignmentOption ParseAlignment(string? alignment)
    {
        return alignment switch
        {
            LyricAlignmentLeft => LyricAlignmentOption.Left,
            LyricAlignmentRight => LyricAlignmentOption.Right,
            _ => LyricAlignmentOption.Center
        };
    }

    private static string FormatAlignment(LyricAlignmentOption alignment)
    {
        return alignment switch
        {
            LyricAlignmentOption.Left => LyricAlignmentLeft,
            LyricAlignmentOption.Right => LyricAlignmentRight,
            _ => LyricAlignmentCenter
        };
    }

    private string GetDefaultTaskbarFontFamily()
    {
        return NormalizeFontName(DefaultTaskbarFontFamily)
               ?? (LyricFontFamilyOptions.Length > 0 ? LyricFontFamilyOptions[0] : DefaultTaskbarFontFamily);
    }

    partial void OnSelectedSettingsSectionChanged(string value)
    {
        CancelShortcutRecording();
        var category = Array.Find(Categories, c => c.Id == value);
        if (category != null && SelectedCategory != category) SelectedCategory = category;
        OnPropertyChanged(nameof(IsAppearanceSection));
        OnPropertyChanged(nameof(ScrollKey));
        OnPropertyChanged(nameof(IsGeneralSection));
        OnPropertyChanged(nameof(IsPlaybackSection));
        OnPropertyChanged(nameof(IsShortcutsSection));
        OnPropertyChanged(nameof(IsLyricsSection));
        OnPropertyChanged(nameof(IsUpdateSection));
        OnPropertyChanged(nameof(IsAccountSection));

        if (value == SettingsSectionUpdate)
            _ = LoadReleaseNotesAsync();
    }

    partial void OnIsLoadingReleaseNotesChanged(bool value)
    {
        OnPropertyChanged(nameof(IsReleaseNotesStatusVisible));
    }

    partial void OnSelectedAppFontFamilyChanged(string value)
    {

        if (_isApplyingSettingsSnapshot)
            return;

        var normalized = AppFontService.NormalizeGlobalFontSelection(value, LyricFontFamilyOptions);
        var formatted = string.IsNullOrWhiteSpace(normalized)
            ? AppFontService.SystemDefaultOption
            : normalized;

        if (!string.Equals(value, formatted, StringComparison.Ordinal))
        {
            _isApplyingSettingsSnapshot = true;
            SelectedAppFontFamily = formatted;
            _isApplyingSettingsSnapshot = false;
            return;
        }

        SettingsManager.Settings.GlobalFontFamily = normalized;
        SettingsManager.Save();
        AppFontService.ApplyGlobalFont();
        NotifyUiPreferencesChanged();
    }

    private async Task LoadReleaseNotesAsync(bool forceRefresh = false)
    {
        if (IsLoadingReleaseNotes)
            return;

        if (!forceRefresh && RecentReleaseNotes.Count > 0)
            return;

        IsLoadingReleaseNotes = true;
        ReleaseNotesStatus = "正在加载最近版本发布说明...";

        try
        {
            var releases = await _releaseService.GetRecentReleasesAsync(5);
            var currentVersion = GetCurrentVersion();
            var assignedLatest = false;

            RecentReleaseNotes.Clear();
            for (var i = 0; i < releases.Count; i++)
            {
                var release = releases[i];
                var isLatest = !assignedLatest && !release.IsPrerelease;
                if (isLatest)
                    assignedLatest = true;

                var isCurrent = ReleaseNoteItemViewModel.IsVersionMatch(release.TagName, currentVersion);
                RecentReleaseNotes.Add(new ReleaseNoteItemViewModel(
                    release,
                    OpenUrl,
                    isLatest: isLatest,
                    isCurrentVersion: isCurrent,
                    index: i));
            }

            ReleaseNotesStatus = RecentReleaseNotes.Count == 0
                ? "暂时没有获取到发布说明，可前往 Releases 页面查看。"
                : string.Empty;
        }
        finally
        {
            IsLoadingReleaseNotes = false;
            OnPropertyChanged(nameof(HasReleaseNotes));
            OnPropertyChanged(nameof(IsReleaseNotesStatusVisible));
        }
    }

    private static string GetCurrentVersion()
    {
        var version = Assembly.GetEntryAssembly()?.GetName().Version
                      ?? Assembly.GetExecutingAssembly().GetName().Version;

        return version == null
            ? "未知"
            : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static void OpenUrl(string url)
    {
        OpenPath(url);
    }

    private static void OpenPath(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch
        {
            // Browser launch is a convenience action; keep this page usable if the OS blocks it.
        }
    }

    [RelayCommand]
    private void BeginShortcutRecording(GlobalShortcutItemViewModel? item)
    {
        if (item == null)
            return;

        StopRecording(false);
        item.IsRecording = true;
        item.SetInfo("按下新的快捷键，Esc 取消。");
    }

    [RelayCommand]
    private void CaptureShortcutKey(InteractionBehaviors.KeyDownCommandContext? context)
    {
        if (context?.Parameter is not GlobalShortcutItemViewModel item || !item.IsRecording)
            return;

        var args = context.EventArgs;
        args.Handled = true;
        if (args.Key == Key.Escape)
        {
            item.IsRecording = false;
            item.ClearStatus();
            RefreshShortcutTexts();
            return;
        }

        if (GlobalShortcutParser.IsModifierOnlyKey(args.Key))
        {
            var modifierText = GlobalShortcutParser.FormatModifiers(args.KeyModifiers);
            item.SetInfo(string.IsNullOrWhiteSpace(modifierText)
                ? "按下修饰键后继续输入主键。"
                : $"继续按下主键... 当前: {modifierText}");
            item.ShortcutText = string.IsNullOrWhiteSpace(modifierText)
                ? "按下快捷键..."
                : $"{modifierText}+...";
            return;
        }

        if (!GlobalShortcutParser.TryCreateFromKeyEvent(args, out var gesture, out var error))
        {
            item.IsRecording = false;
            item.SetError(error);
            RefreshShortcutTexts();
            return;
        }

        var gestureText = GlobalShortcutParser.Format(gesture);
        var conflict = ShortcutItems.AsValueEnumerable().FirstOrDefault(x =>
            x != item &&
            string.Equals(
                GlobalShortcutParser.NormalizeText(SettingsManager.Settings.GlobalShortcuts.GetShortcut(x.Action)),
                gestureText, StringComparison.Ordinal));
        if (conflict != null)
        {
            item.IsRecording = false;
            item.SetError($"与“{conflict.DisplayName}”冲突。");
            RefreshShortcutTexts();
            return;
        }

        var candidate = BuildShortcutSettingsSnapshot();
        candidate.SetShortcut(item.Action, gestureText);
        var applyResult = _globalShortcutService.TryApplySettings(candidate);
        item.IsRecording = false;
        if (!applyResult.Success)
        {
            item.SetError(applyResult.Results.TryGetValue(item.Action, out var result)
                ? result.ErrorMessage
                : "保存失败。");
            RefreshShortcutTexts();
            ApplyRegistrationResults(_globalShortcutService.CurrentResults);
            return;
        }

        SettingsManager.Settings.GlobalShortcuts = candidate;
        SettingsManager.Save();
        RefreshShortcutTexts();
        ApplyRegistrationResults(applyResult.Results);
    }

    [RelayCommand]
    private void ClearShortcut(GlobalShortcutItemViewModel? item)
    {
        if (item == null)
            return;

        var candidate = BuildShortcutSettingsSnapshot();
        candidate.SetShortcut(item.Action, null);
        var applyResult = _globalShortcutService.TryApplySettings(candidate);
        if (!applyResult.Success)
        {
            item.SetError(applyResult.Results.TryGetValue(item.Action, out var result)
                ? result.ErrorMessage
                : "清空失败。");
            return;
        }

        SettingsManager.Settings.GlobalShortcuts = candidate;
        SettingsManager.Save();
        RefreshShortcutTexts();
        ApplyRegistrationResults(applyResult.Results);
    }

    private void RefreshShortcutTexts()
    {
        foreach (var item in ShortcutItems)
        {
            if (item.IsRecording)
                continue;

            item.ApplyShortcutText(GlobalShortcutParser.NormalizeText(
                SettingsManager.Settings.GlobalShortcuts.GetShortcut(item.Action)));
        }
    }

    private void ApplyRegistrationResults(
        IReadOnlyDictionary<GlobalShortcutAction, GlobalShortcutRegistrationResult> results)
    {
        foreach (var item in ShortcutItems)
        {
            if (item.IsRecording)
                continue;

            if (!results.TryGetValue(item.Action, out var result))
            {
                item.ClearStatus();
                continue;
            }

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                item.SetError(result.ErrorMessage);
                continue;
            }

            item.ClearStatus();
        }
    }

    private void StopRecording(bool clearStatus)
    {
        foreach (var shortcutItem in ShortcutItems)
        {
            shortcutItem.IsRecording = false;
            if (clearStatus)
                shortcutItem.ClearStatus();
        }
    }

    private GlobalShortcutSettings BuildShortcutSettingsSnapshot()
    {
        var snapshot = SettingsManager.Settings.GlobalShortcuts.Clone();
        snapshot.EnableGlobalShortcuts = EnableGlobalShortcuts;
        return snapshot;
    }

    private void LoadCustomDailyRecommendFromSettings()
    {
        var cfg = SettingsManager.Settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        IsCustomDailyLabVisible = cfg.LabUnlocked;
        MultiPlatformDailyEnabled = cfg.IsLocalActive;
        CustomDailyRecommendEnabled = cfg.IsRemoteActive;
        CustomDailyRecommendUrl = cfg.Url ?? string.Empty;
        CustomDailyRecommendToken = cfg.BearerToken ?? string.Empty;
        SelectedCustomDailyRecommendSource = DailyRecommendSourceOption.Find(cfg.DefaultSource);
        LocalDailyBinding.RefreshStatuses();
    }

    [RelayCommand]
    private void TapVersionPill()
    {
        if (IsCustomDailyLabVisible)
        {
            LabUnlockHint = "实验室入口已解锁，可在「通用」设置底部查看。";
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastVersionTapAt > TimeSpan.FromSeconds(2.5))
            _versionTapCount = 0;

        _lastVersionTapAt = now;
        _versionTapCount++;

        const int requiredTaps = 5;
        if (_versionTapCount < 3)
            return;

        if (_versionTapCount < requiredTaps)
        {
            LabUnlockHint = $"再点击 {requiredTaps - _versionTapCount} 次解锁实验室入口";
            return;
        }

        _versionTapCount = 0;
        var cfg = SettingsManager.Settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        cfg.LabUnlocked = true;
        SettingsManager.Save();
        IsCustomDailyLabVisible = true;
        LabUnlockHint = "已解锁实验室入口：前往「通用」设置底部配置自定义每日推荐。";
    }

    [RelayCommand]
    private void HideCustomDailyLab()
    {
        var cfg = SettingsManager.Settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        cfg.LabUnlocked = false;
        SettingsManager.Save();
        IsCustomDailyLabVisible = false;
        LabUnlockHint = string.Empty;
    }

    partial void OnMultiPlatformDailyEnabledChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot || _isUpdatingDailyModeToggle)
            return;

        var cfg = SettingsManager.Settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        var wasRemoteActive = cfg.IsRemoteActive;

        _isUpdatingDailyModeToggle = true;
        try
        {
            if (value)
            {
                cfg.Enabled = true;
                cfg.Mode = CustomDailyRecommendSettings.ModeLocal;
                CustomDailyRecommendEnabled = false;
                LocalDailyBinding.RefreshStatuses();
            }
            else
            {
                LocalDailyBinding.CancelQr();
                LocalDailyBinding.CancelPaste();
                if (cfg.IsLocalMode)
                    cfg.Enabled = false;
            }
        }
        finally
        {
            _isUpdatingDailyModeToggle = false;
        }

        SettingsManager.Save();
        _messenger.Send(new CustomDailyRecommendSettingsChangedEvent());

        if (value && wasRemoteActive)
        {
            _toastManager.CreateToast()
                .OfType(Avalonia.Controls.Notifications.NotificationType.Information)
                .WithTitle("已开启多平台每日推荐，已自动关闭实验室推荐源")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
        }
    }

    partial void OnCustomDailyRecommendEnabledChanged(bool value)
    {
        if (_isApplyingSettingsSnapshot || _isUpdatingDailyModeToggle)
            return;

        var cfg = SettingsManager.Settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        var wasLocalActive = cfg.IsLocalActive;

        _isUpdatingDailyModeToggle = true;
        try
        {
            if (value)
            {
                LocalDailyBinding.CancelQr();
                LocalDailyBinding.CancelPaste();
                cfg.Enabled = true;
                cfg.Mode = CustomDailyRecommendSettings.ModeRemote;
                MultiPlatformDailyEnabled = false;
            }
            else if (!cfg.IsLocalMode)
            {
                cfg.Enabled = false;
            }
        }
        finally
        {
            _isUpdatingDailyModeToggle = false;
        }

        SettingsManager.Save();
        _messenger.Send(new CustomDailyRecommendSettingsChangedEvent());

        if (value && wasLocalActive)
        {
            _toastManager.CreateToast()
                .OfType(Avalonia.Controls.Notifications.NotificationType.Information)
                .WithTitle("已开启自定义推荐源，已自动关闭多平台每日推荐")
                .Dismiss().After(TimeSpan.FromSeconds(3))
                .Queue();
        }
    }

    partial void OnSelectedCustomDailyRecommendSourceChanged(DailyRecommendSourceOption value)
    {
        if (_isApplyingSettingsSnapshot || value is null)
            return;

        SettingsManager.Settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        SettingsManager.Settings.CustomDailyRecommend.DefaultSource = CustomDailyRecommendClient.NormalizeSource(value.Key);
        SettingsManager.Save();
        _messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
    }

    [RelayCommand]
    private void SaveCustomDailyRecommendSettings()
    {
        var url = CustomDailyRecommendUrl?.Trim() ?? string.Empty;
        var token = CustomDailyRecommendToken?.Trim() ?? string.Empty;
        var sourceKey = CustomDailyRecommendClient.NormalizeSource(SelectedCustomDailyRecommendSource?.Key);

        if (CustomDailyRecommendEnabled && !string.IsNullOrWhiteSpace(url))
        {
            try
            {
                _ = CustomDailyRecommendClient.BuildRequestUri(url, sourceKey);
            }
            catch (ArgumentException ex)
            {
                CustomDailyRecommendStatus = ex.Message;
                return;
            }
        }

        CustomDailyRecommendUrl = url;
        CustomDailyRecommendToken = token;

        var cfg = SettingsManager.Settings.CustomDailyRecommend ??= new CustomDailyRecommendSettings();
        if (CustomDailyRecommendEnabled)
        {
            cfg.Enabled = true;
            cfg.Mode = CustomDailyRecommendSettings.ModeRemote;
        }
        else if (!cfg.IsLocalMode)
        {
            cfg.Enabled = false;
        }
        cfg.Url = url;
        cfg.BearerToken = token;
        cfg.DefaultSource = sourceKey;
        SettingsManager.Save();
        _messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
        CustomDailyRecommendStatus = "已保存并应用到每日推荐。";
    }

    [RelayCommand]
    private async Task TestCustomDailyRecommendAsync()
    {
        if (IsTestingCustomDailyRecommend)
            return;

        var url = CustomDailyRecommendUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            CustomDailyRecommendStatus = "请先填写自定义日推服务地址。";
            return;
        }

        IsTestingCustomDailyRecommend = true;
        CustomDailyRecommendStatus = "正在测试连接...";
        try
        {
            var sourceKey = CustomDailyRecommendClient.NormalizeSource(SelectedCustomDailyRecommendSource?.Key);
            var probeSource = sourceKey == "kugou" ? "all" : sourceKey;
            var response = await _customDailyRecommendClient.FetchAsync(
                new CustomDailyRecommendOptions(url, CustomDailyRecommendToken?.Trim(), probeSource, TimeSpan.FromSeconds(10)));

            var count = response?.Songs.Count ?? 0;
            if (count == 0)
            {
                CustomDailyRecommendStatus = $"连接成功，但返回歌曲数为 0（{response?.SubTitle ?? "请先在服务端控制台同步数据"}）。";
            }
            else
            {
                var subtitle = string.IsNullOrWhiteSpace(response?.SubTitle) ? string.Empty : $"（{response.SubTitle}）";
                CustomDailyRecommendStatus = $"连接成功：获取到 {count} 首推荐歌曲{subtitle}";
            }
        }
        catch (Exception ex)
        {
            CustomDailyRecommendStatus = $"连接失败：{ex.Message}";
        }
        finally
        {
            IsTestingCustomDailyRecommend = false;
        }
    }
}
