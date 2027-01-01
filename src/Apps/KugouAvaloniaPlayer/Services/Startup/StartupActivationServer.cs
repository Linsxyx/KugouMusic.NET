using System;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services.Startup;

internal interface IStartupActivationServer : IDisposable
{
    void Start();
    void Stop();
}

internal sealed class StartupActivationServer : IStartupActivationServer
{
    private readonly IStartupActivationService _activationService;
    private readonly IUiDispatcherService _uiDispatcherService;
    private readonly ILogger<StartupActivationServer> _logger;
    private readonly StartupInstanceOptions _options;

    private readonly object _syncRoot = new();
    private CancellationTokenSource? _cancellationTokenSource;
    private Socket? _unixListener;
    private string? _boundUnixSocketPath;
    private Task? _listenTask;
    private bool _started;

    public StartupActivationServer(
        IStartupActivationService activationService,
        IUiDispatcherService uiDispatcherService,
        ILogger<StartupActivationServer> logger)
        : this(activationService, uiDispatcherService, logger, StartupInstanceOptions.Default)
    {
    }

    private StartupActivationServer(
        IStartupActivationService activationService,
        IUiDispatcherService uiDispatcherService,
        ILogger<StartupActivationServer> logger,
        StartupInstanceOptions options)
    {
        _activationService = activationService;
        _uiDispatcherService = uiDispatcherService;
        _logger = logger;
        _options = options;
    }

    internal static StartupActivationServer CreateForTesting(
        IStartupActivationService activationService,
        IUiDispatcherService uiDispatcherService,
        ILogger<StartupActivationServer> logger,
        StartupInstanceOptions options) =>
        new(activationService, uiDispatcherService, logger, options);

    public void Start()
    {
        string endpointLabel;

        lock (_syncRoot)
        {
            if (_started)
                return;

            var cts = new CancellationTokenSource();

            if (OperatingSystem.IsWindows())
            {
                _cancellationTokenSource = cts;
                _listenTask = Task.Run(() => ListenLoopWindowsPipeAsync(cts.Token));
                _started = true;
                endpointLabel = _options.PipeName;
            }
            else
            {
                var socketPath = _options.ResolveUnixSocketPath();
                Socket? listener = null;
                try
                {
                    var dir = Path.GetDirectoryName(socketPath);
                    if (!string.IsNullOrEmpty(dir))
                        StartupEndpointResolver.EnsureDirectorySecure(dir);

                    // 只有主进程在持锁后才会启动服务端，可安全清理上次异常崩溃残留的 stale socket 文件。
                    TryDeleteFile(socketPath);

                    listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    listener.Bind(new UnixDomainSocketEndPoint(socketPath));
                    if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                        TrySetUnixSocketOwnerOnlyMode(socketPath);
                    listener.Listen(backlog: 8);

                    _cancellationTokenSource = cts;
                    _unixListener = listener;
                    _boundUnixSocketPath = socketPath;
                    _listenTask = Task.Run(() => ListenLoopUnixSocketAsync(listener, cts.Token));
                    _started = true;
                    endpointLabel = socketPath;
                }
                catch (Exception ex)
                {
                    listener?.Dispose();
                    cts.Dispose();
                    _logger.LogError(ex, "Failed to bind startup activation Unix socket at {SocketPath}.", socketPath);
                    return;
                }
            }
        }

        _logger.LogInformation(
            "Startup activation server started. Endpoint: {Endpoint}",
            endpointLabel);
    }

    public void Stop()
    {
        Task? listenTask;
        CancellationTokenSource? cancellationTokenSource;
        Socket? unixListener;
        string? boundSocketPath;

        lock (_syncRoot)
        {
            if (!_started)
                return;

            _started = false;
            listenTask = _listenTask;
            cancellationTokenSource = _cancellationTokenSource;
            unixListener = _unixListener;
            boundSocketPath = _boundUnixSocketPath;
            _listenTask = null;
            _cancellationTokenSource = null;
            _unixListener = null;
            _boundUnixSocketPath = null;
        }

        cancellationTokenSource?.Cancel();

        try
        {
            unixListener?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ignoring error while disposing startup activation listener socket.");
        }

        if (listenTask != null)
        {
            try
            {
                listenTask.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException ex)
            {
                _logger.LogDebug(ex, "Startup activation server stopped while waiting for listener completion.");
            }
        }

        if (!string.IsNullOrEmpty(boundSocketPath))
            TryDeleteFile(boundSocketPath);

        cancellationTokenSource?.Dispose();
        _logger.LogInformation("Startup activation server stopped.");
    }

    private async Task ListenLoopUnixSocketAsync(Socket listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                await using var stream = new NetworkStream(client, ownsSocket: false);
                await ProcessIncomingStreamAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Startup activation Unix socket I/O error.");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Startup activation Unix socket listener failed.");
            }
        }
    }

    private async Task ListenLoopWindowsPipeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _options.PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                await ProcessIncomingStreamAsync(server, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Startup activation server I/O error.");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Startup activation server failed while listening.");
            }
        }
    }

    private async Task ProcessIncomingStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        string? json;
        try
        {
            json = await ReadBoundedUtf8Async(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Startup activation client timed out while sending payload.");
            return;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            _logger.LogWarning("Received empty or oversized startup activation payload.");
            return;
        }

        var request = JsonSerializer.Deserialize(
            json,
            StartupActivationJsonContext.Default.StartupActivationRequest);

        if (request == null)
        {
            _logger.LogWarning("Received invalid startup activation payload.");
            return;
        }

        _logger.LogInformation(
            "Received startup activation request. Kind: {Kind}, ArgsCount: {ArgsCount}",
            request.Kind,
            request.Args.Length);

        _uiDispatcherService.RunOrPost(() => _ = HandleRequestAsync(request));
    }

    private static async Task<string?> ReadBoundedUtf8Async(Stream stream, CancellationToken cancellationToken)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readCts.CancelAfter(StartupActivationConstants.ReadTimeoutMilliseconds);

        var buffer = new byte[1024];
        using var memory = new MemoryStream();
        var totalRead = 0;

        while (true)
        {
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(), readCts.Token).ConfigureAwait(false);
            if (bytesRead == 0)
                break;

            totalRead += bytesRead;
            if (totalRead > StartupActivationConstants.MaxPayloadBytes)
                return null;

            memory.Write(buffer, 0, bytesRead);
        }

        if (memory.Length == 0)
            return null;

        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length).TrimStart('\uFEFF');
    }

    private async Task HandleRequestAsync(StartupActivationRequest request)
    {
        try
        {
            await _activationService.HandleAsync(request, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to handle startup activation request.");
        }
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static void TrySetUnixSocketOwnerOnlyMode(string socketPath)
    {
        try
        {
            File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // 父目录已是 0700，socket chmod 失败不阻断监听。
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 清理失败交由后续 Bind 或退出流程处理。
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
