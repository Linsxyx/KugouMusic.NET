using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Controls.Core;

public partial class MobilePlaylistCard : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    public static readonly IValueConverter PlaylistCaption = new FuncValueConverter<DiscoverPlaylist, string>(
        item => item is { HasPlayCount: true } ? $"{item.PlayCountText} 次播放" : item?.CreatorName ?? "");

    public static readonly StyledProperty<string?> ArtworkProperty =
        AvaloniaProperty.Register<MobilePlaylistCard, string?>(nameof(Artwork));
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<MobilePlaylistCard, string?>(nameof(Title));
    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<MobilePlaylistCard, string?>(nameof(Subtitle));

    public string? Artwork { get => GetValue(ArtworkProperty); set => SetValue(ArtworkProperty, value); }
    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Subtitle { get => GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }

    public MobilePlaylistCard() => InitializeComponent();
}
