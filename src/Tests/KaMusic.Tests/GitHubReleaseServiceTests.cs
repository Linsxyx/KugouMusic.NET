using System.Text.Json;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Tests;

public sealed class GitHubReleaseServiceTests
{
    [Fact]
    public void ParseReleaseNotes_LegacyBodyWithAndroidAndIosDownloads_StripsDownloadSectionAndStaleVersionHeading()
    {
        const string legacyV514Body = """
            ## 下载

            - Windows x64: [KugouAvaloniaPlayer-win-x64.msi](https://github.com/Linsxyx/KugouMusic.NET/releases/download/v5.1.4/KugouAvaloniaPlayer-win-x64.msi)
            - macOS Apple Silicon: [KugouAvaloniaPlayer-mac-arm64-Setup.pkg](https://github.com/Linsxyx/KugouMusic.NET/releases/download/v5.1.4/KugouAvaloniaPlayer-mac-arm64-Setup.pkg)
            - Android 64位 (arm64-v8a): [KaMusic-android-arm64-v8a.apk](https://github.com/Linsxyx/KugouMusic.NET/releases/download/v5.1.4/KaMusic-android-arm64-v8a.apk)
            - Android 32位 (armeabi-v7a): [KaMusic-android-armeabi-v7a.apk](https://github.com/Linsxyx/KugouMusic.NET/releases/download/v5.1.4/KaMusic-android-armeabi-v7a.apk)
            - iOS ARM64 (无签 IPA): [KaMusic-ios-arm64-unsigned.ipa](https://github.com/Linsxyx/KugouMusic.NET/releases/download/v5.1.4/KaMusic-ios-arm64-unsigned.ipa)

            ### v5.1.3
            - 支持多平台每日推荐
            - 新增一个实验性移动端版本
            - 修复部分已知问题
            """;

        var parsed = GitHubReleaseService.ParseReleaseNotes(legacyV514Body, "v5.1.4");

        var group = Assert.Single(parsed.Groups);
        Assert.Equal(ReleaseNoteGroupKind.General, group.Kind);
        Assert.Equal(
            ["支持多平台每日推荐", "新增一个实验性移动端版本", "修复部分已知问题"],
            group.Items);

        Assert.DoesNotContain("arm64", parsed.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("iOS", parsed.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("v5.1.3", parsed.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseReleaseNotes_StructuredTemplate_ExtractsGroupsCompareUrlContributorsAndStripsTable()
    {
        const string structuredBody = """
            ## 更新亮点

            - 带来全新结构化更新日志与 **自动归类** 体验

            ## 更新内容

            ### 新功能
            - **Android**：实现悬浮窗歌词并保留 `arm64_v8a` 标识
            - 添加 __macOS__ 应用程序菜单，支持 *设置* 与 ~~旧入口~~

            ### 问题修复
            - 修复队列切换时预加载失效的问题 (#122, @chenzy0423)

            ### 性能优化与改进
            - **移动端**：优化后台休眠与图片缓存裁剪

            > 感谢本版本贡献者：@chenzy0423

            ## 安装包下载

            | 平台 | 架构 | 推荐安装包 | 便携 / 压缩包 |
            | --- | --- | --- | --- |
            | Windows | x64 | [Setup.exe](https://example.com/setup.exe) | [Portable.zip](https://example.com/portable.zip) |
            | iOS | ARM64 | [无签 .ipa](https://example.com/app.ipa) | 需自签安装 |

            > 提示：附件中的 `*.nupkg` 与 `releases.*.json` 为桌面端自动更新元数据，普通用户无需手动下载。

            **Full Changelog**: https://github.com/Linsxyx/KugouMusic.NET/compare/v5.1.4...v5.1.5
            """;

        var parsed = GitHubReleaseService.ParseReleaseNotes(structuredBody, "v5.1.5");

        Assert.Equal("https://github.com/Linsxyx/KugouMusic.NET/compare/v5.1.4...v5.1.5", parsed.CompareUrl);
        Assert.Equal("@chenzy0423", parsed.Contributors);
        Assert.Equal(4, parsed.Groups.Count);

        Assert.Equal(ReleaseNoteGroupKind.Highlights, parsed.Groups[0].Kind);
        Assert.Equal(["带来全新结构化更新日志与 自动归类 体验"], parsed.Groups[0].Items);

        Assert.Equal(ReleaseNoteGroupKind.Features, parsed.Groups[1].Kind);
        Assert.Equal(
            [
                "Android：实现悬浮窗歌词并保留 arm64_v8a 标识",
                "添加 macOS 应用程序菜单，支持 设置 与 旧入口"
            ],
            parsed.Groups[1].Items);

        Assert.Equal(ReleaseNoteGroupKind.Fixes, parsed.Groups[2].Kind);
        Assert.Equal(["修复队列切换时预加载失效的问题 (#122, @chenzy0423)"], parsed.Groups[2].Items);

        Assert.Equal(ReleaseNoteGroupKind.Improvements, parsed.Groups[3].Kind);
        Assert.Equal(["移动端：优化后台休眠与图片缓存裁剪"], parsed.Groups[3].Items);

        Assert.DoesNotContain("Setup.exe", parsed.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nupkg", parsed.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Full Changelog", parsed.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[新功能]", parsed.Summary);
    }

    [Fact]
    public void ParseReleaseFeed_FiltersDraftsAndNonAppTagsAndMarksPrereleases()
    {
        const string json = """
            [
              {
                "tag_name": "v5.2.0-draft",
                "name": "v5.2.0-draft",
                "draft": true,
                "prerelease": false,
                "published_at": "2026-12-20T10:00:00Z",
                "html_url": "https://github.com/Linsxyx/KugouMusic.NET/releases/tag/v5.2.0-draft",
                "body": "## 更新内容\n- draft"
              },
              {
                "tag_name": "cli-v0.4.2",
                "name": "cli-v0.4.2",
                "draft": false,
                "prerelease": false,
                "published_at": "2026-12-20T09:00:00Z",
                "html_url": "https://github.com/Linsxyx/KugouMusic.NET/releases/tag/cli-v0.4.2",
                "body": "## 更新内容\n- cli"
              },
              {
                "tag_name": "v5.2.0-beta.1",
                "name": "",
                "draft": false,
                "prerelease": false,
                "published_at": "2026-12-20T08:00:00Z",
                "html_url": "https://github.com/Linsxyx/KugouMusic.NET/releases/tag/v5.2.0-beta.1",
                "body": "## 更新内容\n### 新功能\n- 测试预发布标记"
              },
              {
                "tag_name": "v5.1.5",
                "name": "v5.1.5",
                "draft": false,
                "prerelease": false,
                "published_at": "2026-12-19T08:00:00Z",
                "html_url": "https://github.com/Linsxyx/KugouMusic.NET/releases/tag/v5.1.5",
                "body": "## 更新内容\n### 问题修复\n- 正式版修复"
              },
              {
                "tag_name": "v5.1.4",
                "name": "v5.1.4",
                "draft": false,
                "prerelease": false,
                "published_at": "2026-12-18T08:00:00Z",
                "html_url": "https://github.com/Linsxyx/KugouMusic.NET/releases/tag/v5.1.4",
                "body": ""
              }
            ]
            """;

        using var doc = JsonDocument.Parse(json);
        var releases = GitHubReleaseService.ParseReleaseFeed(doc.RootElement, count: 2);

        Assert.Equal(2, releases.Count);
        Assert.Equal("v5.2.0-beta.1", releases[0].TagName);
        Assert.Equal("v5.2.0-beta.1", releases[0].Title);
        Assert.True(releases[0].IsPrerelease);

        Assert.Equal("v5.1.5", releases[1].TagName);
        Assert.False(releases[1].IsPrerelease);
        Assert.Single(releases[1].NoteGroups);
    }

    [Fact]
    public void ReleaseNoteItemViewModel_SupportsPreviewCollapseExpandAndLinks()
    {
        var openedUrls = new List<string>();
        var release = new GitHubReleaseInfo(
            TagName: "v5.1.5",
            Title: "v5.1.5",
            PublishedAt: "2026-12-20",
            Summary: "summary",
            Url: "https://github.com/Linsxyx/KugouMusic.NET/releases/tag/v5.1.5",
            IsPrerelease: false,
            CompareUrl: "https://github.com/Linsxyx/KugouMusic.NET/compare/v5.1.4...v5.1.5",
            Groups:
            [
                new ReleaseNoteGroup("新功能", ReleaseNoteGroupKind.Features, ["A1", "A2", "A3"]),
                new ReleaseNoteGroup("问题修复", ReleaseNoteGroupKind.Fixes, ["B1", "B2", "B3"])
            ],
            Contributors: "@chenzy0423");

        var vm = new ReleaseNoteItemViewModel(release, openedUrls.Add, isLatest: false, isCurrentVersion: true, index: 1);

        Assert.True(vm.CanToggleExpand);
        Assert.False(vm.IsExpanded);
        Assert.Equal("展开其余 2 项", vm.ExpandToggleText);
        Assert.Equal(4, vm.VisibleGroups.Sum(g => g.Items.Count));
        Assert.Equal(["B1"], vm.VisibleGroups[1].Items);

        vm.ToggleExpandCommand.Execute(null);

        Assert.True(vm.IsExpanded);
        Assert.Equal("收起", vm.ExpandToggleText);
        Assert.Equal(6, vm.VisibleGroups.Sum(g => g.Items.Count));

        vm.OpenReleaseCommand.Execute(null);
        vm.OpenCompareCommand.Execute(null);

        Assert.Equal([release.Url, release.CompareUrl!], openedUrls);
        Assert.True(ReleaseNoteItemViewModel.IsVersionMatch("v5.1.5", "5.1.5"));
        Assert.True(ReleaseNoteItemViewModel.IsVersionMatch("V5.1.5", "5.1.5+abc123"));
        Assert.False(ReleaseNoteItemViewModel.IsVersionMatch("v5.1.5", "未知"));
    }
}
