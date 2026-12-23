using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.Services;
using SimpleAudio;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class SettingViewModel
{
    private bool _isRefreshingAsioOutput;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOutputDeviceSelectionVisible), nameof(CanChangeAsioOutput), nameof(CanOpenAsioControlPanel))]
    public partial bool EnableAsioOutput { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeAsioOutput), nameof(CanOpenAsioControlPanel))]
    public partial bool IsChangingAsioOutput { get; set; }

    [ObservableProperty]
    public partial AsioOutputDevice? SelectedAsioDevice { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeAsioOutput))]
    public partial IReadOnlyList<AsioOutputDevice> AsioDeviceOptions { get; set; } = [];

    [ObservableProperty]
    public partial string AsioOutputStatus { get; set; } = string.Empty;

    public bool IsAsioOutputVisible => _asioOutputService.IsSupported;

    public bool CanChangeAsioOutput => !IsChangingAsioOutput && (EnableAsioOutput || AsioDeviceOptions.Count > 0);

    public bool CanOpenAsioControlPanel => EnableAsioOutput && !IsChangingAsioOutput;

    partial void OnEnableAsioOutputChanged(bool value)
    {
        if (!_isRefreshingAsioOutput)
            _ = ApplyAsioOutputAsync(value ? SelectedAsioDevice?.Key : null);
    }

    partial void OnSelectedAsioDeviceChanged(AsioOutputDevice? value)
    {
        if (_isRefreshingAsioOutput || IsChangingAsioOutput || value == null)
            return;

        if (EnableAsioOutput)
        {
            _ = ApplyAsioOutputAsync(value.Key);
            return;
        }

        SettingsManager.Settings.AsioOutputDeviceKey = value.Key;
        SettingsManager.Save();
    }

    [RelayCommand]
    private void RefreshAsioDevices()
    {
        if (!IsAsioOutputVisible)
            return;

        var activeDeviceKey = _asioOutputService.ActiveDeviceKey;
        var savedDeviceKey = SettingsManager.Settings.AsioOutputDeviceKey;
        _isRefreshingAsioOutput = true;
        try
        {
            AsioDeviceOptions = _asioOutputService.GetDevices(out var error);
            SelectedAsioDevice = AsioDeviceOptions.FirstOrDefault(device => device.Key == (activeDeviceKey ?? savedDeviceKey))
                                 ?? AsioDeviceOptions.FirstOrDefault();
            EnableAsioOutput = activeDeviceKey != null;
            AsioOutputStatus = error ?? (AsioDeviceOptions.Count == 0
                ? "未检测到 ASIO 驱动。"
                : SettingsManager.Settings.EnableAsioOutput && !EnableAsioOutput
                    ? "保存的 ASIO 输出不可用，当前使用系统输出。"
                    : "通过所选驱动的前两个输出通道播放。");
        }
        finally
        {
            _isRefreshingAsioOutput = false;
        }
    }

    [RelayCommand]
    private async Task OpenAsioControlPanelAsync()
    {
        if (!IsAsioOutputVisible)
            return;

        var error = await _asioOutputService.OpenControlPanelAsync();
        if (error != null)
            AsioOutputStatus = error;
    }

    private async Task ApplyAsioOutputAsync(string? deviceKey)
    {
        if (!IsAsioOutputVisible || IsChangingAsioOutput)
            return;

        IsChangingAsioOutput = true;
        AsioOutputStatus = "正在切换音频输出…";
        try
        {
            var error = await _asioOutputService.ChangeOutputAsync(Player, deviceKey);
            var activeKey = _asioOutputService.ActiveDeviceKey;
            SettingsManager.Settings.EnableAsioOutput = activeKey != null;
            if (error == null && activeKey != null)
                SettingsManager.Settings.AsioOutputDeviceKey = activeKey;

            SettingsManager.Save();
            RefreshAsioDevices();
            if (error != null)
                AsioOutputStatus = error;

            RefreshDeviceChannelSummary();
        }
        finally
        {
            IsChangingAsioOutput = false;
        }
    }

    private async Task ResetAsioOutputSafelyAsync()
    {
        try
        {
            await ApplyAsioOutputAsync(null);
        }
        catch (Exception ex)
        {
            AsioOutputStatus = $"切回系统输出失败：{ex.Message}";
        }
    }
}
