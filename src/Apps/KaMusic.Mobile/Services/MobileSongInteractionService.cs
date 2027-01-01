using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using KaMusic.Mobile.Views.Player;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouPlayer.ListeningHistory;
using Vela.Avalonia.Controls;

namespace KaMusic.Mobile.Services;

public sealed partial class MobileSongInteractionService(
    IMobileActionSheetService sheets, IKugouDialogManager dialogs, IKugouToastManager toasts,
    FavoritePlaylistService favorites, PlayerViewModel player, SongCommentViewModel comments,
    SongInteractionService core, ISingerViewModelFactory singers, INavigationService navigation,
    LocalMusicLibraryViewModel localMusic) : ISongInteractionService
{
    public void ShowSongActions(SongItem song)
    {
        var liked = favorites.IsLiked(song.Hash);
        var resolvedSingers = ResolveSingers(song);
        var singerSubtitle = !string.IsNullOrWhiteSpace(song.Singer)
            ? song.Singer
            : string.Join("、", resolvedSingers.Select(s => s.Name));
        var actions = new List<VelaActionSheetItem>
        {
            new() { Title = "下一首播放", OnClick = () => ((IPlaybackCommands)player).AddToNext(song) },
            new() { Title = liked ? "取消喜欢" : "加入我喜欢", OnClick = () => _ = ToggleFavoriteAsync(song, liked) }
        };

        if (song.LocalTrackId > 0)
        {
            actions.Add(new VelaActionSheetItem
            {
                Title = "加入本地自建歌单",
                Subtitle = "支持本地与 Jellyfin 跨源收藏",
                OnClick = () => _ = localMusic.AddSongToLocalPlaylistCommand.ExecuteAsync(song)
            });
        }

        actions.Add(new VelaActionSheetItem { Title = "添加到歌单", OnClick = () => _ = ShowAddToPlaylistDialogAsync(song) });
        actions.Add(new VelaActionSheetItem
        {
            Title = "查看歌手", Subtitle = singerSubtitle,
            IsEnabled = resolvedSingers.Count > 0,
            OnClick = () => OpenSinger(resolvedSingers)
        });

        if (CanShowAlbumAction(song))
        {
            var albumName = song.AlbumName?.Trim();
            actions.Add(new VelaActionSheetItem
            {
                Title = "查看专辑",
                Subtitle = string.IsNullOrWhiteSpace(albumName) ? null : albumName,
                OnClick = () => NavigateToAlbum(song)
            });
        }

        if (SongCommentViewModel.IsSongCommentSupported(song))
        {
            actions.Add(new VelaActionSheetItem
            {
                Title = "查看评论",
                OnClick = () =>
                {
                    comments.OpenForSong(song);
                    sheets.ShowSheet(
                        new MobileSongCommentsSheet { DataContext = comments },
                        new VelaBottomSheetOptions { Detents = [VelaSheetDetent.Fraction(0.78), VelaSheetDetent.Fraction(0.94)] },
                        onClosed: comments.CloseSheet);
                }
            });
        }

        actions.Add(new VelaActionSheetItem
        {
            Title = song.LocalTrackId > 0 ? "音频规格信息" : "歌曲信息",
            Subtitle = song.LocalTrackId > 0 ? song.AudioSpecSummary : null,
            OnClick = () =>
            {
                if (song.LocalTrackId > 0)
                    ShowAudioSpecSheet(song);
                else
                    dialogs.CreateDialog().WithTitle(song.DisplayTitle)
                        .WithContent($"{song.Singer}\n{song.AlbumName}\n{TimeSpan.FromSeconds(song.DurationSeconds):mm\\:ss}")
                        .WithActionButton("完成", _ => { }, true, "primary").TryShow();
            }
        });

        if (navigation is MobileNavigationService { CurrentPage: HistoryViewModel historyVm })
        {
            actions.Add(new VelaActionSheetItem
            {
                Title = "从播放历史删除",
                Subtitle = historyVm.IsCloudLoggedIn ? "同步移除本机与酷狗云端记录" : "仅移除本机记录",
                IsDestructive = true,
                OnClick = () => _ = historyVm.RemoveFromHistoryCommand.ExecuteAsync(song)
            });
        }

        sheets.ShowActionSheet(actions, new TextBlock { Text = song.DisplayTitle, FontSize = 18 });
    }

    private bool CanShowAlbumAction(SongItem song)
    {
        if (!SongInteractionService.TryResolveOnlineAlbumId(song, out var albumId))
            return false;

        return navigation.CurrentPage is not IActiveAlbumPage activeAlbum ||
               activeAlbum.ActiveAlbumId != albumId;
    }

    internal void OpenSinger(SongItem song, Action<SingerLite>? onSelect = null) =>
        OpenSinger(ResolveSingers(song), onSelect);

    private void OpenSinger(IReadOnlyList<SingerLite> resolvedSingers, Action<SingerLite>? onSelect = null)
    {
        if (resolvedSingers.Count == 0)
            return;

        var navigate = onSelect ?? NavigateToSinger;
        if (resolvedSingers.Count == 1)
        {
            navigate(resolvedSingers[0]);
            return;
        }

        sheets.ShowActionSheet(
            resolvedSingers.Select(singer => new VelaActionSheetItem
            {
                Title = singer.Name,
                OnClick = () => navigate(singer)
            }),
            new TextBlock { Text = "查看歌手", FontSize = 18 });
    }

    internal static IReadOnlyList<SingerLite> ResolveSingers(SongItem song)
    {
        var structured = new List<SingerLite>();
        var structuredIds = new HashSet<long>();
        var structuredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unlinkedNames = new List<string>();
        var unlinkedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (song.Singers is { Count: > 0 })
        {
            foreach (var singer in song.Singers)
            {
                var name = singer?.Name?.Trim() ?? string.Empty;
                if (SongKeyResolver.IsPlaceholderArtist(name))
                    continue;

                if (singer!.Id > 0)
                {
                    if (structuredIds.Add(singer.Id) && structuredNames.Add(name))
                        structured.Add(name == singer.Name ? singer : singer with { Name = name });
                }
                else
                {
                    foreach (var part in SplitArtistText(name))
                    {
                        if (!SongKeyResolver.IsPlaceholderArtist(part) && unlinkedSeen.Add(part))
                            unlinkedNames.Add(part);
                    }
                }
            }
        }

        var rawText = song.Singer?.Trim() ?? string.Empty;
        var result = new List<SingerLite>();
        var emittedIds = new HashSet<long>();
        var emittedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Emit(SingerLite singer)
        {
            if (singer.Id > 0)
            {
                if (emittedIds.Add(singer.Id) && emittedNames.Add(singer.Name))
                    result.Add(singer);
            }
            else if (emittedNames.Add(singer.Name))
            {
                result.Add(singer);
            }
        }

        if (structured.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(rawText))
            {
                foreach (var part in SplitArtistText(rawText))
                {
                    if (!SongKeyResolver.IsPlaceholderArtist(part))
                        Emit(new SingerLite { Id = -1, Name = part });
                }
            }

            foreach (var name in unlinkedNames)
                Emit(new SingerLite { Id = -1, Name = name });

            return result;
        }

        if (!string.IsNullOrWhiteSpace(rawText) && !SongKeyResolver.IsPlaceholderArtist(rawText))
        {
            var matchedSpans = FindStructuredSpans(rawText, structured);
            var separators = FindNonOverlappingSeparators(rawText, matchedSpans);

            if (separators.Count > 0)
            {
                var cursor = 0;
                for (var i = 0; i <= separators.Count; i++)
                {
                    var segEnd = i < separators.Count ? separators[i].Index : rawText.Length;
                    var spansInSegment = matchedSpans
                        .Where(span => span.Start >= cursor && span.Start + span.Length <= segEnd)
                        .OrderBy(span => span.Start)
                        .ToList();

                    if (spansInSegment.Count > 0)
                    {
                        foreach (var span in spansInSegment)
                            Emit(structured[span.SingerIndex]);
                    }
                    else
                    {
                        var segment = CleanArtistSegment(rawText[cursor..segEnd]);
                        if (!SongKeyResolver.IsPlaceholderArtist(segment))
                            Emit(new SingerLite { Id = -1, Name = segment });
                    }

                    if (i < separators.Count)
                        cursor = separators[i].Index + separators[i].Length;
                }
            }
        }

        foreach (var singer in structured)
            Emit(singer);

        foreach (var name in unlinkedNames)
            Emit(new SingerLite { Id = -1, Name = name });

        return result;
    }

    private static List<(int Start, int Length, int SingerIndex)> FindStructuredSpans(
        string text, IReadOnlyList<SingerLite> structured)
    {
        var spans = new List<(int Start, int Length, int SingerIndex)>();
        var order = Enumerable.Range(0, structured.Count)
            .OrderByDescending(i => structured[i].Name.Length)
            .ToArray();

        foreach (var index in order)
        {
            var name = structured[index].Name;
            var searchStart = 0;
            while (searchStart < text.Length)
            {
                var found = text.IndexOf(name, searchStart, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                    break;

                var end = found + name.Length;
                var validStart = found == 0 || !char.IsLetterOrDigit(text[found - 1]);
                var validEnd = end == text.Length || !char.IsLetterOrDigit(text[end]);
                if (validStart && validEnd && !Overlaps(spans, found, name.Length))
                {
                    spans.Add((found, name.Length, index));
                    searchStart = end;
                }
                else
                {
                    searchStart = found + 1;
                }
            }
        }

        spans.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return spans;
    }

    private static List<(int Index, int Length)> FindNonOverlappingSeparators(
        string text, IReadOnlyList<(int Start, int Length, int SingerIndex)> spans)
    {
        var separators = new List<(int Index, int Length)>();
        foreach (Match match in ArtistSeparatorRegex().Matches(text))
        {
            if (match.Length > 0 && !Overlaps(spans, match.Index, match.Length))
                separators.Add((match.Index, match.Length));
        }

        return separators;
    }

    private static bool Overlaps(
        IReadOnlyList<(int Start, int Length, int SingerIndex)> spans, int start, int length)
    {
        var end = start + length;
        foreach (var span in spans)
        {
            if (start < span.Start + span.Length && end > span.Start)
                return true;
        }

        return false;
    }

    private static IEnumerable<string> SplitArtistText(string text)
    {
        var cursor = 0;
        foreach (Match match in ArtistSeparatorRegex().Matches(text))
        {
            var segment = CleanArtistSegment(text[cursor..match.Index]);
            if (segment.Length > 0)
                yield return segment;
            cursor = match.Index + match.Length;
        }

        var tail = CleanArtistSegment(text[cursor..]);
        if (tail.Length > 0)
            yield return tail;
    }

    private static string CleanArtistSegment(string raw)
    {
        var value = raw.Trim();
        while (value.Length > 0 && value[^1] is ')' or '）')
        {
            var open = value[^1] == ')' ? '(' : '（';
            var close = value[^1];
            if (value.Count(c => c == close) <= value.Count(c => c == open))
                break;
            value = value[..^1].TrimEnd();
        }

        return value;
    }

    [GeneratedRegex(@"\s*(?:、|/|,|，|;|；|&|＆|\0)\s*|(?:\s*[\(（]\s*|\s+)(?:(?:feat|ft)\.\s*|(?:feat|ft)\s+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtistSeparatorRegex();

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

    public void NavigateToAlbum(SongItem song) => core.NavigateToAlbum(song);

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

    public void ShowAudioSpecSheet(SongItem song)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(18, 8, 18, 22) };
        panel.Children.Add(new TextBlock
        {
            Text = "音频规格信息",
            FontSize = 18,
            FontWeight = FontWeight.Bold
        });
        panel.Children.Add(new TextBlock
        {
            Text = song.DisplayTitle,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        var grid = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("92,*"),
            RowSpacing = 8,
            ColumnSpacing = 10
        };
        var row = 0;
        void AddRow(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var lbl = new TextBlock { Text = label, FontSize = 13, Opacity = 0.65 };
            var val = new TextBlock { Text = value, FontSize = 13, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(lbl, row);
            Grid.SetColumn(lbl, 0);
            Grid.SetRow(val, row);
            Grid.SetColumn(val, 1);
            grid.Children.Add(lbl);
            grid.Children.Add(val);
            row++;
        }

        AddRow("歌手", song.Singer);
        if (!string.IsNullOrWhiteSpace(song.AlbumArtist) && !string.Equals(song.AlbumArtist, song.Singer, StringComparison.Ordinal))
            AddRow("专辑艺人", song.AlbumArtist);
        AddRow("专辑", string.IsNullOrWhiteSpace(song.AlbumName) ? "未分专辑" : song.AlbumName);
        if (song.Year > 0) AddRow("年代", song.Year.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(song.Genre)) AddRow("流派", song.Genre);
        AddRow("音频规格", song.HasAudioBadge ? $"{song.AudioBadgeText} · {song.AudioSpecSummary}" : song.AudioSpecSummary);
        AddRow("声道", song.ChannelsText);
        if (song.DurationSeconds > 0)
            AddRow("时长", TimeSpan.FromSeconds(song.DurationSeconds).ToString(@"mm\:ss", CultureInfo.InvariantCulture));
        if (song.FileSize > 0) AddRow("大小", song.FileSizeText);
        if (song.ReplayGainTrackDb.HasValue || song.ReplayGainAlbumDb.HasValue)
        {
            var rg = string.Join(" / ", new[]
            {
                song.ReplayGainTrackDb.HasValue ? $"曲目 {song.ReplayGainTrackDb.Value:+0.00;-0.00;0.00} dB" : "",
                song.ReplayGainAlbumDb.HasValue ? $"专辑 {song.ReplayGainAlbumDb.Value:+0.00;-0.00;0.00} dB" : ""
            }.Where(x => !string.IsNullOrEmpty(x)));
            AddRow("ReplayGain", rg);
        }

        AddRow("来源", song.IsJellyfinTrack ? "Jellyfin 媒体库" : "本地文件");
        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            AddRow("路径", song.LocalFilePath);

        panel.Children.Add(grid);
        sheets.ShowSheet(
            new ScrollViewer { Content = panel },
            new VelaBottomSheetOptions { Detents = [VelaSheetDetent.Fraction(0.55), VelaSheetDetent.Fraction(0.82)] });
    }
}
