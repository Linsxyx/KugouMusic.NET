using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KaMusic.Core.Recommendations;

namespace KaMusic.Mobile.ViewModels;

public sealed partial class MobileMultiPlatformDailyViewModel : PageViewModelBase
{
    private readonly IMessenger _messenger;
    private readonly IKugouToastManager _toasts;
    private bool _loading;
    private static CustomDailyRecommendSettings Config => SettingsManager.Settings.CustomDailyRecommend ??= new();

    internal event Action? SettingsSaved;

    public MobileMultiPlatformDailyViewModel(
        LocalDailyRecommendService localDailyRecommendService,
        IMessenger messenger,
        IKugouToastManager toasts)
    {
        _messenger = messenger;
        _toasts = toasts;
        LocalDailyBinding = new LocalDailyBindingController(
            localDailyRecommendService,
            notify: (msg, type) => _toasts.CreateToast().OfType(type).WithTitle(msg).Dismiss().After(TimeSpan.FromSeconds(3)).Queue(),
            onBindingChanged: () =>
            {
                SettingsSaved?.Invoke();
                _messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
            });
    }

    public override string DisplayName => "多平台每日推荐";
    public override string Icon => "";
    public DailyRecommendSourceOption[] AvailableSources => DailyRecommendSourceOption.All;
    public LocalDailyBindingController LocalDailyBinding { get; }

    [ObservableProperty] public partial bool MultiPlatformDailyEnabled { get; set; }
    [ObservableProperty] public partial DailyRecommendSourceOption SelectedSource { get; set; } = DailyRecommendSourceOption.All[0];

    internal void LoadFromSettings()
    {
        var cfg = Config;
        _loading = true;
        try
        {
            MultiPlatformDailyEnabled = cfg.IsLocalActive;
            SelectedSource = DailyRecommendSourceOption.Find(cfg.DefaultSource);
            LocalDailyBinding.CancelQr();
            LocalDailyBinding.CancelPaste();
            LocalDailyBinding.RefreshStatuses();
        }
        finally
        {
            _loading = false;
        }
    }

    internal void StopQrPolling()
    {
        LocalDailyBinding.CancelQr();
        LocalDailyBinding.CancelPaste();
    }

    partial void OnMultiPlatformDailyEnabledChanged(bool value)
    {
        if (_loading)
            return;

        var cfg = Config;
        var wasRemoteActive = cfg.IsRemoteActive;
        if (value)
        {
            cfg.Enabled = true;
            cfg.Mode = CustomDailyRecommendSettings.ModeLocal;
            LocalDailyBinding.RefreshStatuses();
        }
        else
        {
            LocalDailyBinding.CancelQr();
            LocalDailyBinding.CancelPaste();
            if (cfg.IsLocalMode)
                cfg.Enabled = false;
        }

        SaveAndApply();

        if (value && wasRemoteActive)
        {
            _toasts.CreateToast().OfType(NotificationType.Information)
                .WithTitle("已开启多平台每日推荐，已自动关闭实验室推荐源")
                .Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
        }
    }

    partial void OnSelectedSourceChanged(DailyRecommendSourceOption value)
    {
        if (_loading || value is null)
            return;

        Config.DefaultSource = CustomDailyRecommendClient.NormalizeSource(value.Key);
        SaveAndApply();
    }

    private void SaveAndApply()
    {
        SettingsManager.Save();
        SettingsSaved?.Invoke();
        _messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
    }
}
