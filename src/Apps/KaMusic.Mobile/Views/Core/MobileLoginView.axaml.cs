using Avalonia;
using Avalonia.Controls;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileLoginView : UserControl
{
    public MobileLoginView() => InitializeComponent();

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is LoginViewModel login)
            login.StopQrPollingOnUnloadCommand.Execute(null);
        base.OnDetachedFromVisualTree(e);
    }
}
