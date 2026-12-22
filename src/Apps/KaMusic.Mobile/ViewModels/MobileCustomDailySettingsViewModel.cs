using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Mobile.Services;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KaMusic.Core.Recommendations;

namespace KaMusic.Mobile.ViewModels;

public sealed partial class MobileCustomDailySettingsViewModel(
    MobileNavigationService navigation, CustomDailyRecommendClient customDailyRecommendClient,
    IMessenger messenger, IKugouToastManager toasts) : PageViewModelBase
{
    private bool _loading;
    private string _storedBearerToken = string.Empty;
    private static CustomDailyRecommendSettings Config => SettingsManager.Settings.CustomDailyRecommend ??= new();

    internal event Action? SettingsSaved;

    public override string DisplayName => "自定义每日推荐";
    public override string Icon => "";
    public DailyRecommendSourceOption[] AvailableCustomDailyRecommendSources => DailyRecommendSourceOption.All;

    [ObservableProperty] public partial bool CustomDailyRecommendEnabled { get; set; }
    [ObservableProperty] public partial string CustomDailyRecommendUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial DailyRecommendSourceOption SelectedCustomDailyRecommendSource { get; set; } = DailyRecommendSourceOption.All[0];
    [ObservableProperty] public partial bool IsTestingCustomDailyRecommend { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomDailyRecommendStatus))]
    public partial string CustomDailyRecommendStatus { get; private set; } = string.Empty;

    public bool HasCustomDailyRecommendStatus => !string.IsNullOrWhiteSpace(CustomDailyRecommendStatus);

    internal void LoadFromSettings()
    {
        var cfg = Config;
        _loading = true;
        try
        {
            CustomDailyRecommendEnabled = cfg.IsRemoteActive;
            CustomDailyRecommendUrl = cfg.Url ?? string.Empty;
            _storedBearerToken = cfg.BearerToken ?? string.Empty;
            SelectedCustomDailyRecommendSource = DailyRecommendSourceOption.Find(cfg.DefaultSource);
            CustomDailyRecommendStatus = string.Empty;
        }
        finally
        {
            _loading = false;
        }
    }

    partial void OnCustomDailyRecommendEnabledChanged(bool value)
    {
        if (_loading)
            return;

        var cfg = Config;
        var wasLocalActive = cfg.IsLocalActive;
        if (value)
        {
            cfg.Enabled = true;
            cfg.Mode = CustomDailyRecommendSettings.ModeRemote;
        }
        else if (!cfg.IsLocalMode)
        {
            cfg.Enabled = false;
        }

        SaveAndApply();

        if (value && wasLocalActive)
        {
            toasts.CreateToast().OfType(NotificationType.Information)
                .WithTitle("已开启自定义推荐源，已自动关闭多平台每日推荐")
                .Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
        }
    }

    partial void OnSelectedCustomDailyRecommendSourceChanged(DailyRecommendSourceOption value)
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
        messenger.Send(new CustomDailyRecommendSettingsChangedEvent());
    }

    [RelayCommand]
    private void SaveCustomDailyRecommendSettings()
    {
        var url = CustomDailyRecommendUrl?.Trim() ?? string.Empty;
        var sourceKey = CustomDailyRecommendClient.NormalizeSource(SelectedCustomDailyRecommendSource?.Key);
        if (CustomDailyRecommendEnabled && url.Length > 0)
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
        var cfg = Config;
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
        cfg.DefaultSource = sourceKey;
        SaveAndApply();
        CustomDailyRecommendStatus = "已保存并应用到每日推荐。";
        toasts.CreateToast().OfType(NotificationType.Success).WithTitle(CustomDailyRecommendStatus)
            .Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
    }

    [RelayCommand]
    private async Task TestCustomDailyRecommendAsync()
    {
        var url = CustomDailyRecommendUrl?.Trim() ?? string.Empty;
        if (url.Length == 0)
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
            var response = await customDailyRecommendClient.FetchAsync(
                new CustomDailyRecommendOptions(url, _storedBearerToken, probeSource, TimeSpan.FromSeconds(10)));
            var count = response?.Songs.Count ?? 0;
            if (count == 0)
            {
                CustomDailyRecommendStatus = $"连接成功，但返回歌曲数为 0（{response?.SubTitle ?? "请先在订阅源同步数据"}）。";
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

    [RelayCommand]
    private void HideCustomDailyLab()
    {
        Config.LabUnlocked = false;
        SettingsManager.Save();
        SettingsSaved?.Invoke();
        navigation.GoBack();
    }
}
