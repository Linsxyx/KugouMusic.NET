using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Layout;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Views;

/// <summary>
///     Zero-reflection, NativeAOT-safe host view for <see cref="TransientPageHostViewModel" />.
///     Swapping or clearing <see cref="TransientPageHostViewModel.CurrentPage" /> immediately detaches
///     the previous transient detail view from the visual tree so it can be garbage collected.
/// </summary>
public sealed class TransientPageHostView : UserControl
{
    private readonly ContentControl _presenter;
    private TransientPageHostViewModel? _hostVm;

    public TransientPageHostView()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        _presenter = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        Content = _presenter;

        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_hostVm is not null)
            _hostVm.PropertyChanged -= OnHostPropertyChanged;

        _hostVm = DataContext as TransientPageHostViewModel;
        if (_hostVm is not null)
            _hostVm.PropertyChanged += OnHostPropertyChanged;

        _presenter.Content = _hostVm?.CurrentPage;
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TransientPageHostViewModel.CurrentPage) && _hostVm is not null)
            _presenter.Content = _hostVm.CurrentPage;
    }
}
