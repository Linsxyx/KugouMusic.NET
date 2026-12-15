using Avalonia.Controls;
using Avalonia.VisualTree;
using KaMusic.Mobile.Controls.Player;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Controls.Extended;

public partial class AudioOutputSettings : UserControl
{
    public AudioOutputSettings() => InitializeComponent();

    private void OnChannelModeClick(object? sender, EventArgs e)
    {
        if (DataContext is MobileSettingsViewModel settings)
            this.FindAncestorOfType<MobileMainView>()?.Shell.ActionSheets.ShowActionSheet(
                ChannelActions(settings), new TextBlock { Text = "多声道适配", FontSize = 18 });
    }

    internal static IEnumerable<VelaActionSheetItem> ChannelActions(MobileSettingsViewModel settings) =>
        settings.ChannelModes.Select(option => new VelaActionSheetItem
        {
            Title = option.Label,
            Icon = option == settings.ChannelMode ? PlayerIcons.Check : null,
            OnClick = () => settings.ChannelMode = option
        });
}
