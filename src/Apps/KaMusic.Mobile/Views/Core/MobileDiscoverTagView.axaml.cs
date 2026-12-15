using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Core;

public partial class MobileDiscoverTagView : UserControl
{
    // AppCore returns one set per tag. Load artwork for the next rows on demand.
    private const int BatchSize = 10;
    private readonly AvaloniaList<DiscoverPlaylist> _visible = [];

    public MobileDiscoverTagView()
    {
        InitializeComponent();
        Cards.ItemsSource = _visible;
        this.Observe<DiscoverTagViewModel>(model => model.Playlists, model =>
        {
            Browse.ScrollToHome();
            _visible.Clear();
            AppendCards(model);
        });
    }

    private void ShowMore(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DiscoverTagViewModel model)
            AppendCards(model);
    }

    private void AppendCards(DiscoverTagViewModel model)
    {
        _visible.AddRange(model.Playlists.Skip(_visible.Count).Take(BatchSize));
        More.IsVisible = _visible.Count < model.Playlists.Count;
    }
}
