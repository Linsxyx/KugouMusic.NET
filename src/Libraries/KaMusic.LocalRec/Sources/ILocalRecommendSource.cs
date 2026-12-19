using KaMusic.LocalRec.Models;

namespace KaMusic.LocalRec.Sources;

public interface ILocalRecommendSource
{
    string Name { get; }
    string DisplayName { get; }

    Task<CredentialVerifyResult> VerifyCredentialAsync(string rawInput, CancellationToken ct = default);

    Task<SourceFetchResult> FetchAsync(
        PlatformCredential credential,
        SourceFetchContext ctx,
        CancellationToken ct = default);
}
