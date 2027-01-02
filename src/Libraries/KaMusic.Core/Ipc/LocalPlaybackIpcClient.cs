using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace KaMusic.Core.Ipc;

/// <summary>
///     本机 IPC 客户端：支持单次请求-响应、长连接流式订阅（status/lyrics）以及双端开播自动互斥暂停通知。
/// </summary>
public static class LocalPlaybackIpcClient
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan PeerHandoffTimeout = TimeSpan.FromMilliseconds(300);

    public static async Task<(bool Connected, IpcResponse? Response)> SendAsync(
        IpcRequest request,
        string? targetRole = null,
        string? baseDir = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var target = IpcEndpointRegistry.SelectTarget(targetRole, baseDir);
        if (target == null)
            return (false, null);

        var response = await SendToDescriptorAsync(target, request, timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
        return response != null ? (true, response) : (false, null);
    }

    public static async Task<IpcResponse?> SendToDescriptorAsync(
        IpcInstanceDescriptor descriptor,
        IpcRequest request,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        try
        {
            await using var stream = await ConnectAsync(descriptor.Endpoint, linkedCts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true)
            {
                AutoFlush = true
            };

            var line = JsonSerializer.Serialize(request, IpcJsonContext.Default.IpcRequest);
            await writer.WriteLineAsync(line.AsMemory(), linkedCts.Token).ConfigureAwait(false);

            var replyLine = await reader.ReadLineAsync(linkedCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(replyLine))
                return null;

            return JsonSerializer.Deserialize(replyLine, IpcJsonContext.Default.IpcResponse);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> SubscribeAsync(
        string topic,
        Func<IpcResponse, Task> onMessage,
        string? targetRole = null,
        string? baseDir = null,
        CancellationToken ct = default)
    {
        var target = IpcEndpointRegistry.SelectTarget(targetRole, baseDir);
        if (target == null)
            return false;

        try
        {
            await using var stream = await ConnectAsync(target.Endpoint, ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true)
            {
                AutoFlush = true
            };

            var req = new IpcRequest { Cmd = IpcCommands.Subscribe, Arg = topic };
            var reqLine = JsonSerializer.Serialize(req, IpcJsonContext.Default.IpcRequest);
            await writer.WriteLineAsync(reqLine.AsMemory(), ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null)
                    break;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                IpcResponse? parsed;
                try
                {
                    parsed = JsonSerializer.Deserialize(line, IpcJsonContext.Default.IpcResponse);
                }
                catch
                {
                    continue;
                }

                if (parsed != null)
                    await onMessage(parsed).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     当任一端开始播放时，后台并行通知同机其他活跃实例自动暂停，避免桌面端与 CLI 同时发声。
    /// </summary>
    public static async Task NotifyPeersToPauseAsync(
        int selfPid,
        string? selfEndpoint = null,
        string? baseDir = null,
        CancellationToken ct = default)
    {
        var peers = IpcEndpointRegistry.ListLiveInstances(baseDir, excludePid: selfPid, excludeEndpoint: selfEndpoint);
        if (peers.Count == 0)
            return;

        var pauseRequest = new IpcRequest
        {
            Cmd = IpcCommands.Pause,
            Reason = "peer_handoff",
            SenderPid = selfPid
        };

        var tasks = peers.Select(peer => SendToDescriptorAsync(peer, pauseRequest, PeerHandoffTimeout, ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task<Stream> ConnectAsync(string endpoint, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(ct).ConfigureAwait(false);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
