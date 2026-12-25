using System.Text.Json;
using KugouAvaloniaPlayer.Services;
using Semver;

namespace KaMusic.Mobile.Services;

internal sealed record MobileRelease(
    string TagName,
    SemVersion Version,
    string HtmlUrl,
    string PublishedAt,
    string Summary,
    ApkAsset Asset)
{
    internal const string ReleasesUrl = "https://github.com/Linsxyx/KugouMusic.NET/releases";
    internal const string MirrorFeedUrl = "https://update.kamusic.org/android/releases.json";
    internal const string MirrorDownloadBaseUrl = "https://update.kamusic.org/android/";

    internal static MobileRelease? FindUpdate(JsonElement feed, SemVersion current, IReadOnlyList<string> abis) =>
        FindUpdate(feed, current, abis, out _);

    internal static MobileRelease? FindUpdate(
        JsonElement feed,
        SemVersion current,
        IReadOnlyList<string> abis,
        out bool rejectedMissingMirrorSha256)
    {
        rejectedMissingMirrorSha256 = false;
        if (feed.ValueKind != JsonValueKind.Array)
            return null;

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
                MatchAsset(assets, abis, ref rejectedMissingMirrorSha256) is not { } asset)
                continue;

            // A newer desktop-only release must not hide a compatible Android release.
            best = version;
            var url = Text(item, "html_url");
            result = new MobileRelease(
                tag,
                version,
                url.StartsWith(ReleasesUrl + "/", StringComparison.OrdinalIgnoreCase) ? url : $"{ReleasesUrl}/tag/{tag}",
                GitHubReleaseService.FormatPublishedAt(Text(item, "published_at")),
                GitHubReleaseService.FormatReleaseSummary(Text(item, "body")),
                asset);
        }
        return result;
    }

    private static ApkAsset? MatchAsset(JsonElement assets, IReadOnlyList<string> abis, ref bool rejectedMissingMirrorSha256)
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
                    !IsAllowedDownloadUrl(url))
                    continue;

                var file = name.ToLowerInvariant();
                var matches = abi switch
                {
                    "arm64-v8a" => file.Contains("arm64"),
                    "armeabi-v7a" => !file.Contains("arm64") &&
                        (file.Contains("armeabi-v7a") || file.Contains("arm32") || file.EndsWith("-arm.apk", StringComparison.Ordinal)),
                    _ => false
                };
                if (!matches)
                    continue;

                var sha256 = ParseOptionalSha256(asset, out var shaValid);
                if (!shaValid)
                {
                    if (IsMirrorDownloadUrl(url))
                        rejectedMissingMirrorSha256 = true;
                    continue;
                }

                // R2 mirror APKs must carry a valid non-empty SHA256 digest before download/installation.
                if (IsMirrorDownloadUrl(url) && string.IsNullOrEmpty(sha256))
                {
                    rejectedMissingMirrorSha256 = true;
                    continue;
                }

                return new ApkAsset(
                    name,
                    url,
                    asset.TryGetProperty("size", out var size) &&
                    size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) ? bytes : 0,
                    sha256);
            }
        }
        return null;
    }

    internal static bool IsAllowedDownloadUrl(string url) =>
        IsMirrorDownloadUrl(url) || IsGitHubDownloadUrl(url);

    internal static bool IsMirrorDownloadUrl(string url)
    {
        if (!TryParseSafeHttpsUri(url, out var uri))
            return false;

        return string.Equals(uri.Host, "update.kamusic.org", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.StartsWith("/android/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGitHubDownloadUrl(string url)
    {
        if (!TryParseSafeHttpsUri(url, out var uri))
            return false;

        return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
               url.StartsWith(ReleasesUrl + "/download/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseSafeHttpsUri(string url, out Uri uri)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            parsed.AbsolutePath.Contains("..", StringComparison.Ordinal))
        {
            uri = null!;
            return false;
        }

        uri = parsed;
        return true;
    }

    internal static bool IsValidSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var raw = value.Trim();
        if (raw.Length != 64)
            return false;

        foreach (var ch in raw)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }

        return true;
    }

    private static string? ParseOptionalSha256(JsonElement asset, out bool valid)
    {
        if (!asset.TryGetProperty("sha256", out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            valid = true;
            return null;
        }
        if (prop.ValueKind != JsonValueKind.String)
        {
            valid = false;
            return null;
        }
        var raw = prop.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            valid = true;
            return null;
        }
        if (!IsValidSha256(raw))
        {
            valid = false;
            return null;
        }
        valid = true;
        return raw.ToUpperInvariant();
    }

    private static string Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static bool IsTrue(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}

internal sealed record ApkAsset(string Name, string Url, long Size, string? Sha256 = null)
{
    internal bool RequiresSha256 => MobileRelease.IsMirrorDownloadUrl(Url);
}
