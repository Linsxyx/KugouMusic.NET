using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Core.Radio;
using KugouAvaloniaPlayer.Models;

namespace KugouAvaloniaPlayer.ViewModels;

/// <summary>
///     私人 FM 与首页心动模式兼容转发层，保持现有桌面端/移动端 AXAML 绑定与测试契约不变，
///     实际状态与命令全部托管于 <see cref="PersonalFm" />。
/// </summary>
public partial class DailyRecommendViewModel
{
    public AvaloniaList<SongItem> PersonalFmSongs => PersonalFm.PersonalFmSongs;
    public AvaloniaList<SongItem> HomeHeartbeatSongs => PersonalFm.HomeHeartbeatSongs;
    public PersonalFmSongPoolOption[] FmSongPoolOptions => PersonalFm.FmSongPoolOptions;

    public SongItem? CurrentFmPreviewSong
    {
        get => PersonalFm.CurrentFmPreviewSong;
        set => PersonalFm.CurrentFmPreviewSong = value;
    }

    public bool IsFmActive
    {
        get => PersonalFm.IsFmActive;
        set => PersonalFm.IsFmActive = value;
    }

    public bool IsFmLoading
    {
        get => PersonalFm.IsFmLoading;
        set => PersonalFm.IsFmLoading = value;
    }

    public SongItem? HomeHeartbeatPreviewSong
    {
        get => PersonalFm.HomeHeartbeatPreviewSong;
        set => PersonalFm.HomeHeartbeatPreviewSong = value;
    }

    public bool IsHomeHeartbeatActive
    {
        get => PersonalFm.IsHomeHeartbeatActive;
        set => PersonalFm.IsHomeHeartbeatActive = value;
    }

    public bool IsHomeHeartbeatLoading
    {
        get => PersonalFm.IsHomeHeartbeatLoading;
        set => PersonalFm.IsHomeHeartbeatLoading = value;
    }

    public PersonalFmMode SelectedFmMode
    {
        get => PersonalFm.SelectedFmMode;
        set => PersonalFm.SelectedFmMode = value;
    }

    public PersonalFmSongPoolId SelectedFmSongPoolId
    {
        get => PersonalFm.SelectedFmSongPoolId;
        set => PersonalFm.SelectedFmSongPoolId = value;
    }

    public bool CanUsePersonalFm => PersonalFm.CanUsePersonalFm;
    public bool HasPersonalFmSongs => PersonalFm.HasPersonalFmSongs;
    public bool ShowFmLoginState => PersonalFm.ShowFmLoginState;
    public bool ShowFmEmptyState => PersonalFm.ShowFmEmptyState;
    public bool ShowFmSongs => PersonalFm.ShowFmSongs;
    public bool CanEditFmConfiguration => PersonalFm.CanEditFmConfiguration;
    public bool ShowFmControls => PersonalFm.ShowFmControls;
    public bool ShowCompactFmPreview => PersonalFm.ShowCompactFmPreview;
    public SongItem[] UpcomingFmSongs => PersonalFm.UpcomingFmSongs;
    public bool IsNeteaseBound => PersonalFm.IsNeteaseBound;
    public bool IsHeartbeatModeSelected => PersonalFm.IsHeartbeatModeSelected;
    public bool IsHomeHeartbeatMode => PersonalFm.IsHomeHeartbeatMode;
    public bool IsHomeHeartbeatPlaying => PersonalFm.IsHomeHeartbeatPlaying;
    public string HomeFmCardTitle => PersonalFm.HomeFmCardTitle;
    public string HomeFmCardTagline => PersonalFm.HomeFmCardTagline;
    public string? HomeFmPreviewCover => PersonalFm.HomeFmPreviewCover;
    public bool IsHomeFmCardPlaying => PersonalFm.IsHomeFmCardPlaying;
    public bool IsHomeFmCardLoading => PersonalFm.IsHomeFmCardLoading;
    public bool IsFmPlaying => PersonalFm.IsFmPlaying;
    public string FmCardTitle => PersonalFm.FmCardTitle;
    public string FmModeShortLabel => PersonalFm.FmModeShortLabel;
    public string FmSongPoolButtonText => PersonalFm.FmSongPoolButtonText;
    public string FmCardTagline => PersonalFm.FmCardTagline;
    public string FmDislikeTooltip => PersonalFm.FmDislikeTooltip;
    public string FmRefreshTooltip => PersonalFm.FmRefreshTooltip;
    public string FmCardSubtitle => PersonalFm.FmCardSubtitle;
    public string FmEmptyText => PersonalFm.FmEmptyText;
    public string FmActionHint => PersonalFm.FmActionHint;
    public string FmStatusCaption => PersonalFm.FmStatusCaption;
    public string CompactFmPreviewSongsText => PersonalFm.CompactFmPreviewSongsText;
    public string FmPlayIconPath => PersonalFm.FmPlayIconPath;

    public IAsyncRelayCommand LoadPersonalFmPreviewCommand => PersonalFm.LoadPersonalFmPreviewCommand;
    public IAsyncRelayCommand<PersonalFmMode> ChangePersonalFmModeCommand => PersonalFm.ChangePersonalFmModeCommand;
    public IAsyncRelayCommand<PersonalFmSongPoolId> ChangePersonalFmSongPoolCommand => PersonalFm.ChangePersonalFmSongPoolCommand;
    public IAsyncRelayCommand CyclePersonalFmModeCommand => PersonalFm.CyclePersonalFmModeCommand;
    public IAsyncRelayCommand TogglePersonalFmSongPoolCommand => PersonalFm.TogglePersonalFmSongPoolCommand;
    public IAsyncRelayCommand PlayPersonalFmCommand => PersonalFm.PlayPersonalFmCommand;
    public IAsyncRelayCommand PlayHomeFmCommand => PersonalFm.PlayHomeFmCommand;
    public IAsyncRelayCommand<SongItem?> SelectPersonalFmSongCommand => PersonalFm.SelectPersonalFmSongCommand;
    public IAsyncRelayCommand DislikePersonalFmCommand => PersonalFm.DislikePersonalFmCommand;
    public IAsyncRelayCommand RefreshPersonalFmCommand => PersonalFm.RefreshPersonalFmCommand;

    public Task<bool> StartOrResumeHomeHeartbeatAsync() => PersonalFm.StartOrResumeHomeHeartbeatAsync();
}
