using Avalonia.Controls;
using Avalonia.Controls.Templates;
using KaMusic.Core.Lyrics;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Services;

public sealed class MobileLoginDialogService(
    MobileNavigationService navigation, IKugouDialogManager dialogs, LoginViewModel login) : ILoginDialogService
{
    public void ShowLoginDialog(LoginViewModel loginViewModel)
    {
        if (navigation.CurrentPage is not MobilePage { Model: LoginViewModel })
            navigation.PushPage(new MobilePage("登录", loginViewModel));
    }

    public void ShowSessionExpiredDialog() => dialogs.CreateDialog()
        .WithTitle("登录已过期").WithContent("请重新登录以同步你的音乐。")
        .WithActionButton("稍后", _ => { }, true, "ghost")
        .WithActionButton("重新登录", _ => ShowLoginDialog(login), true, "primary").TryShow();
}

internal static class MobilePrompt
{
    public static Task<T?> Show<T>(IKugouDialogManager dialogs, string title, Control body,
        Func<T?> read, string confirmText = "确定") where T : class
    {
        var result = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dialogs.CreateDialog().WithTitle(title).WithContent(body)
            .WithActionButton("取消", _ => { }, true, "ghost")
            .WithActionButton(confirmText, dialog =>
            {
                if (read() is not { } value)
                    return;
                result.TrySetResult(value);
                dialog.Dismiss();
            }, false, "primary")
            .OnDismissed(_ => result.TrySetResult(null)).TryShow())
            result.TrySetResult(null);
        return result.Task;
    }

    public static Task<T?> Choose<T>(IKugouDialogManager dialogs, string title, IReadOnlyList<T> items,
        Func<T, string> label) where T : class
    {
        if (items.Count == 0)
            return Task.FromResult<T?>(null);
        var list = new ListBox
        {
            MaxHeight = 340,
            ItemsSource = items,
            ItemTemplate = new FuncDataTemplate<T>((item, _) => new TextBlock { Text = label(item) })
        };
        return Show(dialogs, title, list, () => list.SelectedItem as T);
    }
}

public sealed class MobileCreatePlaylistDialogService(IKugouDialogManager dialogs) : ICreatePlaylistDialogService
{
    public Task<string?> PromptPlaylistNameAsync(string? defaultValue = null) =>
        PromptTextAsync("新建歌单", "歌单名称", defaultValue, "创建");

    public Task<string?> PromptTextAsync(string title, string watermark, string? defaultValue = null,
        string confirmText = "确定")
    {
        var input = new TextBox { PlaceholderText = watermark, Text = defaultValue };
        return MobilePrompt.Show(dialogs, title, input,
            () => string.IsNullOrWhiteSpace(input.Text) ? null : input.Text.Trim(), confirmText);
    }

    public async Task<LocalPlaylistEditResult?> PromptLocalPlaylistEditAsync(string currentName, string? currentCoverPath) =>
        await PromptTextAsync("编辑歌单", "歌单名称", currentName) is { } name
            ? new LocalPlaylistEditResult(name, currentCoverPath) : null;

    public Task<JellyfinConnectionOptions?> PromptJellyfinConnectionAsync(JellyfinServerSettings? currentSettings)
    {
        var server = new TextBox { PlaceholderText = "服务器地址", Text = currentSettings?.ServerUrl };
        var user = new TextBox { PlaceholderText = "用户 ID", Text = currentSettings?.UserId };
        var key = new TextBox { PlaceholderText = "API Key", Text = currentSettings?.ApiKey, PasswordChar = '●' };
        return MobilePrompt.Show(dialogs, "连接 Jellyfin",
            new StackPanel { Spacing = 10, Children = { server, user, key } },
            () => Uri.TryCreate(server.Text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
                && !string.IsNullOrWhiteSpace(user.Text) && !string.IsNullOrWhiteSpace(key.Text)
                ? new JellyfinConnectionOptions(uri.AbsoluteUri, user.Text.Trim(), key.Text.Trim()) : null);
    }

    public Task<JellyfinLibrary?> PromptJellyfinLibraryAsync(IReadOnlyList<JellyfinLibrary> libraries) =>
        MobilePrompt.Choose(dialogs, "选择音乐库", libraries, item => item.Name);
}

public sealed class MobileMatchService(IKugouDialogManager dialogs, LyricsService lyricsService)
    : ILocalLyricMatchService, ILocalSingerMatchService, ILyricSearchDialogService
{
    public async Task<SingerLite?> MatchSingerAsync(SingerLite localSinger, List<SearchAuthorItem> candidates) =>
        await MobilePrompt.Choose(dialogs, "选择歌手", candidates, item => item.Name) is { } artist
            ? new SingerLite { Id = artist.AuthorId, Name = artist.Name } : null;

    public async Task<LocalLyricMatchResult?> MatchLyricAsync(SongItem localSong, List<SongInfo> candidates) =>
        await MobilePrompt.Choose(dialogs, "选择临时歌词", candidates, song => song.Name) is { } selected
            ? new LocalLyricMatchResult(selected, LocalLyricMatchAction.Temporary) : null;

    public async Task<LyricSearchSelectionResult?> SearchAndSelectAsync(
        SongItem song,
        OnlineLyricCandidate? currentSelection)
    {
        var candidates = await lyricsService.SearchOnlineCandidatesAsync(song.Hash, song.DisplayTitle, song.Singer);
        var options = new List<MobileLyricOption>(candidates.Count + 1);
        if (currentSelection is not null)
            options.Add(new MobileLyricOption("恢复默认歌词", LyricSearchSelectionAction.ResetToDefault, null));

        foreach (var candidate in candidates)
        {
            var title = string.IsNullOrWhiteSpace(candidate.Song) ? "未命名歌词" : candidate.Song;
            var singer = string.IsNullOrWhiteSpace(candidate.Singer) ? "未知歌手" : candidate.Singer;
            var score = candidate.Score > 0 ? $" · {candidate.Score}分" : string.Empty;
            var currentTag = currentSelection is not null &&
                             string.Equals(candidate.Id, currentSelection.Id, StringComparison.Ordinal)
                ? " [当前]"
                : string.Empty;
            options.Add(new MobileLyricOption(
                $"{title} - {singer} [{candidate.FormatLabel}{score}]{currentTag}",
                LyricSearchSelectionAction.Apply,
                candidate));
        }

        if (options.Count == 0)
        {
            dialogs.CreateDialog()
                .WithTitle("搜索歌词")
                .WithContent("未找到该歌曲的候选歌词版本。")
                .WithActionButton("知道了", _ => { }, true, "primary")
                .TryShow();
            return null;
        }

        var selected = await MobilePrompt.Choose(
            dialogs,
            $"切换歌词 - {song.DisplayTitle}",
            options,
            item => item.Label);
        return selected is null
            ? null
            : new LyricSearchSelectionResult(selected.Action, selected.Candidate);
    }

    private sealed record MobileLyricOption(
        string Label,
        LyricSearchSelectionAction Action,
        OnlineLyricCandidate? Candidate);
}

public sealed class MobileLibrarySearchService(IKugouDialogManager dialogs, ILocalMusicLibraryService library)
    : ILocalMusicSearchDialogService, ITrackPlaylistSearchDialogService
{
    public void Show(Func<LocalTrackSearchResult, Task> openResultAction) =>
        ShowSearch("搜索本地音乐", new LocalMusicSearchDialogViewModel(library, async result =>
        {
            dialogs.DismissDialog();
            await openResultAction(result);
        }, dialogs.DismissDialog));

    public void Show(SongItem song, Func<LocalTrackSearchResult, Task> openResultAction) =>
        ShowSearch("所在歌单", new TrackPlaylistSearchDialogViewModel(library, song, openResultAction, dialogs.DismissDialog));

    private void ShowSearch(string title, IDisposable model)
    {
        if (!dialogs.CreateDialog().WithTitle(title).WithContent(model).OnDismissed(_ => model.Dispose()).TryShow())
            model.Dispose();
    }
}

public sealed class MobileAudioMatchDialogService(IKugouDialogManager dialogs) : IAudioMatchDialogService
{
    public void ShowAudioMatchDialog() => dialogs.CreateDialog()
        .WithTitle("听歌识曲").WithContent("当前平台暂不支持录音识曲。")
        .WithActionButton("知道了", _ => { }).TryShow();
}
