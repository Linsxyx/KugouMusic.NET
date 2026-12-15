using Avalonia.Controls;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views.Core;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileProfileView : UserControl
{
    public MobileProfileView()
    {
        InitializeComponent();
        this.Observe<MobileProfileViewModel>(profile => profile.History.TimelineItems, ShowRecentSongs);
    }

    private void ShowRecentSongs(MobileProfileViewModel profile)
    {
        // Returning from a detail page or paging older history can leave the same three covers in view.
        var songs = profile.GetRecentSongs();
        if (RecentSongs.ItemsSource is SongItem[] previous && previous.SequenceEqual(songs, ReferenceEqualityComparer.Instance))
            return;

        RecentSongs.ItemsSource = songs;
    }
}
