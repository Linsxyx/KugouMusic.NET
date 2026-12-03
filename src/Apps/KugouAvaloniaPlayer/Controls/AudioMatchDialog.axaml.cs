using System;
using Avalonia;
using Avalonia.Controls;

namespace KugouAvaloniaPlayer.Controls;

public partial class AudioMatchDialog : UserControl
{
    public AudioMatchDialog()
    {
        InitializeComponent();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
