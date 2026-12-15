using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Mobile.Services;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.ViewModels;

public sealed partial class MobileProfileViewModel(
    MobileNavigationService navigation, ILoginDialogService loginDialog, LoginClient loginClient,
    IMessenger messenger, LoginViewModel login, HistoryViewModel history, EqSettingsViewModel equalizer,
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
    [ObservableProperty] public partial string UserName { get; set; } = "未登录";
    [ObservableProperty] public partial string? UserAvatar { get; set; }

    internal void SetAccount(bool loggedIn, UserProfileSnapshot? account)
    {
        IsLoggedIn = loggedIn;
        UserName = account?.UserName ?? (loggedIn ? "已登录" : "未登录");
        UserAvatar = account?.UserAvatar;
    }

    [RelayCommand] private void OpenLogin() => loginDialog.ShowLoginDialog(Login);
    [RelayCommand] private void OpenHistory() => navigation.PushPage(History);
    [RelayCommand] private void OpenEqualizer() => navigation.PushPage(Equalizer);
    [RelayCommand] private void OpenCloud() => navigation.PushPage(Cloud);
    [RelayCommand] private void OpenLocalMusic() => navigation.PushPage(LocalMusic);
    [RelayCommand] private void OpenSettings() => navigation.PushPage(Settings);

    [RelayCommand]
    private void Logout()
    {
        loginClient.LogOutAsync();
        messenger.Send(new AuthStateChangedEvent(false));
    }
}
