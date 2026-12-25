using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core.Playback;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.ViewModels;
using KaMusic.Mobile.Views;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Vela.Avalonia.Controls;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MobileDestructiveConfirmationTests
{
    [AvaloniaFact]
    public async Task MobileLogout_CancelAndDismissPreserveSession_ConfirmLogsOut()
    {
        using var host = new Host();
        var runtime = host.App.EnsureHeadlessPlaybackRootInitialized().Runtime;
        var session = runtime.SessionManager.Session;
        session.UserId = "6688";
        session.Token = "valid-token-xyz";
        host.Profile.SetAccount(true, new UserProfileSnapshot("测试用户", null, "6688"));

        var authEvents = new List<bool>();
        host.Messenger.Register<MobileDestructiveConfirmationTests, AuthStateChangedEvent>(
            this,
            (_, e) => authEvents.Add(e.IsLoggedIn));
        try
        {
            // 1. Cancel keeps session intact and emits zero AuthStateChangedEvent
            var cancelTask = host.Profile.LogoutCommand.ExecuteAsync(null);
            host.Layout();
            var dialogHost = host.Find<VelaDialogHost>();
            Assert.True(dialogHost.IsDialogOpen);
            Assert.Contains(dialogHost.GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "退出当前账户？");
            Assert.Contains(dialogHost.GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "退出后可重新登录，本地音乐记录和个人设置会保留。");

            var cancelBtn = host.FindDialogButton("取消", "ghost");
            var confirmBtn = host.FindDialogButton("退出登录", "danger");
            Assert.True(cancelBtn.Bounds.Height >= 44);
            Assert.True(confirmBtn.Bounds.Height >= 44);

            host.Tap(cancelBtn);
            await cancelTask;
            Assert.False(dialogHost.IsDialogOpen);
            Assert.Equal("valid-token-xyz", session.Token);
            Assert.True(host.Profile.IsLoggedIn);
            Assert.Empty(authEvents);

            // 2. Dismiss via dialog close keeps session intact
            var dismissTask = host.Profile.LogoutCommand.ExecuteAsync(null);
            host.Layout();
            Assert.True(dialogHost.IsDialogOpen);
            host.Shell.DialogManager.DismissDialog();
            host.Layout();
            await dismissTask;
            Assert.Equal("valid-token-xyz", session.Token);
            Assert.Empty(authEvents);

            // 3. Confirm executes logout and broadcasts AuthStateChangedEvent(false)
            var confirmTask = host.Profile.LogoutCommand.ExecuteAsync(null);
            host.Layout();
            host.Tap(host.FindDialogButton("退出登录", "danger"));
            await confirmTask;
            Assert.True(string.IsNullOrEmpty(session.Token));
            Assert.Equal([false], authEvents);
        }
        finally
        {
            host.Messenger.UnregisterAll(this);
            session.UserId = "";
            session.Token = "";
        }
    }

    [AvaloniaFact]
    public async Task MobileClearCaches_CancelAndDismissKeepFilesAndEmitNoToast_ConfirmClearsRequestedCache()
    {
        using var host = new Host();
        var settings = host.Profile.Settings;

        var images = Directory.CreateDirectory(BoundedDiskCachedWebImageLoader.DefaultCacheDirectory);
        var audio = Directory.CreateDirectory(Path.Combine(AppStoragePaths.CacheDirectory, "simple-audio-cache", "remote-streams"));
        var pipeDir = Directory.CreateDirectory(ContentStreamCache.DirectoryPath);
        var imageFile = Path.Combine(images.FullName, "confirm-cover.bin");
        var streamFile = Path.Combine(audio.FullName, "confirm-stream.bin");
        var pipeFile = Path.Combine(pipeDir.FullName, "confirm-pipe.bin");
        File.WriteAllBytes(imageFile, new byte[1024]);
        File.WriteAllBytes(streamFile, new byte[2048]);
        File.WriteAllBytes(pipeFile, new byte[1024]);

        var toasts = new List<(NotificationType Type, string? Title)>();
        void OnToast(NotificationType type, string? title, string? _) => toasts.Add((type, title));
        host.Shell.ToastManager.ToastQueued += OnToast;
        try
        {
            await settings.RefreshCacheSizesCommand.ExecuteAsync(null);
            Assert.Equal("1 KB", settings.ImageCacheSize);
            Assert.Equal("3 KB", settings.AudioCacheSize);

            // 1. Cancel image cache clear -> file untouched, no toast
            var cancelImage = settings.ClearImageCacheCommand.ExecuteAsync(null);
            host.Layout();
            Assert.Contains(host.Find<VelaDialogHost>().GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "清理图片缓存？");
            host.Tap(host.FindDialogButton("取消", "ghost"));
            await cancelImage;
            Assert.True(File.Exists(imageFile));
            Assert.Equal("1 KB", settings.ImageCacheSize);
            Assert.Empty(toasts);

            // 2. Dismiss audio cache clear -> files untouched, no toast
            var dismissAudio = settings.ClearAudioCacheCommand.ExecuteAsync(null);
            host.Layout();
            Assert.Contains(host.Find<VelaDialogHost>().GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "清理音频缓存？");
            host.Shell.DialogManager.DismissDialog();
            host.Layout();
            await dismissAudio;
            Assert.True(File.Exists(streamFile));
            Assert.True(File.Exists(pipeFile));
            Assert.Equal("3 KB", settings.AudioCacheSize);
            Assert.Empty(toasts);

            // 3. Confirm image cache clear -> only image cache cleared, success toast queued
            var confirmImage = settings.ClearImageCacheCommand.ExecuteAsync(null);
            host.Layout();
            host.Tap(host.FindDialogButton("清理缓存", "danger"));
            await confirmImage;
            Assert.False(File.Exists(imageFile));
            Assert.True(File.Exists(streamFile));
            Assert.True(File.Exists(pipeFile));
            Assert.Equal("0 B", settings.ImageCacheSize);
            Assert.Contains(toasts, t => t.Type == NotificationType.Success && t.Title == "已清理图片缓存");

            toasts.Clear();

            // 4. Confirm audio cache clear -> audio cache cleared, success toast queued
            var confirmAudio = settings.ClearAudioCacheCommand.ExecuteAsync(null);
            host.Layout();
            host.Tap(host.FindDialogButton("清理缓存", "danger"));
            await confirmAudio;
            Assert.False(File.Exists(streamFile));
            Assert.False(File.Exists(pipeFile));
            Assert.Equal("0 B", settings.AudioCacheSize);
            Assert.Contains(toasts, t => t.Type == NotificationType.Success && t.Title == "已清理音频缓存");
        }
        finally
        {
            host.Shell.ToastManager.ToastQueued -= OnToast;
            if (File.Exists(imageFile)) File.Delete(imageFile);
            if (File.Exists(streamFile)) File.Delete(streamFile);
            if (File.Exists(pipeFile)) File.Delete(pipeFile);
        }
    }

    [AvaloniaFact]
    public async Task MobileWiredViewModels_PromptDangerConfirmationAndAbortOnCancel()
    {
        using var host = new Host();
        var toasts = new List<(NotificationType Type, string? Title)>();
        void OnToast(NotificationType type, string? title, string? _) => toasts.Add((type, title));
        host.Shell.ToastManager.ToastQueued += OnToast;

        try
        {
            // 1. SongCommentViewModel (wired via MobileAppServiceProvider): cancel comment & reply delete
            var rootComment = new CommentItemViewModel(
                new MusicCommentItem
                {
                    Id = 8001,
                    CommentIdText = "8001",
                    UserId = 42,
                    UserName = "本人",
                    Content = "移动端自评"
                },
                "sp-1",
                currentUserId: 42);
            var reply = new CommentItemViewModel(
                new MusicCommentItem
                {
                    Id = 8002,
                    CommentIdText = "8002",
                    Tid = "8001",
                    Pid = "8001",
                    UserId = 42,
                    UserName = "本人",
                    Content = "移动端回复",
                    IsReply = true
                },
                "sp-1",
                currentUserId: 42,
                isFloorReply: true,
                rootParent: rootComment);
            rootComment.Replies.Add(reply);
            rootComment.ReplyCount = 1;
            host.Shell.Comments.Comments.Add(rootComment);
            host.Shell.Comments.TotalCount = 1;

            var cancelComment = host.Shell.Comments.DeleteCommentCommand.ExecuteAsync(rootComment);
            host.Layout();
            Assert.Contains(host.Find<VelaDialogHost>().GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "删除评论？");
            _ = host.FindDialogButton("删除评论", "danger");
            host.Tap(host.FindDialogButton("取消", "ghost"));
            await cancelComment;
            Assert.Contains(rootComment, host.Shell.Comments.Comments);
            Assert.Equal(1, host.Shell.Comments.TotalCount);

            var cancelReply = host.Shell.Comments.DeleteCommentCommand.ExecuteAsync(reply);
            host.Layout();
            Assert.Contains(host.Find<VelaDialogHost>().GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "删除回复？");
            _ = host.FindDialogButton("删除回复", "danger");
            host.Tap(host.FindDialogButton("取消", "ghost"));
            await cancelReply;
            Assert.Contains(reply, rootComment.Replies);

            // 2. MyPlaylistsViewModel (wired via MobileAppServiceProvider): cancel online playlist delete
            var onlinePlaylist = new PlaylistItem
            {
                Name = "云端收藏",
                Id = "gcid-mobile",
                ListId = 55,
                Type = PlaylistType.Online
            };
            host.Shell.Library.Items.Add(onlinePlaylist);
            var cancelOnline = host.Shell.Library.DeleteOnlinePlaylistCommand.ExecuteAsync(onlinePlaylist);
            host.Layout();
            Assert.Contains(host.Find<VelaDialogHost>().GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "删除歌单？");
            _ = host.FindDialogButton("删除歌单", "danger");
            host.Tap(host.FindDialogButton("取消", "ghost"));
            await cancelOnline;
            Assert.Contains(onlinePlaylist, host.Shell.Library.Items);

            // 3. LocalMusicLibraryViewModel (wired via MobileAppServiceProvider): cancel local playlist delete
            var localPlaylist = new PlaylistItem
            {
                Name = "本地歌单",
                Id = "99",
                Type = PlaylistType.Local
            };
            host.Profile.LocalMusic.LocalLibraryPlaylists.Add(localPlaylist);
            var cancelLocal = host.Profile.LocalMusic.DeleteLocalPlaylistCommand.ExecuteAsync(localPlaylist);
            host.Layout();
            Assert.Contains(host.Find<VelaDialogHost>().GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "删除本地歌单？");
            _ = host.FindDialogButton("删除歌单", "danger");
            host.Tap(host.FindDialogButton("取消", "ghost"));
            await cancelLocal;
            Assert.Contains(localPlaylist, host.Profile.LocalMusic.LocalLibraryPlaylists);

            Assert.Empty(toasts);
        }
        finally
        {
            host.Shell.ToastManager.ToastQueued -= OnToast;
        }
    }

    private sealed class Host : IDisposable
    {
        public MobileTestApp App { get; } = Assert.IsType<MobileTestApp>(Application.Current);
        private Window Window { get; } = new() { Width = 393, Height = 852 };
        public MobileMainView View => Assert.IsType<MobileMainView>(Window.Content);
        public MobileShellViewModel Shell => View.Shell;
        public MobileProfileViewModel Profile => Shell.Profile;
        public IMessenger Messenger => ResolveMessenger(Profile);

        public Host()
        {
            Window.Content = App.CreateMainView();
            Window.Show();
            Shell.Navigation.SelectTab(3);
            Layout();
        }

        public T Find<T>() where T : Control => Assert.Single(View.GetVisualDescendants().OfType<T>());

        public Button FindDialogButton(string content, string expectedClass)
        {
            var dialogHost = Find<VelaDialogHost>();
            Assert.True(dialogHost.IsDialogOpen);
            return Assert.Single(
                dialogHost.GetVisualDescendants().OfType<Button>(),
                b => Equals(b.Content, content) && b.Classes.Contains(expectedClass));
        }

        public void Tap(Control control)
        {
            var pt = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(pt, MouseButton.Left);
            Window.MouseUp(pt, MouseButton.Left);
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public void Dispose()
        {
            Window.Close();
            App.Shutdown();
        }

        private static IMessenger ResolveMessenger(MobileProfileViewModel profile)
        {
            var field = typeof(MobileProfileViewModel).GetFields(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Single(f => typeof(IMessenger).IsAssignableFrom(f.FieldType));
            return (IMessenger)field.GetValue(profile)!;
        }
    }
}
