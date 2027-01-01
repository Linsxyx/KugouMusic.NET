namespace KaMusic.Core.Library;

public sealed record JellyfinConnectionOptions(
    string ServerUrl,
    string UserId,
    string ApiKey);

public sealed record JellyfinLibrary(
    string Id,
    string Name);

public sealed record JellyfinAudioItem(
    string Id,
    string Name,
    string Artist,
    string AlbumId,
    string Album,
    double DurationSeconds,
    string? CoverUrl,
    string StreamUrl,
    string AlbumArtist = "",
    int ProductionYear = 0,
    IReadOnlyList<string>? Genres = null,
    int TrackNumber = 0,
    int DiscNumber = 1,
    string Codec = "",
    int BitrateKbps = 0,
    int SampleRateHz = 0,
    int BitDepth = 0,
    int Channels = 0,
    long FileSize = 0,
    IReadOnlyList<string>? Artists = null);

public sealed class JellyfinImportProgress
{
    public int Processed { get; init; }
    public int Total { get; init; }
    public double Percentage => Total <= 0 ? 0 : Math.Clamp(Processed * 100.0 / Total, 0, 100);
    public string Message { get; init; } = string.Empty;
}
