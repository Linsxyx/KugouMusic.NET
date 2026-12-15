using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileEqSettingsView : UserControl
{
    private EqSettingsViewModel? _equalizer;
    private MobileSettingsViewModel? _settings;

    public MobileEqSettingsView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Ancestor bindings may have already lost the shell by the time a detail page detaches.
        _equalizer = DataContext as EqSettingsViewModel;
        _settings = this.FindAncestorOfType<MobileMainView>()?.Shell.Profile.Settings;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _equalizer?.Flush();
        _settings?.FlushEffects();
        _equalizer = null;
        _settings = null;
        base.OnDetachedFromVisualTree(e);
    }
}
