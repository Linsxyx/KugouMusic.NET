using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Views.Extended;

public partial class MobileLocalMusicView : UserControl
{
    private LocalMusicLibraryViewModel? _library;

    public MobileLocalMusicView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _library = DataContext as LocalMusicLibraryViewModel;
        if (_library is not null)
            _library.PropertyChanged += OnLibraryChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_library is not null)
            _library.PropertyChanged -= OnLibraryChanged;
        _library = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLibraryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not LocalMusicLibraryViewModel library)
            return;
        if (e.PropertyName == nameof(library.SelectedPlaylist))
            SongQuery.Text = "";
        if (e.PropertyName == nameof(library.PendingSongLocateRequest) && library.PendingSongLocateRequest is { } request)
            SongQuery.Text = library.SelectedPlaylistSongs.FirstOrDefault(song => song.LocalTrackId == request.LocalTrackId)?.DisplayTitle;
    }
}
