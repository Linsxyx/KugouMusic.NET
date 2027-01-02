using System.Text.Json.Serialization;

namespace KaMusic.Core.Ipc;

public static class IpcRoles
{
    public const string Cli = "cli";
    public const string Desktop = "desktop";
}

public static class IpcCommands
{
    public const string Status = "status";
    public const string Lyrics = "lyrics";
    public const string Subscribe = "subscribe";
    public const string Play = "play";
    public const string Pause = "pause";
    public const string Toggle = "toggle";
    public const string Next = "next";
    public const string Prev = "prev";
    public const string Seek = "seek";
    public const string Volume = "volume";
    public const string Like = "like";
    public const string Sleep = "sleep";
    public const string LyricOffset = "lyric_offset";
}

public static class IpcTopics
{
    public const string Status = "status";
    public const string Lyrics = "lyrics";
}

public sealed record IpcInstanceDescriptor
{
    public string Role { get; init; } = IpcRoles.Cli;
    public int Pid { get; init; }
    public string Endpoint { get; init; } = "";
    public bool IsPlaying { get; init; }
    public long LastActiveUnixMs { get; init; }
    public string Version { get; init; } = "";
}

public sealed record IpcStatusSnapshot
{
    public static IpcStatusSnapshot NotRunning { get; } = new()
    {
        Running = false,
        State = "stopped"
    };

    public bool Running { get; init; } = true;
    public string Role { get; init; } = "";
    public int Pid { get; init; }
    public string State { get; init; } = "stopped";
    public string? TrackId { get; init; }
    public string? Title { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public string? Cover { get; init; }
    public double PositionSeconds { get; init; }
    public double DurationSeconds { get; init; }
    public float Volume { get; init; }
    public float PlaybackSpeed { get; init; } = 1.0f;
    public bool IsShuffle { get; init; }
    public bool IsRepeatOne { get; init; }
    public bool IsFavorite { get; init; }
    public string Quality { get; init; } = "";
    public int QueueCount { get; init; }
    public string? CurrentLyricLine { get; init; }
    public string? CurrentLyricTranslation { get; init; }
    public int LyricOffsetMs { get; init; }
    public string? SleepTimerMode { get; init; }
    public string? SleepTimerRemaining { get; init; }
}

public sealed record IpcLyricEvent
{
    public string? TrackId { get; init; }
    public string? Title { get; init; }
    public string? Artist { get; init; }
    public string State { get; init; } = "stopped";
    public string Line { get; init; } = "";
    public string? Translation { get; init; }
    public double PositionSeconds { get; init; }
}

public sealed record IpcRequest
{
    public string Cmd { get; init; } = "";
    public string? Arg { get; init; }
    public string? Reason { get; init; }
    public int? SenderPid { get; init; }
}

public sealed record IpcResponse
{
    public bool Ok { get; init; }
    public string? Message { get; init; }
    public IpcStatusSnapshot? Status { get; init; }
    public string? LyricsLrc { get; init; }
    public IpcLyricEvent? LyricEvent { get; init; }

    public static IpcResponse Success(string? message = null, IpcStatusSnapshot? status = null) =>
        new() { Ok = true, Message = message, Status = status };

    public static IpcResponse Fail(string message) =>
        new() { Ok = false, Message = message };
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(IpcInstanceDescriptor))]
[JsonSerializable(typeof(IpcStatusSnapshot))]
[JsonSerializable(typeof(IpcLyricEvent))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
public partial class IpcJsonContext : JsonSerializerContext
{
}
