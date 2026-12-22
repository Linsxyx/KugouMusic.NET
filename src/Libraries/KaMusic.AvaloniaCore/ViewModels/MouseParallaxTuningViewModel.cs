using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.ViewModels;

public sealed partial class MouseParallaxTuningViewModel : ObservableObject
{
    private readonly MouseParallaxSettings _settings;
    private readonly bool _isInitializing = true;

    public MouseParallaxTuningViewModel(MouseParallaxSettings settings)
    {
        _settings = settings;
        Normalize(_settings);
        Enabled = _settings.Enabled;
        MaxTilt = _settings.MaxTilt;
        Response = _settings.Response;
        OriginX = _settings.OriginX;
        OriginY = _settings.OriginY;
        _isInitializing = false;
    }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    public partial double MaxTilt { get; set; }

    [ObservableProperty]
    public partial double Response { get; set; }

    [ObservableProperty]
    public partial double OriginX { get; set; }

    [ObservableProperty]
    public partial double OriginY { get; set; }

    [RelayCommand]
    private void Reset()
    {
        Enabled = false;
        MaxTilt = 16;
        Response = 7.5;
        OriginX = 0.3;
        OriginY = 0.5;
    }

    partial void OnEnabledChanged(bool value)
    {
        _settings.Enabled = value;
        SaveChanges();
    }

    partial void OnMaxTiltChanged(double value)
    {
        var normalized = Math.Clamp(value, 0, 40);
        if (Math.Abs(normalized - value) > 1e-5)
        {
            MaxTilt = normalized;
            return;
        }

        _settings.MaxTilt = normalized;
        SaveChanges();
    }

    partial void OnResponseChanged(double value)
    {
        var normalized = Math.Clamp(value, 0.5, 20);
        if (Math.Abs(normalized - value) > 1e-5)
        {
            Response = normalized;
            return;
        }

        _settings.Response = normalized;
        SaveChanges();
    }

    partial void OnOriginXChanged(double value)
    {
        var normalized = Math.Clamp(value, 0, 1);
        if (Math.Abs(normalized - value) > 1e-5)
        {
            OriginX = normalized;
            return;
        }

        _settings.OriginX = normalized;
        SaveChanges();
    }

    partial void OnOriginYChanged(double value)
    {
        var normalized = Math.Clamp(value, 0, 1);
        if (Math.Abs(normalized - value) > 1e-5)
        {
            OriginY = normalized;
            return;
        }

        _settings.OriginY = normalized;
        SaveChanges();
    }

    private void SaveChanges()
    {
        if (!_isInitializing)
            SettingsManager.Save();
    }

    private static void Normalize(MouseParallaxSettings settings)
    {
        var original = (settings.MaxTilt, settings.Response, settings.OriginX, settings.OriginY);
        settings.MaxTilt = Math.Clamp(settings.MaxTilt, 0, 40);
        settings.Response = Math.Clamp(settings.Response, 0.5, 20);
        settings.OriginX = Math.Clamp(settings.OriginX, 0, 1);
        settings.OriginY = Math.Clamp(settings.OriginY, 0, 1);
        if (original != (settings.MaxTilt, settings.Response, settings.OriginX, settings.OriginY))
            SettingsManager.Save();
    }
}
