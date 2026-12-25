using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Mobile.Services;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.ViewModels;

public sealed partial class MobileProfileViewModel(
    MobileNavigationService navigation, ILoginDialogService loginDialog, IKugouDialogManager dialogs, LoginClient loginClient,
    KgSessionManager session, IMessenger messenger, LoginViewModel login, HistoryViewModel history, EqSettingsViewModel equalizer,
    UserCloudViewModel cloud, LocalMusicLibraryViewModel local, MobileSettingsViewModel settings) : PageViewModelBase
{
    public override string DisplayName => "我的";
    public override string Icon => "";
    public LoginViewModel Login { get; } = login;
    public HistoryViewModel History { get; } = history;
    public EqSettingsViewModel Equalizer { get; } = equalizer;
    public UserCloudViewModel Cloud { get; } = cloud;
    public LocalMusicLibraryViewModel LocalMusic { get; } = local;
    public MobileSettingsViewModel Settings { get; } = settings;

    [ObservableProperty] public partial bool IsLoggedIn { get; set; }
    [ObservableProperty] public partial bool IsVip { get; private set; }
    [ObservableProperty] public partial string UserName { get; set; } = "未登录";
    [ObservableProperty] public partial string? UserAvatar { get; set; }

    // The timeline includes day headers and can repeat a track on different days.
    internal SongItem[] GetRecentSongs() => History.TimelineItems
        .OfType<HistorySongRowItem>()
        .Where(row => !string.IsNullOrWhiteSpace(row.Song.Hash) ||
                      !string.IsNullOrWhiteSpace(row.Song.LocalFilePath) ||
                      !string.IsNullOrWhiteSpace(row.Song.RemoteUrl))
        .DistinctBy(row => row.SongKey)
        .Take(3)
        .Select(row => row.Song)
        .ToArray();

    internal async Task<SongItem[]> GetRecentSongsAsync(int maxCount = 12)
    {
        var loaded = GetRecentSongs();
        if (loaded.Length > 0)
            return loaded;

        return await History.LoadRecentPlayableSongsAsync(maxCount);
    }

    internal HistoryArtistRow[] GetTopArtistsPreview() => History.VisibleTopArtists
        .Take(3)
        .ToArray();

    [RelayCommand]
    private void SelectAccent(AccentOption? option)
    {
        if (option is not null)
            Settings.SelectedAccent = option;
    }

    // The tab deck keeps views alive. Only the foreground page should drive history refreshes.
    internal void UpdateHistoryActivity()
    {
        if (navigation.CurrentPage == this || navigation.CurrentPage == History)
            History.Activate();
        else
            History.Deactivate();
    }

    internal void SetAccount(bool loggedIn, UserProfileSnapshot? account)
    {
        var changed = IsLoggedIn != loggedIn;
        IsLoggedIn = loggedIn;
        IsVip = loggedIn && int.TryParse(session.Session.VipType, out var vipType) && vipType > 0;
        UserName = account?.UserName ?? (loggedIn ? "已登录" : "未登录");
        UserAvatar = account?.UserAvatar;
        if (changed)
            UpdateHistoryActivity();
    }

    [RelayCommand] private void OpenLogin() => loginDialog.ShowLoginDialog(Login);
    [RelayCommand] private void OpenHistory() => navigation.PushPage(History);
    [RelayCommand] private void OpenEqualizer() => navigation.PushPage(Equalizer);
    [RelayCommand] private void OpenCloud() => navigation.PushPage(Cloud);
    [RelayCommand] private void OpenLocalMusic() => navigation.PushPage(LocalMusic);
    [RelayCommand] private void OpenSettings() => navigation.PushPage(Settings);

    [RelayCommand]
    private async Task LogoutAsync()
    {
        var confirmed = await dialogs.ConfirmDestructiveAsync(
            "退出当前账户？",
            "退出后可重新登录，本地音乐记录和个人设置会保留。",
            "退出登录");
        if (!confirmed)
            return;

        loginClient.LogOutAsync();
        messenger.Send(new AuthStateChangedEvent(false));
    }
}
