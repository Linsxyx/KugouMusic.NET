using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using KaMusic.Mobile.Views;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Controls.Core;

public partial class MobileSongRow : UserControl
{
    public static readonly IMultiValueConverter SongSubtitle =
        new FuncMultiValueConverter<string, string>(parts =>
            string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part))));

    public MobileSongRow()
    {
        InitializeComponent();
        Swipe.LeadingCommand = new RelayCommand(QueueNext);
        Swipe.TrailingCommand = new RelayCommand(ToggleFavorite);
    }

    private void QueueNext()
    {
        if (DataContext is SongItem song && this.FindAncestorOfType<MobileMainView>() is { } view)
            ((IPlaybackCommands)view.Shell.Player).AddToNext(song);
    }

    private void ToggleFavorite()
    {
        if (DataContext is not SongItem song || this.FindAncestorOfType<MobileMainView>() is not { } view)
            return;

        var shell = view.Shell;
        if (song == shell.Player.CurrentPlayingSong)
            shell.Player.ToggleLikeCommand.Execute(null);
        else
            _ = shell.SongInteractions.ToggleFavoriteAsync(song);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Swipe.Close();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateRank();
    }

    internal void UpdateRank()
    {
        if (this.FindAncestorOfType<MobileTrackList>() is not { IsRanked: true } tracks)
            return;
        var position = tracks.IndexOf(this) + 1;
        Rank.IsVisible = position > 0;
        Rank.Text = position.ToString();
        Rank.Classes.Set("playing", position is >= 1 and <= 3);
    }
}
