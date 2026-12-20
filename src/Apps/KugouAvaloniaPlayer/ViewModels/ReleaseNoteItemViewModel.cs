using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KugouAvaloniaPlayer.Services;

namespace KugouAvaloniaPlayer.ViewModels;

public sealed class ReleaseNoteGroupViewModel(
    string title,
    ReleaseNoteGroupKind kind,
    IReadOnlyList<string> items,
    bool showHeader)
{
    public string Title { get; } = title;
    public ReleaseNoteGroupKind Kind { get; } = kind;
    public IReadOnlyList<string> Items { get; } = items;
    public bool ShowHeader { get; } = showHeader;

    public bool IsHighlight => Kind == ReleaseNoteGroupKind.Highlights;
    public bool IsBreaking => Kind == ReleaseNoteGroupKind.Breaking;
    public bool IsFeature => Kind == ReleaseNoteGroupKind.Features;
    public bool IsFix => Kind == ReleaseNoteGroupKind.Fixes;
    public bool IsImprovement => Kind == ReleaseNoteGroupKind.Improvements;
    public bool IsNeutral => Kind is ReleaseNoteGroupKind.General or ReleaseNoteGroupKind.Other;
}

public sealed partial class ReleaseNoteItemViewModel : ObservableObject
{
    private const int LatestPreviewLimit = 8;
    private const int HistoryPreviewLimit = 4;

    private readonly Action<string> _openUrl;
    private readonly IReadOnlyList<ReleaseNoteGroupViewModel> _allGroups;
    private readonly IReadOnlyList<ReleaseNoteGroupViewModel> _collapsedGroups;
    private readonly int _hiddenItemCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleGroups))]
    [NotifyPropertyChangedFor(nameof(ExpandToggleText))]
    public partial bool IsExpanded { get; set; }

    public ReleaseNoteItemViewModel(
        GitHubReleaseInfo release,
        Action<string> openUrl,
        bool isLatest = false,
        bool isCurrentVersion = false,
        int index = 0)
    {
        _openUrl = openUrl;
        TagName = release.TagName;
        Title = release.Title;
        PublishedAt = release.PublishedAt;
        Summary = release.Summary;
        Url = release.Url;
        CompareUrl = release.CompareUrl;
        Contributors = release.Contributors;
        IsLatest = isLatest;
        IsCurrentVersion = isCurrentVersion;
        IsPrerelease = release.IsPrerelease;

        var rawGroups = release.NoteGroups;
        var showHeaders = rawGroups.Count > 1
                          || (rawGroups.Count == 1 && rawGroups[0].Kind != ReleaseNoteGroupKind.General);

        var all = new List<ReleaseNoteGroupViewModel>(rawGroups.Count);
        var totalItems = 0;
        foreach (var group in rawGroups)
        {
            if (group.Items.Count == 0)
                continue;

            all.Add(new ReleaseNoteGroupViewModel(group.Title, group.Kind, group.Items, showHeaders));
            totalItems += group.Items.Count;
        }

        _allGroups = all;
        var previewLimit = index == 0 ? LatestPreviewLimit : HistoryPreviewLimit;
        _collapsedGroups = BuildPreviewGroups(all, previewLimit);
        _hiddenItemCount = Math.Max(0, totalItems - previewLimit);
        IsExpanded = _hiddenItemCount == 0;
    }

    public string TagName { get; }
    public string Title { get; }
    public string PublishedAt { get; }
    public string Summary { get; }
    public string Url { get; }
    public string? CompareUrl { get; }
    public string? Contributors { get; }
    public bool IsLatest { get; }
    public bool IsCurrentVersion { get; }
    public bool IsPrerelease { get; }

    public bool IsHighlightedNode => IsLatest || IsCurrentVersion;
    public bool HasStructuredGroups => _allGroups.Count > 0;
    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
    public bool HasCompareUrl => !string.IsNullOrWhiteSpace(CompareUrl);
    public bool HasContributors => !string.IsNullOrWhiteSpace(Contributors);
    public bool CanToggleExpand => _hiddenItemCount > 0;
    public bool HasFooterRow => CanToggleExpand || HasCompareUrl || HasContributors;

    public IReadOnlyList<ReleaseNoteGroupViewModel> VisibleGroups => IsExpanded ? _allGroups : _collapsedGroups;

    public string ExpandToggleText => IsExpanded
        ? "收起"
        : $"展开其余 {_hiddenItemCount} 项";

    public string ContributorsDisplay => HasContributors ? $"贡献者：{Contributors}" : string.Empty;

    [RelayCommand]
    private void ToggleExpand()
    {
        if (CanToggleExpand)
            IsExpanded = !IsExpanded;
    }

    [RelayCommand]
    private void OpenRelease()
    {
        if (HasUrl)
            _openUrl(Url);
    }

    [RelayCommand]
    private void OpenCompare()
    {
        if (!string.IsNullOrWhiteSpace(CompareUrl))
            _openUrl(CompareUrl);
    }

    public static bool IsVersionMatch(string tagName, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(tagName) || string.IsNullOrWhiteSpace(currentVersion))
            return false;

        var normalizedTag = NormalizeVersion(tagName);
        var normalizedCurrent = NormalizeVersion(currentVersion);
        return !string.IsNullOrEmpty(normalizedTag)
               && string.Equals(normalizedTag, normalizedCurrent, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeVersion(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..].Trim();

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
            trimmed = trimmed[..plusIndex];

        return trimmed;
    }

    private static IReadOnlyList<ReleaseNoteGroupViewModel> BuildPreviewGroups(
        IReadOnlyList<ReleaseNoteGroupViewModel> groups,
        int limit)
    {
        if (groups.Count == 0 || limit <= 0)
            return [];

        var preview = new List<ReleaseNoteGroupViewModel>(groups.Count);
        var remaining = limit;

        foreach (var group in groups)
        {
            if (remaining <= 0)
                break;

            if (group.Items.Count <= remaining)
            {
                preview.Add(group);
                remaining -= group.Items.Count;
                continue;
            }

            var sliced = new List<string>(remaining);
            for (var i = 0; i < remaining; i++)
                sliced.Add(group.Items[i]);

            preview.Add(new ReleaseNoteGroupViewModel(group.Title, group.Kind, sliced, group.ShowHeader));
            remaining = 0;
        }

        return preview;
    }
}
