using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileLoginView : UserControl
{
    private MobileShellViewModel? Shell => this.FindAncestorOfType<MobileMainView>()?.Shell;

    public MobileLoginView() => InitializeComponent();

    private void GoBack(object? sender, RoutedEventArgs e) => Shell?.Navigation.PopPage();

    private void OnPhoneKeyDown(object? sender, KeyEventArgs e)
    {
        if (ImeCompositionHelper.IsComposing(sender as TextBox) ||
            ImeCompositionHelper.IsComposing(e, TopLevel.GetTopLevel(this)))
        {
            return;
        }

        if (e.Key == Key.Enter)
            e.Handled = Code.Focus();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is LoginViewModel login)
            login.StopQrPollingOnUnloadCommand.Execute(null);
        base.OnDetachedFromVisualTree(e);
    }
}
