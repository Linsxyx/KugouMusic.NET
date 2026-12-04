using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Views.NowPlayingThemes;

/// <summary>
/// Dismisses a Now Playing flyout when entering immersive mode or closing Now Playing,
/// and forwards the immersive toggle shortcut while a separate flyout popup holds focus.
/// </summary>
internal sealed class NowPlayingImmersiveFlyoutGuard
{
    private readonly Button _triggerButton;
    private NowPlayingViewModel? _viewModel;
    private FlyoutBase? _hookedFlyout;
    private TopLevel? _hookedPopupTopLevel;

    public NowPlayingImmersiveFlyoutGuard(Button triggerButton)
    {
        _triggerButton = triggerButton;
    }

    public void Attach(NowPlayingViewModel? viewModel)
    {
        if (!ReferenceEquals(_viewModel, viewModel))
        {
            if (_viewModel != null)
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

            _viewModel = viewModel;
            if (_viewModel != null)
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        HookFlyout();

        if (_viewModel is not { IsOpen: true } || _viewModel.IsImmersiveModeEnabled)
            HideFlyout();
    }

    public void Detach()
    {
        HideFlyout();
        UnhookPopupTopLevel();
        UnhookFlyout();

        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
    }

    public void HideFlyout()
    {
        _triggerButton.Flyout?.Hide();
    }

    private void HookFlyout()
    {
        var flyout = _triggerButton.Flyout;
        if (ReferenceEquals(_hookedFlyout, flyout))
            return;

        UnhookFlyout();
        _hookedFlyout = flyout;
        if (_hookedFlyout != null)
        {
            _hookedFlyout.Opened += OnFlyoutOpened;
            _hookedFlyout.Closed += OnFlyoutClosed;
        }
    }

    private void UnhookFlyout()
    {
        if (_hookedFlyout != null)
        {
            _hookedFlyout.Opened -= OnFlyoutOpened;
            _hookedFlyout.Closed -= OnFlyoutClosed;
            _hookedFlyout = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NowPlayingViewModel.IsImmersiveModeEnabled) or nameof(NowPlayingViewModel.IsOpen))
        {
            if (_viewModel is not { IsOpen: true } || _viewModel.IsImmersiveModeEnabled)
                HideFlyout();
        }
    }

    private void OnFlyoutOpened(object? sender, EventArgs e)
    {
        UnhookPopupTopLevel();

        if (sender is not Flyout { Content: Control content })
            return;

        var hostTopLevel = TopLevel.GetTopLevel(_triggerButton);
        var popupTopLevel = TopLevel.GetTopLevel(content);
        if (popupTopLevel != null && !ReferenceEquals(popupTopLevel, hostTopLevel))
        {
            _hookedPopupTopLevel = popupTopLevel;
            _hookedPopupTopLevel.KeyDown += OnPopupTopLevelKeyDown;
        }
    }

    private void OnFlyoutClosed(object? sender, EventArgs e)
    {
        UnhookPopupTopLevel();
    }

    private void UnhookPopupTopLevel()
    {
        if (_hookedPopupTopLevel != null)
        {
            _hookedPopupTopLevel.KeyDown -= OnPopupTopLevelKeyDown;
            _hookedPopupTopLevel = null;
        }
    }

    private void OnPopupTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled ||
            e.Key != Key.I ||
            e.KeyModifiers != KeyModifiers.None ||
            _viewModel is not { IsOpen: true })
            return;

        if (_hookedPopupTopLevel?.FocusManager?.GetFocusedElement() is TextBox)
            return;

        if (_viewModel.ToggleImmersiveModeCommand.CanExecute(null))
        {
            _viewModel.ToggleImmersiveModeCommand.Execute(null);
            e.Handled = true;
        }
    }
}
