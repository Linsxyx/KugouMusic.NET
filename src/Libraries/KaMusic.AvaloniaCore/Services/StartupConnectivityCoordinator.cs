using System;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.Services;

public enum AppConnectivityState
{
    Checking,
    Online,
    OfflineLocal,
    Reconnecting
}

public enum ConnectivityProbeTrigger
{
    Startup,
    Manual,
    NetworkEvent
}

public readonly record struct ConnectivityTransition(
    AppConnectivityState PreviousState,
    AppConnectivityState CurrentState,
    ConnectivityProbeTrigger Trigger,
    bool OnlineBootstrapExecuted,
    string? LocalProxyHint = null);

public interface INetworkChangeMonitor : IDisposable
{
    event Action<bool>? NetworkChanged;
    void Start();
    void Stop();
}

internal sealed class SystemNetworkChangeMonitor : INetworkChangeMonitor
{
    private readonly object _sync = new();
    private bool _started;
    private bool _disposed;

    public event Action<bool>? NetworkChanged;

    public void Start()
    {
        lock (_sync)
        {
            if (_started || _disposed)
                return;

            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            _started = true;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (!_started)
                return;

            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _started = false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_started)
            {
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                _started = false;
            }
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        NetworkChanged?.Invoke(e.IsAvailable);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        NetworkChanged?.Invoke(true);
    }
}

/// <summary>
///     应用启动联网探测与离线本地模式单飞状态机：
///     Checking -> Online | OfflineLocal &lt;-&gt; Reconnecting。
///     离线启动时彻底短路在线初始化，监听系统网络变化或手动重连后幂等补跑一次在线初始化。
/// </summary>
public sealed class StartupConnectivityCoordinator : IDisposable
{
    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan DefaultNetworkEventDebounce = TimeSpan.FromMilliseconds(1500);

    private readonly INetworkConnectivityService _connectivityService;
    private readonly INetworkChangeMonitor _networkChangeMonitor;
    private readonly ILogger<StartupConnectivityCoordinator> _logger;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _networkEventDebounce;
    private readonly bool _ownsNetworkChangeMonitor;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _bootstrapGate = new(1, 1);
    private readonly DesktopNetworkAccess? _network;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _debounceLock = new();

    private CancellationTokenSource? _networkEventDebounceCts;
    private Func<bool, CancellationToken, Task>? _onlineBootstrapAsync;
    private int _state = (int)AppConnectivityState.Checking;
    private int _startupExecuted;
    private int _onlineBootstrapCompleted;
    private int _disposed;

    public StartupConnectivityCoordinator(
        INetworkConnectivityService connectivityService,
        ILogger<StartupConnectivityCoordinator> logger,
        DesktopNetworkAccess? network = null)
        : this(
            connectivityService,
            new SystemNetworkChangeMonitor(),
            logger,
            DefaultProbeTimeout,
            DefaultNetworkEventDebounce,
            ownsNetworkChangeMonitor: true,
            network)
    {
    }

    private StartupConnectivityCoordinator(
        INetworkConnectivityService connectivityService,
        INetworkChangeMonitor networkChangeMonitor,
        ILogger<StartupConnectivityCoordinator> logger,
        TimeSpan probeTimeout,
        TimeSpan networkEventDebounce,
        bool ownsNetworkChangeMonitor,
        DesktopNetworkAccess? network)
    {
        _connectivityService = connectivityService ?? throw new ArgumentNullException(nameof(connectivityService));
        _networkChangeMonitor = networkChangeMonitor ?? throw new ArgumentNullException(nameof(networkChangeMonitor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _probeTimeout = probeTimeout > TimeSpan.Zero ? probeTimeout : DefaultProbeTimeout;
        _networkEventDebounce = networkEventDebounce >= TimeSpan.Zero ? networkEventDebounce : DefaultNetworkEventDebounce;
        _ownsNetworkChangeMonitor = ownsNetworkChangeMonitor;
        _network = network;

        _networkChangeMonitor.NetworkChanged += OnSystemNetworkChanged;
        if (_network is not null)
            _network.ConnectionFailed += OnConnectionFailed;
    }

    internal static StartupConnectivityCoordinator CreateForTesting(
        INetworkConnectivityService connectivityService,
        INetworkChangeMonitor networkChangeMonitor,
        ILogger<StartupConnectivityCoordinator> logger,
        TimeSpan? probeTimeout = null,
        TimeSpan? networkEventDebounce = null,
        DesktopNetworkAccess? network = null) =>
        new(
            connectivityService,
            networkChangeMonitor,
            logger,
            probeTimeout ?? DefaultProbeTimeout,
            networkEventDebounce ?? DefaultNetworkEventDebounce,
            ownsNetworkChangeMonitor: false,
            network);

    public event Action<ConnectivityTransition>? StateChanged;

    public AppConnectivityState State => (AppConnectivityState)Volatile.Read(ref _state);
    public bool IsOfflineLocalMode => State == AppConnectivityState.OfflineLocal;
    public bool IsReconnecting => State == AppConnectivityState.Reconnecting;
    public bool HasCompletedOnlineBootstrap => Volatile.Read(ref _onlineBootstrapCompleted) != 0;

    public async Task<AppConnectivityState> RunStartupAsync(Func<bool, CancellationToken, Task> onlineBootstrapAsync)
    {
        ArgumentNullException.ThrowIfNull(onlineBootstrapAsync);

        if (Volatile.Read(ref _disposed) != 0)
            return State;

        if (Interlocked.Exchange(ref _startupExecuted, 1) != 0)
            return State;

        _onlineBootstrapAsync = onlineBootstrapAsync;
        _networkChangeMonitor.Start();

        var acquired = false;
        try
        {
            await _gate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
            acquired = true;

            if (Volatile.Read(ref _disposed) != 0)
                return State;

            var probe = await ProbeInternetAsync(_disposeCts.Token).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0)
                return State;

            if (!probe.IsAvailable)
            {
                var prev = SetState(AppConnectivityState.OfflineLocal);
                _logger.LogInformation("启动网络探测不可达，已跳过酷狗在线初始化并进入离线本地模式。");
                RaiseStateChanged(new ConnectivityTransition(
                    prev,
                    AppConnectivityState.OfflineLocal,
                    ConnectivityProbeTrigger.Startup,
                    OnlineBootstrapExecuted: false,
                    LocalProxyHint: probe.LocalProxyHint));
                return AppConnectivityState.OfflineLocal;
            }

            var previousOnline = SetState(AppConnectivityState.Online);
            RaiseStateChanged(new ConnectivityTransition(
                previousOnline,
                AppConnectivityState.Online,
                ConnectivityProbeTrigger.Startup,
                OnlineBootstrapExecuted: false));

            acquired = false;
            TryReleaseGate();
            await ExecuteOnlineBootstrapOnceAsync(isRecovery: false).ConfigureAwait(false);
            return State;
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
            return State;
        }
        finally
        {
            if (acquired)
                TryReleaseGate();
        }
    }

    public Task<bool> TryReconnectAsync(ConnectivityProbeTrigger trigger = ConnectivityProbeTrigger.Manual) =>
        RecheckAsync(trigger, CancellationToken.None);

    private async Task<bool> RecheckAsync(ConnectivityProbeTrigger trigger, CancellationToken queuedEvent)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        if (State == AppConnectivityState.Online && trigger != ConnectivityProbeTrigger.NetworkEvent)
            return true;

        var acquired = false;
        try
        {
            if (trigger == ConnectivityProbeTrigger.NetworkEvent && !queuedEvent.CanBeCanceled)
            {
                if (!await _gate.WaitAsync(0, _disposeCts.Token).ConfigureAwait(false))
                    return false;
                acquired = true;
            }
            else
            {
                // A real adapter change during a probe must not be lost. Only the newest
                // debounced event waits for the current check, never for page loading.
                await _gate.WaitAsync(queuedEvent.CanBeCanceled ? queuedEvent : _disposeCts.Token).ConfigureAwait(false);
                acquired = true;
            }

            if (Volatile.Read(ref _disposed) != 0 || queuedEvent.IsCancellationRequested)
                return false;

            var wasOnline = State == AppConnectivityState.Online;
            if (wasOnline && trigger != ConnectivityProbeTrigger.NetworkEvent)
                return true;

            if (!wasOnline)
            {
                var previousBeforeCheck = SetState(AppConnectivityState.Reconnecting);
                RaiseStateChanged(new ConnectivityTransition(
                    previousBeforeCheck,
                    AppConnectivityState.Reconnecting,
                    trigger,
                    OnlineBootstrapExecuted: false));
            }

            var probe = await ProbeInternetAsync(_disposeCts.Token).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            if (!probe.IsAvailable)
            {
                var prev = SetState(AppConnectivityState.OfflineLocal);
                RaiseStateChanged(new ConnectivityTransition(
                    prev,
                    AppConnectivityState.OfflineLocal,
                    trigger,
                    OnlineBootstrapExecuted: false,
                    LocalProxyHint: probe.LocalProxyHint));
                return false;
            }

            if (wasOnline)
                return true;

            var prevReconnecting = SetState(AppConnectivityState.Online);
            RaiseStateChanged(new ConnectivityTransition(
                prevReconnecting,
                AppConnectivityState.Online,
                trigger,
                OnlineBootstrapExecuted: HasCompletedOnlineBootstrap));
            acquired = false;
            TryReleaseGate();
            await ExecuteOnlineBootstrapOnceAsync(isRecovery: true).ConfigureAwait(false);
            return State == AppConnectivityState.Online;
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (acquired)
                TryReleaseGate();
        }
    }

    public void MarkOnlineConfirmed(bool bootstrapAlreadyCompleted = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (bootstrapAlreadyCompleted)
            Interlocked.Exchange(ref _onlineBootstrapCompleted, 1);

        var prev = SetState(AppConnectivityState.Online);
        if (prev != AppConnectivityState.Online)
        {
            RaiseStateChanged(new ConnectivityTransition(
                prev,
                AppConnectivityState.Online,
                ConnectivityProbeTrigger.Manual,
                OnlineBootstrapExecuted: bootstrapAlreadyCompleted));
        }
    }

    private async Task<NetworkProbeResult> ProbeInternetAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_probeTimeout);

        try
        {
            return await _connectivityService.CheckAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("启动/重连网络探测超时（{TimeoutMs}ms），判定为离线。", _probeTimeout.TotalMilliseconds);
            return default;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "启动/重连网络探测异常，判定为离线。");
            return default;
        }
    }

    private async Task ExecuteOnlineBootstrapOnceAsync(bool isRecovery)
    {
        var bootstrap = _onlineBootstrapAsync;
        if (bootstrap is null || HasCompletedOnlineBootstrap || State != AppConnectivityState.Online)
            return;

        var token = _network?.OnlineToken ?? _disposeCts.Token;
        try
        {
            await _bootstrapGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (HasCompletedOnlineBootstrap || token.IsCancellationRequested)
                    return;
                await bootstrap(isRecovery, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                    Interlocked.Exchange(ref _onlineBootstrapCompleted, 1);
            }
            finally
            {
                _bootstrapGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private void OnConnectionFailed() => ScheduleNetworkCheck(onlyIfIdle: true);

    private void OnSystemNetworkChanged(bool available)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (!available)
        {
            lock (_debounceLock)
                CancelAndDisposeDebounceLocked();
            _ = Task.Run(HandleDisconnectAsync);
            return;
        }

        ScheduleNetworkCheck(onlyIfIdle: false);
    }

    private void ScheduleNetworkCheck(bool onlyIfIdle)
    {
        CancellationTokenSource nextCts;
        lock (_debounceLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || (onlyIfIdle && _networkEventDebounceCts is not null))
                return;

            CancelAndDisposeDebounceLocked();
            nextCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _networkEventDebounceCts = nextCts;
        }

        _ = TriggerDebouncedReconnectAsync(nextCts);
    }

    private async Task HandleDisconnectAsync()
    {
        try
        {
            await _gate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
            try
            {
                if (State != AppConnectivityState.Online || Volatile.Read(ref _disposed) != 0)
                    return;
                var previous = SetState(AppConnectivityState.OfflineLocal);
                RaiseStateChanged(new ConnectivityTransition(previous, AppConnectivityState.OfflineLocal,
                    ConnectivityProbeTrigger.NetworkEvent, OnlineBootstrapExecuted: false));
            }
            finally
            {
                TryReleaseGate();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task TriggerDebouncedReconnectAsync(CancellationTokenSource cts)
    {
        try
        {
            if (_networkEventDebounce > TimeSpan.Zero)
                await Task.Delay(_networkEventDebounce, cts.Token).ConfigureAwait(false);

            if (cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                return;

            await RecheckAsync(ConnectivityProbeTrigger.NetworkEvent, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "处理系统网络恢复事件失败。");
        }
        finally
        {
            lock (_debounceLock)
            {
                if (ReferenceEquals(_networkEventDebounceCts, cts))
                    _networkEventDebounceCts = null;
            }

            cts.Dispose();
        }
    }

    private void StopWatchingNetworkEvents()
    {
        _networkChangeMonitor.Stop();
        lock (_debounceLock)
            CancelAndDisposeDebounceLocked();
    }

    private void CancelAndDisposeDebounceLocked()
    {
        var previous = _networkEventDebounceCts;
        _networkEventDebounceCts = null;
        if (previous is null)
            return;

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private AppConnectivityState SetState(AppConnectivityState next)
    {
        _network?.SetOnline(next == AppConnectivityState.Online);
        return (AppConnectivityState)Interlocked.Exchange(ref _state, (int)next);
    }

    private void RaiseStateChanged(ConnectivityTransition transition) =>
        StateChanged?.Invoke(transition);

    private void TryReleaseGate()
    {
        try
        {
            _gate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _networkChangeMonitor.NetworkChanged -= OnSystemNetworkChanged;
        if (_network is not null)
        {
            _network.ConnectionFailed -= OnConnectionFailed;
            _network.SetOnline(false);
        }
        StopWatchingNetworkEvents();
        if (_ownsNetworkChangeMonitor)
            _networkChangeMonitor.Dispose();

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _disposeCts.Dispose();
        _gate.Dispose();
    }
}
