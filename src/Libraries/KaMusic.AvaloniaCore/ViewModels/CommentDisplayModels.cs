using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using KuGou.Net.Abstractions.Models;

namespace KugouAvaloniaPlayer.ViewModels;

public sealed record CommentImageItem(string Url, int Width, int Height);

/// <summary>单条评论/楼层回复的可观察展示项，支持内联展开楼层回复与引用拆分。</summary>
public sealed partial class CommentItemViewModel : ObservableObject
{
    private static readonly Regex ReplyQuoteRegex = new(
        @"//@([^\r\n:：]+)[:：]([\s\S]*)",
        RegexOptions.Compiled);

    public CommentItemViewModel(
        MusicCommentItem raw,
        string fallbackSpecialId,
        long currentUserId,
        bool isFloorReply = false,
        CommentItemViewModel? rootParent = null)
    {
        CommentId = raw.ResolvedId;
        Tid = !string.IsNullOrWhiteSpace(raw.Tid) ? raw.Tid : CommentId;
        Pid = raw.Pid;
        OriginalCommentId = raw.OriginalCommentId;
        SpecialId = !string.IsNullOrWhiteSpace(raw.SpecialChildId) ? raw.SpecialChildId : fallbackSpecialId;
        PoolCode = raw.PoolCode;
        UserId = raw.UserId;
        UserName = string.IsNullOrWhiteSpace(raw.UserName) ? "匿名用户" : raw.UserName;
        UserPic = raw.UserPic;
        RawContent = raw.Content ?? "";
        AddTime = raw.AddTime ?? "";
        DisplayTime = FormatCommentTime(AddTime);
        Location = string.IsNullOrWhiteSpace(raw.Location) ? "" : raw.Location.Trim();
        LikeCount = Math.Max(0, raw.LikeCount > 0 ? raw.LikeCount : raw.Like?.Count ?? 0);
        ReplyCount = Math.Max(0, raw.ReplyNum);
        IsStar = raw.IsStar;
        IsHot = raw.IsHot;
        IsFloorReply = isFloorReply;
        RootParent = rootParent;
        CanDelete = currentUserId > 0 && raw.UserId > 0 && raw.UserId == currentUserId && !string.IsNullOrWhiteSpace(CommentId);

        var hasQuoteHint = isFloorReply ||
                           raw.IsReply ||
                           (!string.IsNullOrWhiteSpace(Pid) && Pid != "0") ||
                           !string.IsNullOrWhiteSpace(OriginalCommentId);
        var (body, quoteAuthor, quoteContent) = SplitQuote(RawContent, hasQuoteHint);
        BodyText = body;
        QuotedAuthor = quoteAuthor;
        QuotedContent = quoteContent;

        if (raw.Images is { Count: > 0 })
        {
            var list = new List<CommentImageItem>(raw.Images.Count);
            foreach (var img in raw.Images)
            {
                if (!string.IsNullOrWhiteSpace(img.Url))
                    list.Add(new CommentImageItem(img.Url, img.Width, img.Height));
            }

            Images = list;
        }
        else
        {
            Images = [];
        }

        Replies.CollectionChanged += OnRepliesCollectionChanged;
    }

    private void OnRepliesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasReplies));
        OnPropertyChanged(nameof(ShowRepliesPanel));
        OnPropertyChanged(nameof(ExpandRepliesLabel));
    }

    public string CommentId { get; }
    public string Tid { get; }
    public string Pid { get; }
    public string OriginalCommentId { get; }
    public string SpecialId { get; }
    public string PoolCode { get; }
    public long UserId { get; }
    public string UserName { get; }
    public string? UserPic { get; }
    public string RawContent { get; }
    public string BodyText { get; }
    public string? QuotedAuthor { get; }
    public string? QuotedContent { get; }
    public bool HasQuote => !string.IsNullOrWhiteSpace(QuotedAuthor) && !string.IsNullOrWhiteSpace(QuotedContent);
    public bool HasBodyText => !string.IsNullOrWhiteSpace(BodyText);
    public string AddTime { get; }
    public string DisplayTime { get; }
    public string Location { get; }
    public bool HasLocation => !string.IsNullOrWhiteSpace(Location);
    public string MetaText => HasLocation
        ? (string.IsNullOrWhiteSpace(DisplayTime) ? Location : $"{DisplayTime} · {Location}")
        : DisplayTime;
    public int LikeCount { get; }
    public bool HasLikes => LikeCount > 0;
    public string LikeCountText => FormatCompactCount(LikeCount);
    public bool IsStar { get; }
    public bool IsHot { get; }
    public bool ShowBadge => IsStar || IsHot;
    public string BadgeText => IsStar ? "歌手说" : IsHot ? "热评" : "";
    public bool IsFloorReply { get; }
    public CommentItemViewModel? RootParent { get; }
    public bool CanDelete { get; }
    public IReadOnlyList<CommentImageItem> Images { get; }
    public bool HasImages => Images.Count > 0;

    public AvaloniaList<CommentItemViewModel> Replies { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReplies))]
    [NotifyPropertyChangedFor(nameof(ExpandRepliesLabel))]
    public partial int ReplyCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandRepliesLabel))]
    [NotifyPropertyChangedFor(nameof(ShowRepliesPanel))]
    public partial bool IsRepliesExpanded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandRepliesLabel))]
    [NotifyPropertyChangedFor(nameof(ShowRepliesPanel))]
    public partial bool IsLoadingReplies { get; set; }

    [ObservableProperty]
    public partial bool HasMoreReplies { get; set; }

    public int LoadedReplyPage { get; set; }

    public bool HasReplies => !IsFloorReply && (ReplyCount > 0 || Replies.Count > 0);
    public bool ShowRepliesPanel => !IsFloorReply && IsRepliesExpanded && (Replies.Count > 0 || IsLoadingReplies);

    public string ExpandRepliesLabel => IsLoadingReplies
        ? "正在加载回复…"
        : IsRepliesExpanded
            ? "收起回复"
            : $"展开 {Math.Max(ReplyCount, Replies.Count)} 条回复";

    public static (string Body, string? QuoteAuthor, string? QuoteContent) SplitQuote(string content, bool allowQuote)
    {
        if (!allowQuote || string.IsNullOrEmpty(content))
            return (content, null, null);

        var match = ReplyQuoteRegex.Match(content);
        if (!match.Success)
            return (content, null, null);

        var body = content[..match.Index].TrimEnd();
        var author = match.Groups[1].Value.Trim();
        var quoted = match.Groups[2].Value.Trim();
        return string.IsNullOrEmpty(author) ? (content, null, null) : (body, author, quoted);
    }

    public static string FormatCompactCount(int count)
    {
        if (count <= 0)
            return "";
        if (count < 10_000)
            return count.ToString(CultureInfo.InvariantCulture);
        if (count < 100_000)
            return $"{count / 10_000.0:0.0}万";
        return $"{count / 10_000}万";
    }

    public static string FormatBadgeCount(int count)
    {
        if (count <= 0)
            return "";
        return count > 999 ? "999+" : count.ToString(CultureInfo.InvariantCulture);
    }

    public static string FormatCommentTime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var trimmed = raw.Trim();
        if (DateTimeOffset.TryParseExact(
                trimmed,
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsedLocal))
        {
            var beijing = new DateTimeOffset(parsedLocal.DateTime, TimeSpan.FromHours(8)).ToLocalTime();
            return FormatRelativeDate(beijing);
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
            return FormatRelativeDate(parsed.ToLocalTime());

        return trimmed;
    }

    private static string FormatRelativeDate(DateTimeOffset localTime)
    {
        var now = DateTimeOffset.Now;
        var diff = now - localTime;
        if (diff.TotalMinutes < 1 && diff.TotalSeconds >= -60)
            return "刚刚";
        if (diff.TotalMinutes < 60 && diff.TotalMinutes >= 1)
            return $"{(int)diff.TotalMinutes} 分钟前";
        if (localTime.Date == now.Date)
            return localTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (localTime.Year == now.Year)
            return localTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        return localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
