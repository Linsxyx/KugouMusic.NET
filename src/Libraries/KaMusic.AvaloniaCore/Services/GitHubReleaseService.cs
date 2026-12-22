using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

public enum ReleaseNoteGroupKind
{
    General,
    Highlights,
    Breaking,
    Features,
    Fixes,
    Improvements,
    Other
}

public sealed record ReleaseNoteGroup(
    string Title,
    ReleaseNoteGroupKind Kind,
    IReadOnlyList<string> Items);

public sealed record ParsedReleaseNotes(
    IReadOnlyList<ReleaseNoteGroup> Groups,
    string Summary,
    string? CompareUrl = null,
    string? Contributors = null);

public sealed record GitHubReleaseInfo(
    string TagName,
    string Title,
    string PublishedAt,
    string Summary,
    string Url,
    bool IsPrerelease = false,
    string? CompareUrl = null,
    IReadOnlyList<ReleaseNoteGroup>? Groups = null,
    string? Contributors = null)
{
    public IReadOnlyList<ReleaseNoteGroup> NoteGroups => Groups ?? [];
}

public interface IGitHubReleaseService
{
    Task<IReadOnlyList<GitHubReleaseInfo>> GetRecentReleasesAsync(int count, CancellationToken cancellationToken = default);
}

public sealed partial class GitHubReleaseService(
    IHttpClientFactory httpClientFactory,
    ILogger<GitHubReleaseService> logger) : IGitHubReleaseService
{
    private const string ReleasesApi = "https://api.github.com/repos/Linsxyx/KugouMusic.NET/releases";
    private const string EmptySummaryFallback = "该版本暂未填写发布说明。";

    public async Task<IReadOnlyList<GitHubReleaseInfo>> GetRecentReleasesAsync(
        int count,
        CancellationToken cancellationToken = default)
    {
        if (count <= 0)
            return [];

        try
        {
            var fetchCount = Math.Clamp(count * 3, count, 30);
            using var client = httpClientFactory.CreateClient(nameof(GitHubReleaseService));
            using var doc = await GetReleaseFeedAsync(client, "1.0", fetchCount, cancellationToken);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            return ParseReleaseFeed(doc.RootElement, count);
        }
        catch (Exception ex)
        {
            logger.LogWarning("加载 GitHub Releases 失败: {Error}", DescribeException(ex));
            return [];
        }
    }

    public static IReadOnlyList<GitHubReleaseInfo> ParseReleaseFeed(JsonElement feed, int count)
    {
        if (count <= 0 || feed.ValueKind != JsonValueKind.Array)
            return [];

        var releases = new List<GitHubReleaseInfo>(Math.Min(count, 10));
        foreach (var item in feed.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || GetBool(item, "draft"))
                continue;

            var tagName = GetString(item, "tag_name").Trim();
            if (!AppReleaseTagRegex().IsMatch(tagName))
                continue;

            var name = GetString(item, "name").Trim();
            var title = string.IsNullOrWhiteSpace(name) ? tagName : name;
            var body = GetString(item, "body");
            var parsed = ParseReleaseNotes(body, tagName);
            var publishedAt = FormatPublishedAt(GetString(item, "published_at"));
            var url = GetString(item, "html_url").Trim();
            var isPrerelease = GetBool(item, "prerelease") || tagName.Contains('-', StringComparison.Ordinal);

            releases.Add(new GitHubReleaseInfo(
                tagName,
                title,
                publishedAt,
                parsed.Summary,
                url,
                isPrerelease,
                parsed.CompareUrl,
                parsed.Groups,
                parsed.Contributors));

            if (releases.Count >= count)
                break;
        }

        return releases;
    }

    public static async Task<JsonDocument> GetReleaseFeedAsync(
        HttpClient client, string appVersion, int count, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ReleasesApi}?per_page={count}");
        request.Headers.UserAgent.ParseAdd($"KA-Music/{appVersion}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static string DescribeException(Exception exception)
    {
        return exception.InnerException is null
            ? $"{exception.GetType().Name}: {exception.Message}"
            : $"{exception.GetType().Name}: {exception.Message} Inner={exception.InnerException.GetType().Name}: {exception.InnerException.Message}";
    }

    private static string GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool GetBool(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.True;
    }

    public static string FormatPublishedAt(string value)
    {
        return DateTimeOffset.TryParse(value, out var date)
            ? date.ToLocalTime().ToString("yyyy-MM-dd")
            : "发布日期未知";
    }

    public static string FormatReleaseSummary(string body) => ParseReleaseNotes(body).Summary;

    public static ParsedReleaseNotes ParseReleaseNotes(string body, string? tagName = null)
    {
        if (string.IsNullOrWhiteSpace(body))
            return new ParsedReleaseNotes([], EmptySummaryFallback);

        var normalized = body.Replace("\r\n", "\n").Replace('\r', '\n');
        var compareUrl = ExtractCompareUrl(normalized);
        var contributors = ExtractContributors(normalized);
        var contentText = ExtractReleaseNotesText(normalized);

        var groups = ParseGroups(contentText, tagName);
        var summary = BuildSummaryText(groups);

        return new ParsedReleaseNotes(groups, summary, compareUrl, contributors);
    }

    private static string? ExtractCompareUrl(string body)
    {
        foreach (var rawLine in body.Split('\n'))
        {
            var match = FullChangelogLineRegex().Match(rawLine.Trim());
            if (match.Success)
                return match.Groups["url"].Value.Trim();
        }

        return null;
    }

    private static string? ExtractContributors(string body)
    {
        foreach (var rawLine in body.Split('\n'))
        {
            var trimmed = rawLine.Trim().TrimStart('>').Trim();
            var match = ContributorsLineRegex().Match(trimmed);
            if (match.Success)
                return match.Groups["names"].Value.Trim();
        }

        return null;
    }

    private static string ExtractReleaseNotesText(string body)
    {
        var namedSections = ExtractNamedChangelogSections(body);
        if (!string.IsNullOrWhiteSpace(namedSections))
            return namedSections;

        return RemoveDownloadSections(body);
    }

    private static string ExtractNamedChangelogSections(string body)
    {
        var lines = body.Split('\n');
        var output = new List<string>();
        var capturing = false;
        var sectionLevel = 0;

        foreach (var rawLine in lines)
        {
            var heading = MarkdownHeadingRegex().Match(rawLine);
            if (heading.Success)
            {
                var level = heading.Groups["marks"].Value.Length;
                var cleanTitle = NormalizeHeadingTitle(heading.Groups["title"].Value);

                if (capturing && level <= sectionLevel)
                    capturing = false;

                if (!capturing)
                {
                    if (HighlightsHeadingRegex().IsMatch(cleanTitle))
                    {
                        capturing = true;
                        sectionLevel = level;
                        output.Add("### 更新亮点");
                        continue;
                    }

                    if (ChangelogHeadingRegex().IsMatch(cleanTitle))
                    {
                        capturing = true;
                        sectionLevel = level;
                        continue;
                    }
                }
            }

            if (capturing)
                output.Add(rawLine);
        }

        return string.Join('\n', output);
    }

    private static string RemoveDownloadSections(string body)
    {
        var lines = new List<string>();
        var skipping = false;
        var skipLevel = 0;

        foreach (var rawLine in body.Split('\n'))
        {
            var heading = MarkdownHeadingRegex().Match(rawLine);
            if (heading.Success)
            {
                var level = heading.Groups["marks"].Value.Length;
                var cleanTitle = NormalizeHeadingTitle(heading.Groups["title"].Value);

                if (DownloadHeadingRegex().IsMatch(cleanTitle))
                {
                    skipping = true;
                    skipLevel = level;
                    continue;
                }

                if (skipping)
                {
                    if (level <= skipLevel || IsReleaseSubheadingBoundary(cleanTitle))
                        skipping = false;
                    else
                        continue;
                }
            }

            if (skipping)
                continue;

            lines.Add(rawLine);
        }

        return string.Join('\n', lines);
    }

    private static bool IsReleaseSubheadingBoundary(string cleanTitle)
    {
        return VersionOnlyHeadingRegex().IsMatch(cleanTitle)
               || HighlightsHeadingRegex().IsMatch(cleanTitle)
               || ChangelogHeadingRegex().IsMatch(cleanTitle)
               || ClassifyGroupHeading(cleanTitle).Kind != ReleaseNoteGroupKind.General;
    }

    private static IReadOnlyList<ReleaseNoteGroup> ParseGroups(string text, string? tagName)
    {
        var builders = new List<(string Title, ReleaseNoteGroupKind Kind, List<string> Items)>();
        (string Title, ReleaseNoteGroupKind Kind, List<string> Items)? current = null;
        var inCodeFence = false;

        foreach (var rawLine in text.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inCodeFence = !inCodeFence;
                continue;
            }

            if (inCodeFence || string.IsNullOrWhiteSpace(trimmed))
                continue;

            if (FullChangelogLineRegex().IsMatch(trimmed)
                || MarkdownHorizontalRuleRegex().IsMatch(trimmed)
                || MarkdownTableRowRegex().IsMatch(trimmed))
                continue;

            var unquoted = trimmed.TrimStart('>').Trim();
            if (ContributorsLineRegex().IsMatch(unquoted) || MetadataHintLineRegex().IsMatch(unquoted))
                continue;

            var heading = MarkdownHeadingRegex().Match(trimmed);
            if (heading.Success)
            {
                var cleanTitle = NormalizeHeadingTitle(heading.Groups["title"].Value);
                if (string.IsNullOrWhiteSpace(cleanTitle)
                    || IsRedundantVersionHeading(cleanTitle, tagName)
                    || ChangelogHeadingRegex().IsMatch(cleanTitle)
                    || DownloadHeadingRegex().IsMatch(cleanTitle))
                    continue;

                var (displayTitle, kind) = ClassifyGroupHeading(cleanTitle);
                current = GetOrCreateGroup(builders, displayTitle, kind);
                continue;
            }

            if (IsDownloadLine(trimmed))
                continue;

            var itemText = CleanItemText(trimmed);
            if (string.IsNullOrWhiteSpace(itemText) || IsRedundantVersionHeading(itemText, tagName))
                continue;

            current ??= GetOrCreateGroup(builders, "更新内容", ReleaseNoteGroupKind.General);
            if (!current.Value.Items.Contains(itemText, StringComparer.Ordinal))
                current.Value.Items.Add(itemText);
        }

        return builders
            .Where(group => group.Items.Count > 0)
            .Select(group => new ReleaseNoteGroup(group.Title, group.Kind, group.Items))
            .ToList();
    }

    private static (string Title, ReleaseNoteGroupKind Kind, List<string> Items) GetOrCreateGroup(
        List<(string Title, ReleaseNoteGroupKind Kind, List<string> Items)> builders,
        string title,
        ReleaseNoteGroupKind kind)
    {
        foreach (var existing in builders)
        {
            if (existing.Kind == kind && string.Equals(existing.Title, title, StringComparison.Ordinal))
                return existing;
        }

        var created = (title, kind, new List<string>());
        builders.Add(created);
        return created;
    }

    private static (string Title, ReleaseNoteGroupKind Kind) ClassifyGroupHeading(string cleanTitle)
    {
        if (HighlightsHeadingRegex().IsMatch(cleanTitle))
            return ("更新亮点", ReleaseNoteGroupKind.Highlights);
        if (BreakingGroupRegex().IsMatch(cleanTitle))
            return ("破坏性变更", ReleaseNoteGroupKind.Breaking);
        if (FeatureGroupRegex().IsMatch(cleanTitle))
            return ("新功能", ReleaseNoteGroupKind.Features);
        if (FixGroupRegex().IsMatch(cleanTitle))
            return ("问题修复", ReleaseNoteGroupKind.Fixes);
        if (ImprovementGroupRegex().IsMatch(cleanTitle))
            return ("性能优化与改进", ReleaseNoteGroupKind.Improvements);
        if (OtherGroupRegex().IsMatch(cleanTitle))
            return ("其他变更", ReleaseNoteGroupKind.Other);

        return (cleanTitle, ReleaseNoteGroupKind.General);
    }

    private static string BuildSummaryText(IReadOnlyList<ReleaseNoteGroup> groups)
    {
        if (groups.Count == 0)
            return EmptySummaryFallback;

        const int maxLines = 6;
        var lines = new List<string>(maxLines);
        var showGroupPrefix = groups.Count > 1 || groups[0].Kind != ReleaseNoteGroupKind.General;

        foreach (var group in groups)
        {
            foreach (var item in group.Items)
            {
                lines.Add(showGroupPrefix ? $"[{group.Title}] {item}" : item);
                if (lines.Count >= maxLines)
                    break;
            }

            if (lines.Count >= maxLines)
                break;
        }

        return lines.Count == 0 ? EmptySummaryFallback : string.Join(Environment.NewLine, lines);
    }

    private static string NormalizeHeadingTitle(string rawTitle)
    {
        var text = MarkdownImageRegex().Replace(rawTitle, string.Empty);
        text = MarkdownLinkRegex().Replace(text, "$1");
        text = MarkdownInlineWrapRegex().Replace(text, "$1$2$3$4");
        text = text.Trim().Trim('#').Trim();
        text = LeadingDecorationRegex().Replace(text, string.Empty);
        return text.Trim();
    }

    private static string CleanItemText(string rawLine)
    {
        var text = rawLine.Trim();
        text = text.TrimStart('>').Trim();
        text = ListMarkerRegex().Replace(text, string.Empty);
        text = MarkdownImageRegex().Replace(text, string.Empty);
        text = MarkdownLinkRegex().Replace(text, "$1");
        text = MarkdownInlineWrapRegex().Replace(text, "$1$2$3$4");
        text = text.Replace("`", string.Empty);
        text = MultiWhitespaceRegex().Replace(text, " ");
        return text.Trim();
    }

    private static bool IsRedundantVersionHeading(string text, string? tagName)
    {
        if (VersionOnlyHeadingRegex().IsMatch(text))
            return true;

        if (!string.IsNullOrWhiteSpace(tagName)
            && string.Equals(text.Trim(), tagName.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static bool IsDownloadLine(string line)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return false;

        return DownloadLineRegex().IsMatch(trimmed);
    }

    [GeneratedRegex(@"^v\d", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AppReleaseTagRegex();

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]+\)", RegexOptions.Compiled)]
    private static partial Regex MarkdownImageRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)", RegexOptions.Compiled)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*|__([^_]+)__|~~([^~]+)~~|(?<!\*)\*([^*\n]+)\*(?!\*)", RegexOptions.Compiled)]
    private static partial Regex MarkdownInlineWrapRegex();

    [GeneratedRegex(@"^(?:[-*+•]\s+|\d+\.\s+)", RegexOptions.Compiled)]
    private static partial Regex ListMarkerRegex();

    [GeneratedRegex(@"^[^\p{L}\p{N}]+", RegexOptions.Compiled)]
    private static partial Regex LeadingDecorationRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"^(?<marks>#{1,6})\s+(?<title>.+?)\s*$", RegexOptions.Compiled)]
    private static partial Regex MarkdownHeadingRegex();

    [GeneratedRegex(@"^(?:[-*_]\s*){3,}$", RegexOptions.Compiled)]
    private static partial Regex MarkdownHorizontalRuleRegex();

    [GeneratedRegex(@"^\|.*\|$", RegexOptions.Compiled)]
    private static partial Regex MarkdownTableRowRegex();

    [GeneratedRegex(@"^(?:更新亮点|版本亮点|亮点|highlights?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HighlightsHeadingRegex();

    [GeneratedRegex(@"^(?:更新日志|更新内容|变更内容|变更记录|what'?s\s+changed|changelog|release\s+notes?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ChangelogHeadingRegex();

    [GeneratedRegex(@"^(?:下载|安装包下载|downloads?|installation|installers?|assets?|安装包|安装文件)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DownloadHeadingRegex();

    [GeneratedRegex(@"^(?:破坏性变更|不兼容变更|breaking\s+changes?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BreakingGroupRegex();

    [GeneratedRegex(@"^(?:新功能|新增功能|新增|features?|new\s+features?|added|what'?s\s+new)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FeatureGroupRegex();

    [GeneratedRegex(@"^(?:问题修复|错误修复|修复|bug\s*fixes?|fixes?|fixed)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FixGroupRegex();

    [GeneratedRegex(@"^(?:性能优化与改进|性能优化|性能改进|优化与改进|优化|改进|重构|improvements?|enhancements?|performance|refactors?|changed)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ImprovementGroupRegex();

    [GeneratedRegex(@"^(?:其他变更|其他更新|其他|other\s+changes?|others?|misc|miscellaneous)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OtherGroupRegex();

    [GeneratedRegex(@"^v?\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VersionOnlyHeadingRegex();

    [GeneratedRegex(@"^\*{0,2}(?:Full\s+Changelog|完整变更记录)\*{0,2}\s*[:：]\s*(?:\[[^\]]+\]\((?<url>https?://[^)\s]+)\)|(?<url>https?://\S+))\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FullChangelogLineRegex();

    [GeneratedRegex(@"^感谢本版本贡献者\s*[:：]\s*(?<names>.+)$", RegexOptions.Compiled)]
    private static partial Regex ContributorsLineRegex();

    [GeneratedRegex(@"^(?:提示|注|注意|Note)\s*[:：].*(?:nupkg|releases\.\*\.json|自动更新元数据|普通用户无需手动下载)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetadataHintLineRegex();

    [GeneratedRegex(@"^[-*+]\s*(?:windows|linux|android|ios|ipados|macos|mac|osx|download|下载|安装包)[^:：]*[:：]\s*(?:\[.+?\]\(.+?\)|https?://\S+|.+\.(?:apk|ipa|exe|msi|zip|appimage|pkg|dmg|deb|rpm|tar\.gz|nupkg))\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DownloadLineRegex();
}
