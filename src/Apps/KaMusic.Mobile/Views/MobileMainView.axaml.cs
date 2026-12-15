using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views.Player;

namespace KaMusic.Mobile.Views;

public partial class MobileMainView : UserControl
{
    private MobileShellViewModel? _attached;
    private TopLevel? _top;

    public MobileMainView() => InitializeComponent();

    public MobileShellViewModel Shell => (MobileShellViewModel)DataContext!;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is not MobileShellViewModel shell)
            return;
        _attached = shell;
        _top = TopLevel.GetTopLevel(this);
        if (_top is not null)
            _top.BackRequested += OnBackRequested;
        shell.Platform.SyncSystemBars(ActualThemeVariant == ThemeVariant.Dark);
        shell.ToastManager.AttachHost(ToastHost);
        shell.DialogManager.AttachHost(DialogHost);
        shell.ActionSheets.AttachHost(SheetHost);
        shell.PropertyChanged += OnShellChanged;
        ActivateTab(shell);
        shell.Navigation.AttachStack(MainNavStack);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_top is not null)
            _top.BackRequested -= OnBackRequested;
        _top = null;
        if (_attached is { } shell)
        {
            shell.PropertyChanged -= OnShellChanged;
            shell.Navigation.DetachStack(MainNavStack);
            shell.DialogManager.DetachHost(DialogHost);
            shell.ActionSheets.DetachHost(SheetHost);
            shell.ToastManager.DetachHost(ToastHost);
            _attached = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Handled || !DialogHost.IsDialogOpen)
            return;
        DialogHost.Close();
        e.Handled = true;
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Shell.SelectedTabIndex) && _attached is { } shell)
            ActivateTab(shell);
    }

    private void ActivateTab(MobileShellViewModel shell)
    {
        var index = shell.SelectedTabIndex;
        PageDeck.Activate(index, () => index switch
        {
            0 => MobileViewLocator.Create(shell.Discover),
            1 => new MobilePersonalFmView { DataContext = shell.DailyRecommend },
            2 => MobileViewLocator.Create(shell.Library),
            3 => MobileViewLocator.Create(shell.Profile),
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        });
    }
}
