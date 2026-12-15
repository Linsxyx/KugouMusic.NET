using Avalonia.Controls;
using Avalonia.Interactivity;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Player;

public partial class MobilePersonalFmView : UserControl
{
    public MobilePersonalFmView() => InitializeComponent();

    private void OnPlayAll(object? sender, RoutedEventArgs e)
    {
        // The daily command supplies the entire recommendation list as the playback context.
        if (DataContext is DailyRecommendViewModel { Songs.Count: > 0 } daily &&
            daily.PlaySongCommand.CanExecute(daily.Songs[0]))
            daily.PlaySongCommand.Execute(daily.Songs[0]);
    }
}
