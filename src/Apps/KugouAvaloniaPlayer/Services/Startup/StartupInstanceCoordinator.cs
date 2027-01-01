using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace KugouAvaloniaPlayer.Services.Startup;

internal sealed class StartupInstanceCoordinator : IDisposable
{
    private readonly StartupInstanceOptions _options;
    private readonly object _syncRoot = new();
    private Mutex? _mutex;
    private FileStream? _unixLockStream;
    private bool _ownsLock;

    public StartupInstanceCoordinator(StartupInstanceOptions? options = null)
    {
        _options = options ?? StartupInstanceOptions.Default;
    }

    public bool OwnsInstanceLock
    {
        get
        {
            lock (_syncRoot)
                return _ownsLock;
        }
    }

    public StartupInstanceLaunchResult TryAcquireOrForward(string[] args)
    {
        if (TryAcquireLock())
            return StartupInstanceLaunchResult.LaunchAsPrimary;

        var activationToken = OperatingSystem.IsLinux()
            ? Environment.GetEnvironmentVariable(StartupActivationConstants.XdgActivationTokenEnvVar)
            : null;
        var request = StartupActivationRequest.CreateActivate(args, activationToken);

        for (var attempt = 1; attempt <= _options.ForwardRetryCount; attempt++)
        {
            if (TryForwardOnce(request))
            {
                Trace.WriteLine($"[Startup] Forwarded activation request on attempt {attempt}.");
                return StartupInstanceLaunchResult.ForwardedToPrimary;
            }

            Trace.WriteLine($"[Startup] Forward attempt {attempt} failed.");

            // 若主进程在冷启动期间退出或崩溃，立即接管锁，避免干等完整重试窗口。
            if (TryAcquireLock())
            {
                Trace.WriteLine($"[Startup] Primary lock became available after forward attempt {attempt}; continuing as primary.");
                return StartupInstanceLaunchResult.LaunchAsPrimaryAfterForwardRetryFailure;
            }

            if (attempt < _options.ForwardRetryCount && _options.RetryDelayMilliseconds > 0)
                Thread.Sleep(_options.RetryDelayMilliseconds);
        }

        if (TryAcquireLock())
        {
            Trace.WriteLine("[Startup] Forwarding failed; primary lock became available, continuing as primary.");
            return StartupInstanceLaunchResult.LaunchAsPrimaryAfterForwardRetryFailure;
        }

        Trace.WriteLine("[Startup] Forwarding failed after retries while primary lock is still held; exiting to prevent duplicate instance.");
        return StartupInstanceLaunchResult.PrimaryRunningWithoutAck;
    }

    private bool TryAcquireLock()
    {
        return OperatingSystem.IsWindows()
            ? TryAcquireWindowsMutex()
            : TryAcquireUnixLockFile();
    }

    private bool TryAcquireWindowsMutex()
    {
        lock (_syncRoot)
        {
            if (_ownsLock)
                return true;

            _mutex ??= new Mutex(false, _options.MutexName);

            try
            {
                _ownsLock = _mutex.WaitOne(TimeSpan.Zero, false);
            }
            catch (AbandonedMutexException)
            {
                _ownsLock = true;
            }

            return _ownsLock;
        }
    }

    private bool TryAcquireUnixLockFile()
    {
        lock (_syncRoot)
        {
            if (_ownsLock)
                return true;

            var lockPath = _options.ResolveUnixLockFilePath();
            var dir = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(dir))
                StartupEndpointResolver.EnsureDirectorySecure(dir);

            try
            {
                // 在 .NET Unix 运行时中，FileShare.None 对应内核非阻塞独占锁 flock(LOCK_EX | LOCK_NB)；
                // 进程异常崩溃或 SIGKILL 时内核自动释放锁，彻底规避 NativeAOT 命名 Mutex 仅进程内有效的缺陷。
                var stream = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);

                try
                {
                    stream.SetLength(0);
                    var pidBytes = Encoding.UTF8.GetBytes($"{Environment.ProcessId}\n");
                    stream.Write(pidBytes);
                    stream.Flush();
                }
                catch
                {
                    // PID 仅用于排查诊断，写入失败不影响已持有的文件锁。
                }

                _unixLockStream = stream;
                _ownsLock = true;
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    private bool TryForwardOnce(StartupActivationRequest request)
    {
        return OperatingSystem.IsWindows()
            ? TryForwardWindowsPipe(request)
            : TryForwardUnixSocket(request);
    }

    private bool TryForwardWindowsPipe(StartupActivationRequest request)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                _options.PipeName,
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            client.Connect(_options.ConnectTimeoutMilliseconds);

            var json = JsonSerializer.Serialize(
                request,
                StartupActivationJsonContext.Default.StartupActivationRequest);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true);
            writer.Write(json);
            writer.Flush();
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private bool TryForwardUnixSocket(StartupActivationRequest request)
    {
        var socketPath = _options.ResolveUnixSocketPath();
        if (!File.Exists(socketPath))
            return false;

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var connectCts = new CancellationTokenSource(_options.ConnectTimeoutMilliseconds);
            socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), connectCts.Token)
                .AsTask()
                .GetAwaiter()
                .GetResult();

            var json = JsonSerializer.Serialize(
                request,
                StartupActivationJsonContext.Default.StartupActivationRequest);
            var payload = Encoding.UTF8.GetBytes(json);
            socket.SendTimeout = _options.ConnectTimeoutMilliseconds;

            var sent = 0;
            while (sent < payload.Length)
                sent += socket.Send(payload, sent, payload.Length - sent, SocketFlags.None);

            socket.Shutdown(SocketShutdown.Send);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_unixLockStream != null)
            {
                // 仅释放句柄解锁，绝不删除 instance.lock 文件，避免 unlink + flock 的 inode 竞态。
                _unixLockStream.Dispose();
                _unixLockStream = null;
                _ownsLock = false;
            }

            if (_mutex != null)
            {
                try
                {
                    if (_ownsLock)
                        _mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Windows 命名 Mutex 具有线程亲和性：若 Dispose 意外发生在非持锁线程，
                    // 吞掉跨线程释放异常，确保句柄与持锁标记仍被清理而不中断退出流程。
                }
                finally
                {
                    _ownsLock = false;
                    _mutex.Dispose();
                    _mutex = null;
                }
            }
        }
    }
}
