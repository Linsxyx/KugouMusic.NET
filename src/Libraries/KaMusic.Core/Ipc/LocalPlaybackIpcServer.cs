using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Core.Ipc;

public interface ILocalPlaybackIpcHost
{
    IpcStatusSnapshot CaptureStatusSnapshot();
    string? CaptureLyricsLrc();
    Task<IpcResponse> ExecuteCommandAsync(IpcRequest request, CancellationToken cancellationToken);
}

/// <summary>
///     跨平台本机 IPC 服务端（Linux/macOS Unix Domain Socket，Windows Named Pipe），
///     采用 NDJSON 协议同时支持短命令控制与长连接状态/实时歌词推送流。
/// </summary>
public sealed class LocalPlaybackIpcServer : IDisposable
{
    private readonly string _role;
    private readonly int _pid;
    private readonly string _baseDir;
    private readonly string? _instanceTag;
    private readonly string _version;
    private readonly ILocalPlaybackIpcHost _host;
    private readonly ILogger<LocalPlaybackIpcServer> _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, SubscriberClient> _subscribers = new();
    private readonly Lock _stateGate = new();

    private Socket? _unixListener;
    private Task? _acceptLoop;
    private bool _isStarted;
    private bool _lastPlayingState;
    private long _lastActivityWriteMs;
    private string _lastStatusFingerprint = "";
    private string _lastLyricFingerprint = "";
    private int _disposed;

    public LocalPlaybackIpcServer(
        string role,
        ILocalPlaybackIpcHost host,
        string version = "",
        string? baseDir = null,
        string? instanceTag = null,
        ILogger<LocalPlaybackIpcServer>? logger = null)
    {
        _role = IpcEndpointRegistry.NormalizeRole(role);
        _pid = Environment.ProcessId;
        _baseDir = IpcEndpointRegistry.ResolveBaseDirectory(baseDir);
        _instanceTag = instanceTag;
        _version = version;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? NullLogger<LocalPlaybackIpcServer>.Instance;
        Endpoint = IpcEndpointRegistry.BuildEndpoint(_baseDir, _role, _pid, _instanceTag);
    }

    public string Role => _role;
    public int Pid => _pid;
    public string BaseDir => _baseDir;
    public string Endpoint { get; }
    public bool IsRunning => _isStarted && Volatile.Read(ref _disposed) == 0;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _isStarted)
            return;

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                if (File.Exists(Endpoint))
                    File.Delete(Endpoint);

                var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(Endpoint));
                try
                {
                    File.SetUnixFileMode(Endpoint, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                }

                listener.Listen(32);
                _unixListener = listener;
                _acceptLoop = Task.Run(() => RunUnixAcceptLoopAsync(listener, _cts.Token));
            }
            else
            {
                _acceptLoop = Task.Run(() => RunWindowsPipeAcceptLoopAsync(_cts.Token));
            }

            _isStarted = true;
            WriteDescriptor(isPlaying: false, force: true);
            _logger.LogInformation("本机 IPC 服务已启动 role={Role} endpoint={Endpoint}", _role, Endpoint);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "启动本机 IPC 服务失败 role={Role} endpoint={Endpoint}", _role, Endpoint);
            StopCore();
        }
    }

    public void PublishStatus(IpcStatusSnapshot snapshot)
    {
        if (!IsRunning)
            return;

        var isPlaying = string.Equals(snapshot.State, "playing", StringComparison.OrdinalIgnoreCase);
        WriteDescriptor(isPlaying, force: false);

        var statusFp = BuildStatusFingerprint(snapshot);
        bool statusChanged;
        lock (_stateGate)
        {
            statusChanged = !string.Equals(_lastStatusFingerprint, statusFp, StringComparison.Ordinal);
            if (statusChanged)
                _lastStatusFingerprint = statusFp;
        }

        if (statusChanged)
        {
            var statusPayload = SerializeLine(IpcResponse.Success(status: snapshot));
            BroadcastToTopic(IpcTopics.Status, statusPayload);
        }

        var lyricEvent = new IpcLyricEvent
        {
            TrackId = snapshot.TrackId,
            Title = snapshot.Title,
            Artist = snapshot.Artist,
            State = snapshot.State,
            Line = snapshot.CurrentLyricLine ?? "",
            Translation = snapshot.CurrentLyricTranslation,
            PositionSeconds = snapshot.PositionSeconds
        };

        var lyricFp = $"{lyricEvent.TrackId}|{lyricEvent.State}|{lyricEvent.Line}|{lyricEvent.Translation}";
        bool lyricChanged;
        lock (_stateGate)
        {
            lyricChanged = !string.Equals(_lastLyricFingerprint, lyricFp, StringComparison.Ordinal);
            if (lyricChanged)
                _lastLyricFingerprint = lyricFp;
        }

        if (lyricChanged)
        {
            var lyricPayload = SerializeLine(new IpcResponse { Ok = true, LyricEvent = lyricEvent });
            BroadcastToTopic(IpcTopics.Lyrics, lyricPayload);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        StopCore();
        _cts.Dispose();
    }

    private void StopCore()
    {
        _isStarted = false;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _unixListener?.Dispose();
        }
        catch
        {
        }

        _unixListener = null;

        foreach (var pair in _subscribers)
        {
            if (_subscribers.TryRemove(pair.Key, out var sub))
                sub.Dispose();
        }

        IpcEndpointRegistry.Unregister(_baseDir, _role, _pid, Endpoint, _instanceTag);
    }

    private void WriteDescriptor(bool isPlaying, bool force)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_stateGate)
        {
            if (!force && isPlaying == _lastPlayingState && nowMs - _lastActivityWriteMs < 4_000)
                return;

            _lastPlayingState = isPlaying;
            _lastActivityWriteMs = nowMs;
        }

        try
        {
            IpcEndpointRegistry.Register(_baseDir, new IpcInstanceDescriptor
            {
                Role = _role,
                Pid = _pid,
                Endpoint = Endpoint,
                IsPlaying = isPlaying,
                LastActiveUnixMs = nowMs,
                Version = _version
            }, _instanceTag);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "更新 IPC 实例描述文件失败");
        }
    }

    private async Task RunUnixAcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                    break;
                await Task.Delay(50, ct).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleStreamConnectionAsync(new NetworkStream(client, ownsSocket: true), ct), ct);
        }
    }

    private async Task RunWindowsPipeAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    Endpoint,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => HandleStreamConnectionAsync(connected, ct), ct);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                _logger.LogDebug(ex, "Windows NamedPipe 接收连接异常");
                try
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleStreamConnectionAsync(Stream stream, CancellationToken ct)
    {
        using var ownedStream = stream;
        using var reader = new StreamReader(ownedStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        await using var writer = new StreamWriter(ownedStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true)
        {
            AutoFlush = true
        };

        try
        {
            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var line = await reader.ReadLineAsync(readTimeoutCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
                return;

            IpcRequest? request;
            try
            {
                request = JsonSerializer.Deserialize(line, IpcJsonContext.Default.IpcRequest);
            }
            catch
            {
                await writer.WriteLineAsync(SerializeLine(IpcResponse.Fail("无效的 JSON 请求"))).ConfigureAwait(false);
                return;
            }

            if (request == null || string.IsNullOrWhiteSpace(request.Cmd))
            {
                await writer.WriteLineAsync(SerializeLine(IpcResponse.Fail("缺少 cmd 参数"))).ConfigureAwait(false);
                return;
            }

            if (string.Equals(request.Cmd, IpcCommands.Subscribe, StringComparison.OrdinalIgnoreCase))
            {
                var topic = string.Equals(request.Arg, IpcTopics.Lyrics, StringComparison.OrdinalIgnoreCase)
                    ? IpcTopics.Lyrics
                    : IpcTopics.Status;
                await RunSubscriptionAsync(topic, ownedStream, writer, ct).ConfigureAwait(false);
                return;
            }

            var response = await HandleSingleRequestAsync(request, ct).ConfigureAwait(false);
            await writer.WriteLineAsync(SerializeLine(response)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "处理本机 IPC 连接异常");
        }
    }

    private async Task<IpcResponse> HandleSingleRequestAsync(IpcRequest request, CancellationToken ct)
    {
        if (string.Equals(request.Cmd, IpcCommands.Status, StringComparison.OrdinalIgnoreCase))
            return IpcResponse.Success(status: _host.CaptureStatusSnapshot());

        if (string.Equals(request.Cmd, IpcCommands.Lyrics, StringComparison.OrdinalIgnoreCase))
        {
            var snapshot = _host.CaptureStatusSnapshot();
            return new IpcResponse
            {
                Ok = true,
                Status = snapshot,
                LyricsLrc = _host.CaptureLyricsLrc()
            };
        }

        return await _host.ExecuteCommandAsync(request, ct).ConfigureAwait(false);
    }

    private async Task RunSubscriptionAsync(string topic, Stream stream, StreamWriter writer, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var subscriber = new SubscriberClient(topic, writer);
        _subscribers[id] = subscriber;
        try
        {
            var initial = _host.CaptureStatusSnapshot();
            var initialPayload = topic == IpcTopics.Lyrics
                ? SerializeLine(new IpcResponse
                {
                    Ok = true,
                    LyricEvent = new IpcLyricEvent
                    {
                        TrackId = initial.TrackId,
                        Title = initial.Title,
                        Artist = initial.Artist,
                        State = initial.State,
                        Line = initial.CurrentLyricLine ?? "",
                        Translation = initial.CurrentLyricTranslation,
                        PositionSeconds = initial.PositionSeconds
                    }
                })
                : SerializeLine(IpcResponse.Success(status: initial));

            if (!await subscriber.TrySendAsync(initialPayload, ct).ConfigureAwait(false))
                return;

            // Keep alive until client closes socket or server shuts down.
            var probeBuffer = new byte[16];
            while (!ct.IsCancellationRequested && !subscriber.IsBroken)
            {
                var read = await stream.ReadAsync(probeBuffer, ct).ConfigureAwait(false);
                if (read == 0)
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            if (_subscribers.TryRemove(id, out var removed))
                removed.Dispose();
        }
    }

    private void BroadcastToTopic(string topic, string payload)
    {
        if (_subscribers.IsEmpty)
            return;

        foreach (var pair in _subscribers)
        {
            var subscriber = pair.Value;
            if (!string.Equals(subscriber.Topic, topic, StringComparison.Ordinal))
                continue;

            _ = Task.Run(async () =>
            {
                if (!await subscriber.TrySendAsync(payload, _cts.Token).ConfigureAwait(false))
                {
                    if (_subscribers.TryRemove(pair.Key, out var removed))
                        removed.Dispose();
                }
            });
        }
    }

    private static string BuildStatusFingerprint(IpcStatusSnapshot s) =>
        $"{s.State}|{s.TrackId}|{s.Title}|{s.Artist}|{(int)Math.Floor(s.PositionSeconds)}|{(int)Math.Floor(s.DurationSeconds)}|" +
        $"{(int)Math.Round(s.Volume * 100)}|{(int)Math.Round(s.PlaybackSpeed * 100)}|{s.IsShuffle}|{s.IsRepeatOne}|{s.IsFavorite}|" +
        $"{s.Quality}|{s.QueueCount}|{s.LyricOffsetMs}|{s.SleepTimerMode}|{s.SleepTimerRemaining}|{s.CurrentLyricLine}";

    private static string SerializeLine(IpcResponse response) =>
        JsonSerializer.Serialize(response, IpcJsonContext.Default.IpcResponse);

    private sealed class SubscriberClient(string topic, StreamWriter writer) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private int _disposed;

        public string Topic { get; } = topic;
        public bool IsBroken => Volatile.Read(ref _disposed) != 0;

        public async Task<bool> TrySendAsync(string line, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            var entered = false;
            try
            {
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                entered = true;
                if (Volatile.Read(ref _disposed) != 0)
                    return false;

                await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                Volatile.Write(ref _disposed, 1);
                return false;
            }
            finally
            {
                if (entered)
                {
                    try
                    {
                        _writeLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                _writeLock.Dispose();
            }
            catch
            {
            }
        }
    }
}
