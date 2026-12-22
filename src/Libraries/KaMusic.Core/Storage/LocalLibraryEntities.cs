namespace KaMusic.Core.Storage;

public sealed class LocalTrackEntity
{
    public long Id { get; set; }
    public string SourceType { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public double DurationSeconds { get; set; }
    public string? CoverPath { get; set; }
    public string? RemoteUrl { get; set; }
    public long FileSize { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class LocalPlaylistEntity
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? CoverPath { get; set; }
    public string Kind { get; set; } = "";
    public string? SourceRef { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
