using System.Text.Json;
using KugouAvaloniaPlayer.Services;
using Semver;

namespace KaMusic.Mobile.Services;

internal sealed record MobileRelease(string TagName, string HtmlUrl, string PublishedAt, string Summary, ApkAsset Asset)
{
    internal const string ReleasesUrl = "https://github.com/Linsxyx/KugouMusic.NET/releases";

    internal static MobileRelease? FindUpdate(JsonElement feed, SemVersion current, IReadOnlyList<string> abis)
    {
        MobileRelease? result = null;
        var best = current;
        foreach (var item in feed.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || IsTrue(item, "draft"))
                continue;

            var tag = Text(item, "tag_name");
            if (!tag.StartsWith('v') || !SemVersion.TryParse(tag[1..], SemVersionStyles.Strict, out var version) ||
                (!current.IsPrerelease && (version.IsPrerelease || IsTrue(item, "prerelease"))) ||
                version.ComparePrecedenceTo(best) <= 0 ||
                !item.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array ||
                MatchAsset(assets, abis) is not { } asset)
                continue;

            // A newer desktop-only release must not hide a compatible Android release.
            best = version;
            var url = Text(item, "html_url");
            result = new MobileRelease(tag,
                url.StartsWith(ReleasesUrl + "/", StringComparison.OrdinalIgnoreCase) ? url : $"{ReleasesUrl}/tag/{tag}",
                GitHubReleaseService.FormatPublishedAt(Text(item, "published_at")),
                GitHubReleaseService.FormatReleaseSummary(Text(item, "body")), asset);
        }
        return result;
    }

    private static ApkAsset? MatchAsset(JsonElement assets, IReadOnlyList<string> abis)
    {
        foreach (var abi in abis)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                    continue;
                var name = Text(asset, "name");
                var url = Text(asset, "browser_download_url");
                if (!name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(['/', '\\']) >= 0 ||
                    !url.StartsWith(ReleasesUrl + "/download/", StringComparison.OrdinalIgnoreCase))
                    continue;

                var file = name.ToLowerInvariant();
                var matches = abi switch
                {
                    "arm64-v8a" => file.Contains("arm64"),
                    "armeabi-v7a" => !file.Contains("arm64") &&
                        (file.Contains("armeabi-v7a") || file.Contains("arm32") || file.EndsWith("-arm.apk", StringComparison.Ordinal)),
                    _ => false
                };
                if (matches)
                    return new ApkAsset(name, url, asset.TryGetProperty("size", out var size) &&
                        size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) ? bytes : 0);
            }
        }
        return null;
    }

    private static string Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static bool IsTrue(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}

internal sealed record ApkAsset(string Name, string Url, long Size);
