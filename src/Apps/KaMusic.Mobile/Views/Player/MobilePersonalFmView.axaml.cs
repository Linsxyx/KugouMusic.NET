using Avalonia.Controls;
using Avalonia.Data.Converters;
using KaMusic.Mobile.ViewModels;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Player;

public partial class MobilePersonalFmView : UserControl
{
    public static readonly IValueConverter ChannelCaption = new FuncValueConverter<DiscoverTopCard, string?>(
        card => card is null ? null : MobilePlaylistDetail.ChannelCaption(card));

    public MobilePersonalFmView() => InitializeComponent();
}
