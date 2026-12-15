using Avalonia.Controls;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Services;

public sealed class MobileSongInteractionService(
    IMobileActionSheetService sheets, IKugouDialogManager dialogs, IKugouToastManager toasts,
    FavoritePlaylistService favorites, PlayerViewModel player, SongInteractionService core,
    ISingerViewModelFactory singers, INavigationService navigation) : ISongInteractionService
{
    public void ShowSongActions(SongItem song)
    {
        var liked = favorites.IsLiked(song.Hash);
        sheets.ShowActionSheet(
        [
            new() { Title = "下一首播放", OnClick = () => ((IPlaybackCommands)player).AddToNext(song) },
            new() { Title = liked ? "取消喜欢" : "加入我喜欢", OnClick = () => _ = ToggleFavoriteAsync(song, liked) },
            new() { Title = "添加到歌单", OnClick = () => _ = ShowAddToPlaylistDialogAsync(song) },
            new()
            {
                Title = "查看歌手", Subtitle = song.Singer,
                IsEnabled = song.Singers.Count > 0 || !string.IsNullOrWhiteSpace(song.Singer),
                OnClick = () => NavigateToSinger(song.Singers.FirstOrDefault() ?? new SingerLite { Id = -1, Name = song.Singer })
            },
            new()
            {
                Title = "歌曲信息",
                OnClick = () => dialogs.CreateDialog().WithTitle(song.DisplayTitle)
                    .WithContent($"{song.Singer}\n{song.AlbumName}\n{TimeSpan.FromSeconds(song.DurationSeconds):mm\\:ss}")
                    .WithActionButton("完成", _ => { }, true, "primary").TryShow()
            }
        ], new TextBlock { Text = song.DisplayTitle, FontSize = 18 });
    }

    internal Task ToggleFavoriteAsync(SongItem song) => ToggleFavoriteAsync(song, favorites.IsLiked(song.Hash));

    private async Task ToggleFavoriteAsync(SongItem song, bool liked)
    {
        var result = await favorites.ToggleLikeAsync(song, liked);
        if (player.CurrentPlayingSong == song)
            player.IsLiked = result;
    }

    public void NavigateToSinger(SingerLite singer)
    {
        if (singer.Id > 0)
            navigation.NavigateTransient(singers.Create(singer.Id.ToString(), singer.Name));
        else
            _ = MatchAndOpenAsync(singer);
    }

    private async Task MatchAndOpenAsync(SingerLite singer)
    {
        try
        {
            if (await core.MatchLocalSingersAsync(singer) is { } match)
                navigation.NavigateTransient(singers.Create(match.Id.ToString(), match.Name));
        }
        catch (Exception error)
        {
            toasts.CreateToast().WithTitle("歌手匹配失败").WithContent(error.Message)
                .Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
        }
    }

    public Task ShowAddToPlaylistDialogAsync(SongItem song) => core.ShowAddToPlaylistDialogAsync(song);
    public Task ShowBatchActionsAsync(IReadOnlyList<SongItem> songs, bool allowAddToPlaylist = true) =>
        core.ShowBatchActionsAsync(songs, allowAddToPlaylist);
    public Task MatchLocalLyricsAsync(SongItem song) => core.MatchLocalLyricsAsync(song);
}
