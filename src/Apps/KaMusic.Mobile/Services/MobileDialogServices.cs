using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;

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

public sealed class MobileCreatePlaylistDialogService(
    IKugouDialogManager dialogs,
    IJellyfinClient jellyfinClient) : ICreatePlaylistDialogService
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
        var result = new TaskCompletionSource<JellyfinConnectionOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hasSavedApiKey = !string.IsNullOrWhiteSpace(currentSettings?.UserId) &&
                             !string.IsNullOrWhiteSpace(currentSettings?.ApiKey);

        var modeSegment = new VelaSegmentedControl
        {
            ItemsSource = new[] { "账号密码", "API Key" },
            SelectedIndex = hasSavedApiKey ? 1 : 0
        };
        var server = new TextBox { PlaceholderText = "服务器地址 (http://...)", Text = currentSettings?.ServerUrl };
        var username = new TextBox { PlaceholderText = "用户名" };
        var password = new TextBox { PlaceholderText = "密码（可留空）", PasswordChar = '●' };
        var passwordGroup = new StackPanel
        {
            Spacing = 10,
            IsVisible = !hasSavedApiKey,
            Children = { username, password }
        };

        var user = new TextBox { PlaceholderText = "用户 ID", Text = currentSettings?.UserId };
        var key = new TextBox { PlaceholderText = "API Key", Text = currentSettings?.ApiKey, PasswordChar = '●' };
        var apiKeyGroup = new StackPanel
        {
            Spacing = 10,
            IsVisible = hasSavedApiKey,
            Children = { user, key }
        };

        var status = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        modeSegment.PropertyChanged += (_, args) =>
        {
            if (args.Property == VelaSegmentedControl.SelectedIndexProperty)
            {
                var isApiKey = modeSegment.SelectedIndex == 1;
                passwordGroup.IsVisible = !isApiKey;
                apiKeyGroup.IsVisible = isApiKey;
                status.IsVisible = false;
            }
        };

        var body = new StackPanel
        {
            Spacing = 10,
            Children = { modeSegment, server, passwordGroup, apiKeyGroup, status }
        };

        var busy = false;
        if (!dialogs.CreateDialog().WithTitle("连接 Jellyfin").WithContent(body)
            .WithActionButton("取消", _ => { }, true, "ghost")
            .WithActionButton("连接", async dialog =>
            {
                if (busy)
                    return;
                var serverUrl = server.Text?.Trim();
                if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                {
                    status.Text = "请输入有效的 http/https 服务器地址。";
                    status.IsVisible = true;
                    return;
                }

                if (modeSegment.SelectedIndex == 1)
                {
                    if (string.IsNullOrWhiteSpace(user.Text) || string.IsNullOrWhiteSpace(key.Text))
                    {
                        status.Text = "请输入用户 ID 与 API Key。";
                        status.IsVisible = true;
                        return;
                    }

                    result.TrySetResult(new JellyfinConnectionOptions(uri.AbsoluteUri, user.Text.Trim(), key.Text.Trim()));
                    dialog.Dismiss();
                    return;
                }

                if (string.IsNullOrWhiteSpace(username.Text))
                {
                    status.Text = "请输入用户名。";
                    status.IsVisible = true;
                    return;
                }

                busy = true;
                status.Text = "正在验证账号…";
                status.IsVisible = true;
                try
                {
                    var options = await jellyfinClient.AuthenticateByNameAsync(
                        uri.AbsoluteUri,
                        username.Text.Trim(),
                        password.Text ?? string.Empty);
                    result.TrySetResult(options);
                    dialog.Dismiss();
                }
                catch (Exception ex)
                {
                    status.Text = ex.Message;
                    status.IsVisible = true;
                }
                finally
                {
                    busy = false;
                }
            }, false, "primary")
            .OnDismissed(_ => result.TrySetResult(null)).TryShow())
        {
            result.TrySetResult(null);
        }

        return result.Task;
    }

    public Task<JellyfinLibrary?> PromptJellyfinLibraryAsync(IReadOnlyList<JellyfinLibrary> libraries) =>
        MobilePrompt.Choose(dialogs, "选择音乐库", libraries, item => item.Name);

    public Task<PlaylistItem?> PromptSelectLocalPlaylistAsync(
        IReadOnlyList<PlaylistItem> manualPlaylists,
        Func<string, Task<PlaylistItem?>>? createPlaylistAsync = null)
    {
        var result = new TaskCompletionSource<PlaylistItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = new ListBox
        {
            MaxHeight = 240,
            ItemsSource = manualPlaylists,
            SelectedIndex = manualPlaylists.Count > 0 ? 0 : -1,
            ItemTemplate = new FuncDataTemplate<PlaylistItem>((item, _) =>
                new TextBlock { Text = item is null ? "" : $"{item.Name} ({item.Count} 首)" })
        };
        var newNameBox = new TextBox { PlaceholderText = "或输入新歌单名称新建" };
        var body = new StackPanel { Spacing = 10 };
        if (manualPlaylists.Count > 0)
            body.Children.Add(list);
        if (createPlaylistAsync is not null)
            body.Children.Add(newNameBox);

        if (!dialogs.CreateDialog().WithTitle("加入本地自建歌单").WithContent(body)
            .WithActionButton("取消", _ => { }, true, "ghost")
            .WithActionButton("确定", async dialog =>
            {
                var newName = newNameBox.Text?.Trim();
                if (!string.IsNullOrWhiteSpace(newName) && createPlaylistAsync is not null)
                {
                    var created = await createPlaylistAsync(newName);
                    result.TrySetResult(created);
                    dialog.Dismiss();
                    return;
                }

                if (list.SelectedItem is PlaylistItem chosen)
                {
                    result.TrySetResult(chosen);
                    dialog.Dismiss();
                }
            }, false, "primary")
            .OnDismissed(_ => result.TrySetResult(null)).TryShow())
        {
            result.TrySetResult(null);
        }

        return result.Task;
    }
}

public sealed class MobileMatchService(IKugouDialogManager dialogs) : ILocalLyricMatchService, ILocalSingerMatchService
{
    public async Task<SingerLite?> MatchSingerAsync(SingerLite localSinger, List<SearchAuthorItem> candidates) =>
        await MobilePrompt.Choose(dialogs, "选择歌手", candidates, item => item.Name) is { } artist
            ? new SingerLite { Id = artist.AuthorId, Name = artist.Name } : null;

    public async Task<LocalLyricMatchResult?> MatchLyricAsync(SongItem localSong, List<SongInfo> candidates) =>
        await MobilePrompt.Choose(dialogs, "选择临时歌词", candidates, song => song.Name) is { } selected
            ? new LocalLyricMatchResult(selected, LocalLyricMatchAction.Temporary) : null;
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
