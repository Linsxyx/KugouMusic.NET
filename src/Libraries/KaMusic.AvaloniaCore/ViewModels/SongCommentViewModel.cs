using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KuGou.Net.Protocol.Session;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;

// 歌曲评论区共享 ViewModel（供移动端播放页底部 Sheet 与后续桌面端右侧抽屉复用）：
// 支持全部/热度/最新三排序、歌手说、楼层回复内联展开、看图预览、发评论/回复楼层/删除自评、切歌自动跟随防串台。

namespace KugouAvaloniaPlayer.ViewModels;

public sealed partial class SongCommentViewModel : ViewModelBase, IDisposable
{
    private const int PageSize = 20;
    private const int FloorPageSize = 15;
    private const int MaxCountCacheEntries = 128;

    private readonly PlayerViewModel _player;
    private readonly CommentClient _commentClient;
    private readonly SongClient _songClient;
    private readonly KgSessionManager _sessionManager;
    private readonly IKugouToastManager _toastManager;
    private readonly IKugouDialogManager _dialogManager;
    private readonly IMessenger _messenger;
    private readonly ILogger<SongCommentViewModel> _logger;

    private readonly Dictionary<string, int> _commentCountCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenCommentIds = new(StringComparer.Ordinal);

    private SongItem? _boundSong;
    private string _boundSongKey = "";
    private string _resolvedMixSongId = "";
    private string _resolvedSpecialId = "";
    private string _resolvedSongName = "";
    private int _currentPage;
    private int _listGeneration;
    private int _countGeneration;
    private bool _isSheetOpen;
    private bool _isPlayerExpanded;
    private bool _disposed;

    public SongCommentViewModel(
        PlayerViewModel player,
        CommentClient commentClient,
        SongClient songClient,
        KgSessionManager sessionManager,
        IKugouToastManager toastManager,
        IKugouDialogManager dialogManager,
        IMessenger messenger,
        ILogger<SongCommentViewModel> logger)
    {
        _player = player;
        _commentClient = commentClient;
        _songClient = songClient;
        _sessionManager = sessionManager;
        _toastManager = toastManager;
        _dialogManager = dialogManager;
        _messenger = messenger;
        _logger = logger;

        IsLoggedIn = ResolveCurrentUserId() > 0;
        _player.PropertyChanged += OnPlayerPropertyChanged;
        _messenger.Register<SongCommentViewModel, AuthStateChangedEvent>(
            this,
            static (recipient, _) => recipient.OnAuthStateChanged());

        SyncCurrentSongMetadata(_player.CurrentPlayingSong);
    }

    public event EventHandler? LoginRequested;

    public AvaloniaList<CommentItemViewModel> StarComments { get; } = new();
    public AvaloniaList<CommentItemViewModel> Comments { get; } = new();

    [ObservableProperty]
    public partial string SongTitle { get; set; } = "";

    [ObservableProperty]
    public partial string SongSinger { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnsupported))]
    [NotifyPropertyChangedFor(nameof(ShowLoading))]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowError))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    [NotifyPropertyChangedFor(nameof(CanCompose))]
    public partial bool CanViewComments { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCommentCount))]
    [NotifyPropertyChangedFor(nameof(CommentCountBadgeText))]
    [NotifyPropertyChangedFor(nameof(HeaderTitle))]
    public partial int TotalCount { get; set; }

    [ObservableProperty]
    public partial int SelectedOrderIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoading))]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowError))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    [NotifyPropertyChangedFor(nameof(ShowEndOfList))]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEndOfList))]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEndOfList))]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoading))]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowError))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    public partial bool HasLoadedOnce { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowError))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    public partial string ErrorMessage { get; set; } = "";

    [ObservableProperty]
    public partial bool HasStarComments { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    [NotifyPropertyChangedFor(nameof(ShowEndOfList))]
    public partial bool HasComments { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCompose))]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholder))]
    public partial bool IsLoggedIn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmit))]
    [NotifyPropertyChangedFor(nameof(DraftLengthText))]
    public partial string DraftText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmit))]
    public partial bool IsSubmitting { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReplying))]
    [NotifyPropertyChangedFor(nameof(ReplyBannerText))]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholder))]
    public partial CommentItemViewModel? ReplyTarget { get; set; }

    private CommentItemViewModel? _replyRoot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewImage))]
    public partial string? PreviewImageUrl { get; set; }

    public bool HasCommentCount => CanViewComments && TotalCount > 0;
    public string CommentCountBadgeText => CommentItemViewModel.FormatBadgeCount(TotalCount);
    public string HeaderTitle => TotalCount > 0 ? $"评论 ({CommentItemViewModel.FormatCompactCount(TotalCount)})" : "评论";
    public MusicCommentOrder CurrentOrder => (MusicCommentOrder)Math.Clamp(SelectedOrderIndex, 0, 2);

    public bool ShowUnsupported => !CanViewComments;
    public bool ShowLoading => CanViewComments && IsLoading && !HasComments && !HasStarComments;
    public bool ShowError => CanViewComments && !IsLoading && !HasComments && !HasStarComments && !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool ShowEmpty => CanViewComments && HasLoadedOnce && !IsLoading && !HasComments && !HasStarComments && string.IsNullOrWhiteSpace(ErrorMessage);
    public bool ShowList => CanViewComments && (HasComments || HasStarComments);
    public bool ShowEndOfList => ShowList && HasLoadedOnce && !IsLoading && !IsLoadingMore && !HasMore;

    public bool IsReplying => ReplyTarget is not null;
    public string ReplyBannerText => ReplyTarget is null ? "" : $"回复 @{ReplyTarget.UserName}";
    public bool CanCompose => CanViewComments && IsLoggedIn;
    public bool CanSubmit => CanCompose && !IsSubmitting && !string.IsNullOrWhiteSpace(DraftText);
    public string ComposerPlaceholder => !IsLoggedIn
        ? "登录酷狗账号后可发表评论"
        : ReplyTarget is not null
            ? $"回复 @{ReplyTarget.UserName}..."
            : "发一条友善的评论...";
    public string DraftLengthText => $"{CountCharacters(DraftText)}/{CommentClient.MaxCommentLength}";
    public bool HasPreviewImage => !string.IsNullOrWhiteSpace(PreviewImageUrl);

    /// <summary>由播放页展开/收起通知，用于控制播放页评论数角标的按需拉取。</summary>
    public void SetPlayerExpanded(bool expanded)
    {
        _isPlayerExpanded = expanded;
        if (expanded)
            _ = RefreshCurrentSongCountAsync();
    }

    /// <summary>打开评论区 Sheet：绑定当前播放歌曲（或指定歌曲）并加载首屏。</summary>
    public void OpenForSong(SongItem? song)
    {
        _isSheetOpen = true;
        IsLoggedIn = ResolveCurrentUserId() > 0;
        var target = song ?? _player.CurrentPlayingSong;
        var changed = SyncCurrentSongMetadata(target);
        if (changed || !HasLoadedOnce || (!HasComments && !HasStarComments && !IsLoading))
            _ = LoadCommentsAsync(reset: true);
    }

    /// <summary>关闭评论区 Sheet 时取消在途列表请求并收起图片预览与回复上下文。</summary>
    public void CloseSheet()
    {
        _isSheetOpen = false;
        _listGeneration++;
        IsLoading = false;
        IsLoadingMore = false;
        PreviewImageUrl = null;
        CancelReply();
    }

    public static bool IsSongCommentSupported(SongItem? song)
    {
        if (song is null)
            return false;

        if (song.PlaybackSource != SongPlaybackSource.Default)
            return false;

        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            return false;

        if (string.Equals(song.LocalSourceType, "jellyfin", StringComparison.OrdinalIgnoreCase))
            return false;

        return song.AlbumAudioId > 0 || !string.IsNullOrWhiteSpace(song.Hash);
    }

    partial void OnSelectedOrderIndexChanged(int value)
    {
        if (value is < 0 or > 2)
        {
            SelectedOrderIndex = Math.Clamp(value, 0, 2);
            return;
        }

        if (_isSheetOpen && CanViewComments)
            _ = LoadCommentsAsync(reset: true);
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlayerViewModel.CurrentPlayingSong))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            var song = _player.CurrentPlayingSong;
            var changed = SyncCurrentSongMetadata(song);
            if (!changed)
                return;

            if (_isSheetOpen)
                _ = LoadCommentsAsync(reset: true);
            else if (_isPlayerExpanded)
                _ = RefreshCurrentSongCountAsync();
        });
    }

    private void OnAuthStateChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var loggedIn = ResolveCurrentUserId() > 0;
            if (IsLoggedIn == loggedIn)
                return;

            IsLoggedIn = loggedIn;
            if (_isSheetOpen && CanViewComments)
                _ = LoadCommentsAsync(reset: true);
        });
    }

    private bool SyncCurrentSongMetadata(SongItem? song)
    {
        var key = BuildSongKey(song);
        var changed = !string.Equals(_boundSongKey, key, StringComparison.Ordinal);

        _boundSong = song;
        _boundSongKey = key;
        SongTitle = song?.DisplayTitle ?? "";
        SongSinger = song?.Singer ?? "";
        CanViewComments = IsSongCommentSupported(song);

        if (!changed)
            return false;

        _listGeneration++;
        _resolvedMixSongId = song is { AlbumAudioId: > 0 }
            ? song.AlbumAudioId.ToString(CultureInfo.InvariantCulture)
            : "";
        _resolvedSpecialId = "";
        _resolvedSongName = song?.DisplayTitle ?? "";
        _currentPage = 0;
        _seenCommentIds.Clear();
        StarComments.Clear();
        Comments.Clear();
        HasStarComments = false;
        HasComments = false;
        HasLoadedOnce = false;
        HasMore = false;
        ErrorMessage = "";
        PreviewImageUrl = null;
        CancelReply();

        if (CanViewComments && !string.IsNullOrEmpty(key) && _commentCountCache.TryGetValue(key, out var cachedCount))
            TotalCount = cachedCount;
        else
            TotalCount = 0;

        return true;
    }

    private async Task RefreshCurrentSongCountAsync()
    {
        var song = _boundSong;
        var key = _boundSongKey;
        if (!CanViewComments || song is null || string.IsNullOrEmpty(key))
        {
            TotalCount = 0;
            return;
        }

        if (_commentCountCache.TryGetValue(key, out var cached))
        {
            TotalCount = cached;
            return;
        }

        if (string.IsNullOrWhiteSpace(song.Hash))
            return;

        var gen = ++_countGeneration;
        try
        {
            var count = await _commentClient.GetSongCommentCountAsync(song.Hash);
            if (gen != _countGeneration || !string.Equals(_boundSongKey, key, StringComparison.Ordinal))
                return;

            if (count is >= 0)
            {
                CacheCommentCount(key, count.Value);
                TotalCount = count.Value;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "获取歌曲评论数失败: hash={Hash}", song.Hash);
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (!CanViewComments)
            return;

        await LoadCommentsAsync(reset: true);
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!CanViewComments || IsLoading || IsLoadingMore || !HasMore)
            return;

        await LoadCommentsAsync(reset: false);
    }

    private async Task LoadCommentsAsync(bool reset)
    {
        var song = _boundSong;
        var songKey = _boundSongKey;
        if (!CanViewComments || song is null)
            return;

        var generation = reset ? ++_listGeneration : _listGeneration;
        var nextPage = reset ? 1 : _currentPage + 1;
        var order = CurrentOrder;

        if (reset)
        {
            IsLoading = true;
            IsLoadingMore = false;
            ErrorMessage = "";
            HasMore = false;
            _currentPage = 0;
            _seenCommentIds.Clear();
            StarComments.Clear();
            Comments.Clear();
            HasStarComments = false;
            HasComments = false;
        }
        else
        {
            IsLoadingMore = true;
        }

        try
        {
            var mixSongId = await ResolveMixSongIdAsync(song);
            if (generation != _listGeneration || !string.Equals(_boundSongKey, songKey, StringComparison.Ordinal))
                return;

            if (string.IsNullOrWhiteSpace(mixSongId))
            {
                ErrorMessage = "当前歌曲缺少酷狗曲目标识，暂时无法加载评论。";
                HasMore = false;
                HasLoadedOnce = true;
                return;
            }

            var response = await _commentClient.GetMusicCommentsAsync(
                mixSongId,
                order,
                song.Hash,
                nextPage,
                PageSize);

            if (generation != _listGeneration || !string.Equals(_boundSongKey, songKey, StringComparison.Ordinal))
                return;

            if (!response.IsSuccess && response.Comments.Count == 0 && response.HotComments.Count == 0 && response.StarComments.Count == 0)
            {
                if (reset)
                    ErrorMessage = string.IsNullOrWhiteSpace(response.Msg) ? "加载评论失败，请稍后重试。" : response.Msg;
                HasMore = false;
                HasLoadedOnce = true;
                return;
            }

            if (!string.IsNullOrWhiteSpace(response.ChildrenId))
                _resolvedSpecialId = response.ChildrenId;
            if (!string.IsNullOrWhiteSpace(response.SpecialName))
                _resolvedSongName = response.SpecialName;

            var effectiveTotal = response.Count > 0 ? response.Count : response.CombineCount;
            if (effectiveTotal > 0)
            {
                TotalCount = effectiveTotal;
                CacheCommentCount(songKey, effectiveTotal);
            }

            var currentUserId = ResolveCurrentUserId();

            if (reset && order == MusicCommentOrder.All && response.StarComments.Count > 0)
            {
                var stars = new List<CommentItemViewModel>(response.StarComments.Count);
                foreach (var star in response.StarComments)
                {
                    var vm = new CommentItemViewModel(star, _resolvedSpecialId, currentUserId);
                    stars.Add(vm);
                    if (!string.IsNullOrEmpty(vm.CommentId))
                        _seenCommentIds.Add(vm.CommentId);
                }

                StarComments.AddRange(stars);
            }

            var addedRows = new List<CommentItemViewModel>(response.Comments.Count + response.HotComments.Count);

            if (reset && order == MusicCommentOrder.All && response.HotComments.Count > 0)
            {
                foreach (var hot in response.HotComments)
                {
                    var vm = new CommentItemViewModel(hot, _resolvedSpecialId, currentUserId);
                    if (!string.IsNullOrEmpty(vm.CommentId) && !_seenCommentIds.Add(vm.CommentId))
                        continue;
                    addedRows.Add(vm);
                }
            }

            foreach (var item in response.Comments)
            {
                var vm = new CommentItemViewModel(item, _resolvedSpecialId, currentUserId);
                if (!string.IsNullOrEmpty(vm.CommentId) && !_seenCommentIds.Add(vm.CommentId))
                    continue;
                addedRows.Add(vm);
            }

            if (addedRows.Count > 0)
                Comments.AddRange(addedRows);

            _currentPage = nextPage;
            HasStarComments = StarComments.Count > 0;
            HasComments = Comments.Count > 0;
            HasLoadedOnce = true;

            var hasMoreByMaxPage = response.MaxPage > 0 && nextPage < response.MaxPage;
            var hasMoreByCount = response.Comments.Count >= PageSize && addedRows.Count > 0;
            HasMore = hasMoreByMaxPage || (response.MaxPage <= 0 && hasMoreByCount);
        }
        catch (Exception ex)
        {
            if (generation != _listGeneration || !string.Equals(_boundSongKey, songKey, StringComparison.Ordinal))
                return;

            _logger.LogWarning(ex, "加载歌曲评论失败: mixSongId={MixSongId}, order={Order}, page={Page}",
                _resolvedMixSongId, order, nextPage);
            if (reset)
                ErrorMessage = "加载评论失败，请检查网络连接后重试。";
            HasMore = false;
            HasLoadedOnce = true;
        }
        finally
        {
            if (generation == _listGeneration)
            {
                IsLoading = false;
                IsLoadingMore = false;
            }
        }
    }

    [RelayCommand]
    private async Task ToggleRepliesAsync(CommentItemViewModel? comment)
    {
        if (comment is null || comment.IsFloorReply || comment.IsLoadingReplies)
            return;

        if (comment.IsRepliesExpanded)
        {
            comment.IsRepliesExpanded = false;
            return;
        }

        comment.IsRepliesExpanded = true;
        if (comment.Replies.Count > 0)
            return;

        await LoadFloorRepliesAsync(comment, reset: true);
    }

    [RelayCommand]
    private async Task LoadMoreRepliesAsync(CommentItemViewModel? comment)
    {
        if (comment is null || comment.IsFloorReply || comment.IsLoadingReplies || !comment.HasMoreReplies)
            return;

        await LoadFloorRepliesAsync(comment, reset: false);
    }

    private async Task LoadFloorRepliesAsync(CommentItemViewModel root, bool reset)
    {
        var tid = !string.IsNullOrWhiteSpace(root.Tid) ? root.Tid : root.CommentId;
        if (string.IsNullOrWhiteSpace(tid))
        {
            if (reset && root.Replies.Count == 0)
                root.IsRepliesExpanded = false;
            return;
        }

        var generation = _listGeneration;
        var nextPage = reset ? 1 : root.LoadedReplyPage + 1;
        root.IsLoadingReplies = true;

        try
        {
            var specialId = !string.IsNullOrWhiteSpace(root.SpecialId) ? root.SpecialId : _resolvedSpecialId;
            if (string.IsNullOrWhiteSpace(specialId) && !string.IsNullOrWhiteSpace(_resolvedMixSongId))
            {
                var lookup = await _commentClient.GetMusicCommentsAsync(_resolvedMixSongId, page: 1, pageSize: 1);
                if (generation != _listGeneration)
                    return;
                if (!string.IsNullOrWhiteSpace(lookup?.ChildrenId))
                {
                    _resolvedSpecialId = lookup.ChildrenId;
                    specialId = lookup.ChildrenId;
                }
            }

            if (string.IsNullOrWhiteSpace(specialId))
            {
                if (reset && root.Replies.Count == 0)
                    root.IsRepliesExpanded = false;
                return;
            }

            var response = await _commentClient.GetFloorCommentsAsync(
                specialId,
                tid,
                _resolvedMixSongId,
                resourceType: "song",
                page: nextPage,
                pageSize: FloorPageSize,
                code: string.IsNullOrWhiteSpace(root.PoolCode) ? null : root.PoolCode);

            if (generation != _listGeneration)
                return;

            var currentUserId = ResolveCurrentUserId();
            if (reset)
                root.Replies.Clear();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var existing in root.Replies)
            {
                if (!string.IsNullOrEmpty(existing.CommentId))
                    seen.Add(existing.CommentId);
            }

            var added = new List<CommentItemViewModel>(response.Comments.Count);
            foreach (var raw in response.Comments)
            {
                var replyVm = new CommentItemViewModel(raw, specialId, currentUserId, isFloorReply: true, rootParent: root);
                if (!string.IsNullOrEmpty(replyVm.CommentId) && !seen.Add(replyVm.CommentId))
                    continue;
                added.Add(replyVm);
            }

            if (added.Count > 0)
                root.Replies.AddRange(added);

            root.LoadedReplyPage = nextPage;
            if (response.Count > root.ReplyCount)
                root.ReplyCount = response.Count;
            if (root.Replies.Count > root.ReplyCount)
                root.ReplyCount = root.Replies.Count;

            var hasMoreByMax = response.MaxPage > 0 && nextPage < response.MaxPage;
            var hasMoreByCount = response.Comments.Count >= FloorPageSize && added.Count > 0;
            root.HasMoreReplies = hasMoreByMax || (response.MaxPage <= 0 && hasMoreByCount);

            if (reset && root.Replies.Count == 0)
                root.IsRepliesExpanded = false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载楼层回复失败: tid={Tid}, page={Page}", tid, nextPage);
            if (reset && root.Replies.Count == 0)
                root.IsRepliesExpanded = false;
            ShowToast(NotificationType.Warning, "加载回复失败", "请稍后重试。");
        }
        finally
        {
            root.IsLoadingReplies = false;
        }
    }

    [RelayCommand]
    private void BeginReply(CommentItemViewModel? target)
    {
        if (target is null)
            return;

        if (!IsLoggedIn)
        {
            LoginRequested?.Invoke(this, EventArgs.Empty);
            ShowToast(NotificationType.Information, "请先登录", "登录酷狗账号后才能回复评论。");
            return;
        }

        _replyRoot = target.IsFloorReply ? target.RootParent ?? target : target;
        ReplyTarget = target;
    }

    [RelayCommand]
    private void CancelReply()
    {
        ReplyTarget = null;
        _replyRoot = null;
    }

    [RelayCommand]
    private void RequestLogin()
    {
        LoginRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task SubmitCommentAsync()
    {
        if (IsSubmitting || !CanViewComments)
            return;

        if (!IsLoggedIn)
        {
            LoginRequested?.Invoke(this, EventArgs.Empty);
            ShowToast(NotificationType.Information, "请先登录", "登录酷狗账号后才能发表评论。");
            return;
        }

        var content = DraftText?.Trim() ?? "";
        if (string.IsNullOrEmpty(content))
            return;

        if (CountCharacters(content) > CommentClient.MaxCommentLength)
        {
            ShowToast(NotificationType.Warning, "字数超出限制", $"评论最多 {CommentClient.MaxCommentLength} 字，请精简后再发送。");
            return;
        }

        var song = _boundSong;
        if (song is null)
            return;

        IsSubmitting = true;
        try
        {
            var mixSongId = await ResolveMixSongIdAsync(song);
            var target = ReplyTarget;
            var root = _replyRoot ?? target;

            if (target is not null && root is not null)
            {
                var specialId = !string.IsNullOrWhiteSpace(root.SpecialId) ? root.SpecialId : _resolvedSpecialId;
                var tid = !string.IsNullOrWhiteSpace(root.Tid) ? root.Tid : root.CommentId;
                var isSubReply = !ReferenceEquals(target, root);
                var pid = isSubReply ? target.CommentId : "0";
                var replyUserName = isSubReply ? target.UserName : null;
                var replyContent = isSubReply ? target.BodyText : null;

                var result = await _commentClient.SendFloorReplyAsync(
                    specialId,
                    tid,
                    content,
                    pid,
                    replyUserName,
                    replyContent,
                    _resolvedSongName,
                    mixSongId,
                    string.IsNullOrWhiteSpace(root.PoolCode) ? null : root.PoolCode);

                if (!result.Accepted)
                {
                    ShowToast(NotificationType.Warning, "回复未发送", result.ErrorMessage ?? "服务端拒绝了该回复，请稍后重试。");
                    return;
                }

                DraftText = "";
                CancelReply();
                root.ReplyCount++;
                root.IsRepliesExpanded = true;
                ShowToast(NotificationType.Success, "回复已发送", "楼层回复已提交。");
                await LoadFloorRepliesAsync(root, reset: true);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(mixSongId))
                {
                    ShowToast(NotificationType.Warning, "无法发表评论", "当前歌曲缺少酷狗曲目标识。");
                    return;
                }

                var result = await _commentClient.SendMusicCommentAsync(
                    mixSongId,
                    content,
                    _resolvedSpecialId,
                    _resolvedSongName);

                if (!result.Accepted)
                {
                    ShowToast(NotificationType.Warning, "发表评论失败", result.ErrorMessage ?? "服务端未接受该评论，请稍后重试。");
                    return;
                }

                DraftText = "";
                TotalCount++;
                CacheCommentCount(_boundSongKey, TotalCount);
                ShowToast(NotificationType.Success, "评论已发布", "你的评论已提交到歌曲评论区。");
                await LoadCommentsAsync(reset: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "发送评论/回复失败。");
            ShowToast(NotificationType.Error, "发送失败", "请检查网络连接后重试。");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    [RelayCommand]
    private async Task DeleteCommentAsync(CommentItemViewModel? item)
    {
        if (_disposed || item is null || !item.CanDelete || string.IsNullOrWhiteSpace(item.CommentId))
            return;

        var specialId = !string.IsNullOrWhiteSpace(item.SpecialId) ? item.SpecialId : _resolvedSpecialId;
        var mixSongId = _resolvedMixSongId;
        var songKey = _boundSongKey;

        var confirmed = await _dialogManager.ConfirmDestructiveAsync(
            item.IsFloorReply ? "删除回复？" : "删除评论？",
            item.IsFloorReply
                ? "确定要删除这条回复吗？删除后将无法恢复。"
                : "确定要删除这条评论吗？删除后将无法恢复。",
            item.IsFloorReply ? "删除回复" : "删除评论");
        if (!confirmed || _disposed)
            return;

        try
        {
            var tid = item.IsFloorReply ? item.Tid : null;
            var result = await _commentClient.DeleteCommentAsync(
                item.CommentId,
                specialId,
                mixSongId,
                tid,
                string.IsNullOrWhiteSpace(item.PoolCode) ? null : item.PoolCode);

            if (!result.Accepted)
            {
                ShowToast(NotificationType.Warning, "删除失败", result.ErrorMessage ?? "服务端未确认删除该评论，请稍后重试。");
                return;
            }

            if (ReferenceEquals(ReplyTarget, item) || ReferenceEquals(_replyRoot, item))
                CancelReply();

            if (item.IsFloorReply && item.RootParent is { } parent)
            {
                parent.Replies.Remove(item);
                parent.ReplyCount = Math.Max(0, parent.ReplyCount - 1);
            }
            else
            {
                Comments.Remove(item);
                StarComments.Remove(item);
                _seenCommentIds.Remove(item.CommentId);
                HasComments = Comments.Count > 0;
                HasStarComments = StarComments.Count > 0;
                if (string.Equals(_boundSongKey, songKey, StringComparison.Ordinal) && TotalCount > 0)
                {
                    TotalCount--;
                    CacheCommentCount(songKey, TotalCount);
                }
            }

            ShowToast(NotificationType.Success, "评论已删除", "已从酷狗评论区移除。");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除评论失败: commentId={CommentId}", item.CommentId);
            ShowToast(NotificationType.Error, "删除失败", "请检查网络连接后重试。");
        }
    }

    [RelayCommand]
    private void OpenImagePreview(CommentImageItem? image)
    {
        if (image is not null && !string.IsNullOrWhiteSpace(image.Url))
            PreviewImageUrl = image.Url;
    }

    [RelayCommand]
    private void CloseImagePreview()
    {
        PreviewImageUrl = null;
    }

    private async Task<string> ResolveMixSongIdAsync(SongItem song)
    {
        if (!string.IsNullOrWhiteSpace(_resolvedMixSongId))
            return _resolvedMixSongId;

        if (song.AlbumAudioId > 0)
        {
            _resolvedMixSongId = song.AlbumAudioId.ToString(CultureInfo.InvariantCulture);
            return _resolvedMixSongId;
        }

        if (string.IsNullOrWhiteSpace(song.Hash))
            return "";

        try
        {
            var albumId = string.IsNullOrWhiteSpace(song.AlbumId) ? "0" : song.AlbumId;
            var privileges = await _songClient.GetPrivilegeLiteAsync(song.Hash, albumId);
            var resolved = privileges is { Count: > 0 } ? ExtractAlbumAudioId(privileges[0]) : 0;
            if (resolved > 0)
            {
                song.AlbumAudioId = resolved;
                _resolvedMixSongId = resolved.ToString(CultureInfo.InvariantCulture);
                return _resolvedMixSongId;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "反查歌曲 AlbumAudioId 失败: hash={Hash}", song.Hash);
        }

        return "";
    }

    private static long ExtractAlbumAudioId(PrivilegeLiteData item)
    {
        if (item.AlbumAudioId > 0)
            return item.AlbumAudioId;
        foreach (var good in item.RelateGoods)
        {
            if (good.AlbumAudioId > 0)
                return good.AlbumAudioId;
        }

        return 0;
    }

    private long ResolveCurrentUserId()
    {
        var session = _sessionManager.Session;
        if (string.IsNullOrWhiteSpace(session.Token) || string.IsNullOrWhiteSpace(session.UserId))
            return 0;

        return long.TryParse(session.UserId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) && uid > 0
            ? uid
            : 0;
    }

    private void CacheCommentCount(string key, int count)
    {
        if (string.IsNullOrEmpty(key))
            return;

        if (_commentCountCache.Count >= MaxCountCacheEntries && !_commentCountCache.ContainsKey(key))
            _commentCountCache.Clear();

        _commentCountCache[key] = Math.Max(0, count);
    }

    private void ShowToast(NotificationType type, string title, string content)
    {
        _toastManager.CreateToast()
            .OfType(type)
            .WithTitle(title)
            .WithContent(content)
            .Dismiss().After(TimeSpan.FromSeconds(3))
            .Queue();
    }

    private static string BuildSongKey(SongItem? song)
    {
        if (song is null)
            return "";

        if (song.AlbumAudioId > 0)
            return $"mxid:{song.AlbumAudioId.ToString(CultureInfo.InvariantCulture)}";

        if (!string.IsNullOrWhiteSpace(song.Hash))
            return $"hash:{song.Hash.Trim().ToLowerInvariant()}";

        if (!string.IsNullOrWhiteSpace(song.LocalFilePath))
            return $"local:{song.LocalFilePath}";

        return $"song:{song.Name}:{song.Singer}";
    }

    private static int CountCharacters(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var count = 0;
        foreach (var _ in text.EnumerateRunes())
            count++;
        return count;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _listGeneration++;
        _countGeneration++;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _messenger.UnregisterAll(this);
    }
}
