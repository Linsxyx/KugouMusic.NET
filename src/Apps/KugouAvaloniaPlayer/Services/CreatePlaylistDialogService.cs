using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;
using KaMusic.Core.Library;
using Serilog;
using Vela.Avalonia.Controls;
using Vela.Avalonia.Primitives;

namespace KugouAvaloniaPlayer.Services;

public sealed class CreatePlaylistDialogService(
    IKugouDialogManager dialogManager,
    IFolderPickerService folderPickerService,
    IJellyfinClient jellyfinClient,
    IUiDispatcherService uiDispatcher) : ICreatePlaylistDialogService
{
    public Task<string?> PromptPlaylistNameAsync(string? defaultValue = null)
    {
        return PromptTextAsync("新建歌单", "请输入歌单名称", defaultValue, "创建");
    }

    public Task<string?> PromptTextAsync(
        string title,
        string watermark,
        string? defaultValue = null,
        string confirmText = "确定")
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void ShowDialog()
        {
            var textBox = new TextBox
            {
                PlaceholderText = watermark,
                Text = defaultValue ?? string.Empty,
                Width = 300
            };

            dialogManager.CreateDialog()
                .WithTitle(title)
                .WithContent(textBox)
                .WithActionButton("取消", _ => { tcs.TrySetResult(null); }, true, "Basic", "EscapeDialogCancelButton")
                .WithActionButton(confirmText, _ =>
                {
                    var name = textBox.Text?.Trim();
                    tcs.TrySetResult(string.IsNullOrWhiteSpace(name) ? null : name);
                }, true, "Accent")
                .OnDismissed(_ => tcs.TrySetResult(null))
                .TryShow();
        }

        uiDispatcher.RunOrPost(ShowDialog);

        return tcs.Task;
    }

    public Task<LocalPlaylistEditResult?> PromptLocalPlaylistEditAsync(string currentName, string? currentCoverPath)
    {
        var tcs = new TaskCompletionSource<LocalPlaylistEditResult?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void ShowDialog()
        {
            var selectedCoverPath = currentCoverPath;
            var nameBox = new TextBox
            {
                [VelaAssist.LabelProperty] = "歌单名称",
                PlaceholderText = "请输入歌单名称",
                Text = currentName,
                Width = 340
            };

            var coverText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(selectedCoverPath) ? "未选择自定义封面" : selectedCoverPath,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                MaxWidth = 340
            };
            coverText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaTextSecondaryBrush");

            var pickCoverButton = new Button
            {
                Classes = { "secondary", "sm" },
                Content = "选择封面图片...",
                HorizontalAlignment = HorizontalAlignment.Left
            };

            pickCoverButton.Click += async (_, _) =>
            {
                try
                {
                    var path = await folderPickerService.PickSingleImageFileAsync("选择本地歌单封面");
                    if (string.IsNullOrWhiteSpace(path))
                        return;

                    selectedCoverPath = path;
                    coverText.Text = path;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "选择本地歌单封面失败");
                }
            };

            var coverLabel = new TextBlock
            {
                Text = "歌单封面",
                FontSize = 14,
                FontWeight = FontWeight.Medium
            };

            var content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    nameBox,
                    coverLabel,
                    pickCoverButton,
                    coverText
                }
            };

            dialogManager.CreateDialog()
                .WithTitle("编辑本地歌单")
                .WithContent(content)
                .WithActionButton("取消", _ => { tcs.TrySetResult(null); }, true, "Basic", "EscapeDialogCancelButton")
                .WithActionButton("保存", _ =>
                {
                    var name = nameBox.Text?.Trim();
                    tcs.TrySetResult(string.IsNullOrWhiteSpace(name)
                        ? null
                        : new LocalPlaylistEditResult(name, selectedCoverPath));
                }, true, "Accent")
                .OnDismissed(_ => tcs.TrySetResult(null))
                .TryShow();
        }

        uiDispatcher.RunOrPost(ShowDialog);

        return tcs.Task;
    }

    public Task<JellyfinConnectionOptions?> PromptJellyfinConnectionAsync(JellyfinServerSettings? currentSettings)
    {
        var tcs = new TaskCompletionSource<JellyfinConnectionOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void ShowDialog()
        {
            var hasSavedApiKey = !string.IsNullOrWhiteSpace(currentSettings?.UserId) &&
                                 !string.IsNullOrWhiteSpace(currentSettings?.ApiKey);

            var modeSegment = new VelaSegmentedControl
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[] { "账号密码登录", "API Key 登录" },
                SelectedIndex = hasSavedApiKey ? 1 : 0
            };

            var serverBox = new TextBox
            {
                [VelaAssist.LabelProperty] = "服务器地址",
                PlaceholderText = "http://127.0.0.1:8096",
                Text = currentSettings?.ServerUrl ?? string.Empty,
                Width = 380
            };

            var usernameBox = new TextBox
            {
                [VelaAssist.LabelProperty] = "用户名",
                PlaceholderText = "Jellyfin 用户名",
                Width = 380
            };
            var passwordBox = new TextBox
            {
                [VelaAssist.LabelProperty] = "密码",
                PlaceholderText = "留空则按无密码账号登录",
                PasswordChar = '●',
                Width = 380
            };
            var passwordPanel = new StackPanel
            {
                Spacing = 10,
                IsVisible = !hasSavedApiKey,
                Children = { usernameBox, passwordBox }
            };

            var userIdBox = new TextBox
            {
                [VelaAssist.LabelProperty] = "UserId",
                PlaceholderText = "Jellyfin UserId",
                Text = currentSettings?.UserId ?? string.Empty,
                Width = 380
            };
            var apiKeyBox = new TextBox
            {
                [VelaAssist.LabelProperty] = "API Key",
                PlaceholderText = "API Key / AccessToken",
                Text = currentSettings?.ApiKey ?? string.Empty,
                PasswordChar = '●',
                Width = 380
            };
            var apiKeyPanel = new StackPanel
            {
                Spacing = 10,
                IsVisible = hasSavedApiKey,
                Children = { userIdBox, apiKeyBox }
            };

            var statusText = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 380,
                IsVisible = false
            };
            statusText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaDangerBrush");

            modeSegment.PropertyChanged += (_, args) =>
            {
                if (args.Property == VelaSegmentedControl.SelectedIndexProperty)
                {
                    var isApiKeyMode = modeSegment.SelectedIndex == 1;
                    passwordPanel.IsVisible = !isApiKeyMode;
                    apiKeyPanel.IsVisible = isApiKeyMode;
                    statusText.IsVisible = false;
                }
            };

            var content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    modeSegment,
                    serverBox,
                    passwordPanel,
                    apiKeyPanel,
                    statusText
                }
            };

            var isAuthenticating = false;

            dialogManager.CreateDialog()
                .WithTitle("连接 Jellyfin")
                .WithContent(content)
                .WithActionButton("取消", _ => { tcs.TrySetResult(null); }, true, "Basic", "EscapeDialogCancelButton")
                .WithActionButton("连接", async dialog =>
                {
                    if (isAuthenticating)
                        return;

                    var serverUrl = serverBox.Text?.Trim();
                    if (string.IsNullOrWhiteSpace(serverUrl))
                    {
                        statusText.Text = "请输入 Jellyfin 服务器地址。";
                        statusText.IsVisible = true;
                        return;
                    }

                    if (modeSegment.SelectedIndex == 1)
                    {
                        var userId = userIdBox.Text?.Trim();
                        var apiKey = apiKeyBox.Text?.Trim();
                        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(apiKey))
                        {
                            statusText.Text = "请输入完整的 UserId 与 API Key。";
                            statusText.IsVisible = true;
                            return;
                        }

                        tcs.TrySetResult(new JellyfinConnectionOptions(serverUrl, userId, apiKey));
                        dialog.Dismiss();
                        return;
                    }

                    var username = usernameBox.Text?.Trim();
                    if (string.IsNullOrWhiteSpace(username))
                    {
                        statusText.Text = "请输入 Jellyfin 用户名。";
                        statusText.IsVisible = true;
                        return;
                    }

                    isAuthenticating = true;
                    statusText.Text = "正在向 Jellyfin 验证账号...";
                    statusText.IsVisible = true;
                    try
                    {
                        var options = await jellyfinClient.AuthenticateByNameAsync(
                            serverUrl,
                            username,
                            passwordBox.Text ?? string.Empty);
                        tcs.TrySetResult(options);
                        dialog.Dismiss();
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Jellyfin 账号密码认证失败");
                        statusText.Text = ex.Message;
                        statusText.IsVisible = true;
                    }
                    finally
                    {
                        isAuthenticating = false;
                    }
                }, false, "Accent")
                .OnDismissed(_ => tcs.TrySetResult(null))
                .TryShow();
        }

        uiDispatcher.RunOrPost(ShowDialog);
        return tcs.Task;
    }

    public Task<JellyfinLibrary?> PromptJellyfinLibraryAsync(IReadOnlyList<JellyfinLibrary> libraries)
    {
        var tcs = new TaskCompletionSource<JellyfinLibrary?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void ShowDialog()
        {
            var comboBox = new ComboBox
            {
                [VelaAssist.LabelProperty] = "选择要导入的 Jellyfin 音乐媒体库",
                ItemsSource = libraries,
                SelectedIndex = libraries.Count > 0 ? 0 : -1,
                Width = 360
            };

            comboBox.ItemTemplate = new FuncDataTemplate<JellyfinLibrary>((item, _) =>
                new TextBlock { Text = item?.Name ?? string.Empty });

            dialogManager.CreateDialog()
                .WithTitle("导入 Jellyfin")
                .WithContent(comboBox)
                .WithActionButton("取消", _ => { tcs.TrySetResult(null); }, true, "Basic", "EscapeDialogCancelButton")
                .WithActionButton("导入", _ =>
                {
                    tcs.TrySetResult(comboBox.SelectedItem as JellyfinLibrary);
                }, true, "Accent")
                .OnDismissed(_ => tcs.TrySetResult(null))
                .TryShow();
        }

        uiDispatcher.RunOrPost(ShowDialog);
        return tcs.Task;
    }

    public Task<PlaylistItem?> PromptSelectLocalPlaylistAsync(
        IReadOnlyList<PlaylistItem> manualPlaylists,
        Func<string, Task<PlaylistItem?>>? createPlaylistAsync = null)
    {
        var tcs = new TaskCompletionSource<PlaylistItem?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void ShowDialog()
        {
            var listBox = new ListBox
            {
                MaxHeight = 260,
                Width = 360,
                ItemsSource = manualPlaylists,
                SelectedIndex = manualPlaylists.Count > 0 ? 0 : -1,
                ItemTemplate = new FuncDataTemplate<PlaylistItem>((item, _) =>
                {
                    var panel = new DockPanel { Margin = new Thickness(4, 4) };
                    var count = new TextBlock
                    {
                        Text = item is null ? "" : $"{item.Count} 首",
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    count[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VelaTextSecondaryBrush");
                    DockPanel.SetDock(count, Dock.Right);
                    panel.Children.Add(count);
                    panel.Children.Add(new TextBlock
                    {
                        Text = item?.Name ?? string.Empty,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    return panel;
                })
            };

            var newPlaylistBox = new TextBox
            {
                [VelaAssist.LabelProperty] = manualPlaylists.Count > 0 ? "或新建自建歌单" : "新建自建歌单名称",
                PlaceholderText = "输入新歌单名称（优先于上方选择）",
                Width = 360
            };

            var children = new List<Control>();
            if (manualPlaylists.Count > 0)
            {
                children.Add(new TextBlock { Text = "选择已有自建歌单", FontSize = 13, FontWeight = FontWeight.Medium });
                children.Add(listBox);
            }

            if (createPlaylistAsync is not null)
                children.Add(newPlaylistBox);

            var content = new StackPanel { Spacing = 10 };
            foreach (var c in children)
                content.Children.Add(c);

            dialogManager.CreateDialog()
                .WithTitle("加入本地自建歌单")
                .WithContent(content)
                .WithActionButton("取消", _ => tcs.TrySetResult(null), true, "Basic", "EscapeDialogCancelButton")
                .WithActionButton("确定", async dialog =>
                {
                    var newName = newPlaylistBox.Text?.Trim();
                    if (!string.IsNullOrWhiteSpace(newName) && createPlaylistAsync is not null)
                    {
                        var created = await createPlaylistAsync(newName);
                        tcs.TrySetResult(created);
                        dialog.Dismiss();
                        return;
                    }

                    if (listBox.SelectedItem is PlaylistItem chosen)
                    {
                        tcs.TrySetResult(chosen);
                        dialog.Dismiss();
                    }
                }, false, "Accent")
                .OnDismissed(_ => tcs.TrySetResult(null))
                .TryShow();
        }

        uiDispatcher.RunOrPost(ShowDialog);
        return tcs.Task;
    }
}
