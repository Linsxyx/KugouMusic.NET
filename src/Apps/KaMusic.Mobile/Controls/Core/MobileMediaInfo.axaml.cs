using Avalonia;
using Avalonia.Controls;

namespace KaMusic.Mobile.Controls.Core;

public partial class MobileMediaInfo : UserControl
{
    public static readonly StyledProperty<string?> ArtworkProperty =
        AvaloniaProperty.Register<MobileMediaInfo, string?>(nameof(Artwork));
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<MobileMediaInfo, string?>(nameof(Title));
    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<MobileMediaInfo, string?>(nameof(Subtitle));

    public string? Artwork { get => GetValue(ArtworkProperty); set => SetValue(ArtworkProperty, value); }
    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Subtitle { get => GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }

    public MobileMediaInfo() => InitializeComponent();
}
