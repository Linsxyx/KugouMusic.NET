using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KaMusic.Tests;

public sealed class StartupConnectivityCoordinatorTests
{
    [Fact]
    public async Task StartupOnline_RunsBootstrapOnceAndKeepsWatchingForDisconnects()
    {
        var connectivity = new StubConnectivityService { IsOnline = true };
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(
            connectivity,
            monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance,
            probeTimeout: TimeSpan.FromSeconds(1),
            networkEventDebounce: TimeSpan.FromMilliseconds(30));

        var transitions = new List<ConnectivityTransition>();
        coordinator.StateChanged += transitions.Add;

        var bootstrapCalls = 0;
        bool? receivedRecoveryFlag = null;

        var state = await coordinator.RunStartupAsync((isRecovery, _) =>
        {
            Interlocked.Increment(ref bootstrapCalls);
            receivedRecoveryFlag = isRecovery;
            return Task.CompletedTask;
        });

        Assert.Equal(AppConnectivityState.Online, state);
        Assert.Equal(AppConnectivityState.Online, coordinator.State);
        Assert.True(coordinator.HasCompletedOnlineBootstrap);
        Assert.Equal(1, bootstrapCalls);
        Assert.False(receivedRecoveryFlag);
        Assert.Equal(1, monitor.StartCount);
        Assert.Single(transitions);
        Assert.Equal(AppConnectivityState.Checking, transitions[0].PreviousState);
        Assert.Equal(AppConnectivityState.Online, transitions[0].CurrentState);

        // 幂等：重复调用 RunStartupAsync / TryReconnectAsync 不会再次执行在线初始化
        Assert.Equal(AppConnectivityState.Online, await coordinator.RunStartupAsync((_, _) =>
        {
            Interlocked.Increment(ref bootstrapCalls);
            return Task.CompletedTask;
        }));
        Assert.True(await coordinator.TryReconnectAsync(ConnectivityProbeTrigger.Manual));
        Assert.Equal(1, bootstrapCalls);
        Assert.Equal(1, connectivity.ProbeCount);
    }

    [Fact]
    public async Task StartupOffline_SkipsBootstrapEntersOfflineLocalAndStartsWatcher()
    {
        var connectivity = new StubConnectivityService { IsOnline = false };
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(
            connectivity,
            monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance,
            probeTimeout: TimeSpan.FromSeconds(1),
            networkEventDebounce: TimeSpan.FromMilliseconds(30));

        var bootstrapCalls = 0;
        var state = await coordinator.RunStartupAsync((_, _) =>
        {
            Interlocked.Increment(ref bootstrapCalls);
            return Task.CompletedTask;
        });

        Assert.Equal(AppConnectivityState.OfflineLocal, state);
        Assert.True(coordinator.IsOfflineLocalMode);
        Assert.False(coordinator.HasCompletedOnlineBootstrap);
        Assert.Equal(0, bootstrapCalls);
        Assert.True(monitor.IsRunning);
        Assert.Equal(1, monitor.StartCount);
    }

    [Fact]
    public async Task ManualReconnect_HandlesStillOfflineThenRecoveryOnce()
    {
        var connectivity = new StubConnectivityService { IsOnline = false };
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(
            connectivity,
            monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance,
            probeTimeout: TimeSpan.FromSeconds(1),
            networkEventDebounce: TimeSpan.FromMilliseconds(30));

        var transitions = new ConcurrentQueue<ConnectivityTransition>();
        coordinator.StateChanged += transitions.Enqueue;

        var bootstrapCalls = 0;
        bool? recoveryFlag = null;

        await coordinator.RunStartupAsync((isRecovery, _) =>
        {
            Interlocked.Increment(ref bootstrapCalls);
            recoveryFlag = isRecovery;
            return Task.CompletedTask;
        });

        // 仍离线时手动重连：Reconnecting -> OfflineLocal，仍不触发酷狗初始化
        Assert.False(await coordinator.TryReconnectAsync(ConnectivityProbeTrigger.Manual));
        Assert.Equal(AppConnectivityState.OfflineLocal, coordinator.State);
        Assert.Equal(0, bootstrapCalls);
        Assert.True(monitor.IsRunning);

        // 恢复后只补跑一次在线初始化，继续监听后续断网。
        connectivity.IsOnline = true;
        Assert.True(await coordinator.TryReconnectAsync(ConnectivityProbeTrigger.Manual));
        Assert.Equal(AppConnectivityState.Online, coordinator.State);
        Assert.True(coordinator.HasCompletedOnlineBootstrap);
        Assert.Equal(1, bootstrapCalls);
        Assert.True(recoveryFlag);
        Assert.True(monitor.IsRunning);

        var states = transitions.Select(t => t.CurrentState).ToArray();
        Assert.Equal(
            [
                AppConnectivityState.OfflineLocal,
                AppConnectivityState.Reconnecting,
                AppConnectivityState.OfflineLocal,
                AppConnectivityState.Reconnecting,
                AppConnectivityState.Online
            ],
            states);
    }

    [Fact]
    public async Task SystemNetworkChangeEvent_DebouncesFlapsAndAutoRecoversOnce()
    {
        var connectivity = new StubConnectivityService { IsOnline = false };
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(
            connectivity,
            monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance,
            probeTimeout: TimeSpan.FromSeconds(1),
            networkEventDebounce: TimeSpan.FromMilliseconds(60));

        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.StateChanged += transition =>
        {
            if (transition.CurrentState == AppConnectivityState.Online)
                recovered.TrySetResult();
        };

        var bootstrapCalls = 0;
        bool? recoveryFlag = null;
        await coordinator.RunStartupAsync((isRecovery, _) =>
        {
            Interlocked.Increment(ref bootstrapCalls);
            recoveryFlag = isRecovery;
            return Task.CompletedTask;
        });
        Assert.Equal(1, connectivity.ProbeCount);

        // 连发 4 次网卡抖动事件，应防抖合并为 1 次探测与 1 次在线补跑
        connectivity.IsOnline = true;
        for (var i = 0; i < 4; i++)
        {
            monitor.RaiseNetworkChanged();
            await Task.Delay(10);
        }

        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(100);

        Assert.Equal(AppConnectivityState.Online, coordinator.State);
        Assert.Equal(2, connectivity.ProbeCount); // 1 次启动 + 1 次防抖重连
        Assert.Equal(1, bootstrapCalls);
        Assert.True(recoveryFlag);
        Assert.True(monitor.IsRunning);
    }

    [Fact]
    public async Task ConcurrentManualAndNetworkReconnect_SerializesSingleFlightWithoutDoubleBootstrap()
    {
        var connectivity = new StubConnectivityService { IsOnline = false };
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(
            connectivity,
            monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance,
            probeTimeout: TimeSpan.FromSeconds(2),
            networkEventDebounce: TimeSpan.FromMilliseconds(20));

        var bootstrapCalls = 0;
        await coordinator.RunStartupAsync((_, _) =>
        {
            Interlocked.Increment(ref bootstrapCalls);
            return Task.CompletedTask;
        });

        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        connectivity.CustomProbe = async ct =>
        {
            probeEntered.TrySetResult();
            return await probeRelease.Task.WaitAsync(ct);
        };

        var manual1 = coordinator.TryReconnectAsync(ConnectivityProbeTrigger.Manual);
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 探测进行中时并发进来系统事件与第二次手动点击
        var networkEventTask = coordinator.TryReconnectAsync(ConnectivityProbeTrigger.NetworkEvent);
        var manual2 = coordinator.TryReconnectAsync(ConnectivityProbeTrigger.Manual);

        Assert.False(await networkEventTask);

        probeRelease.SetResult(true);
        Assert.True(await manual1);
        Assert.True(await manual2);

        Assert.Equal(1, bootstrapCalls);
        Assert.Equal(2, connectivity.ProbeCount); // 1 启动 + 1 单飞重连
    }

    [Fact]
    public async Task MarkOnlineConfirmed_KeepsWatcherAndPreventsDuplicateBootstrapAfterManualLogin()
    {
        var connectivity = new StubConnectivityService { IsOnline = false };
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(
            connectivity,
            monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance,
            probeTimeout: TimeSpan.FromSeconds(1),
            networkEventDebounce: TimeSpan.FromMilliseconds(20));

        var bootstrapCalls = 0;
        await coordinator.RunStartupAsync((_, _) =>
        {
            Interlocked.Increment(ref bootstrapCalls);
            return Task.CompletedTask;
        });
        Assert.True(monitor.IsRunning);

        coordinator.MarkOnlineConfirmed(bootstrapAlreadyCompleted: true);

        Assert.Equal(AppConnectivityState.Online, coordinator.State);
        Assert.True(coordinator.HasCompletedOnlineBootstrap);
        Assert.True(monitor.IsRunning);

        connectivity.IsOnline = true;
        Assert.True(await coordinator.TryReconnectAsync(ConnectivityProbeTrigger.Manual));
        Assert.Equal(0, bootstrapCalls);
    }

    [Fact]
    public async Task ProbeTimeout_FallsBackToOfflineLocalWithoutHanging()
    {
        var connectivity = new StubConnectivityService
        {
            CustomProbe = async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return true;
            }
        };
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(
            connectivity,
            monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance,
            probeTimeout: TimeSpan.FromMilliseconds(80),
            networkEventDebounce: TimeSpan.FromMilliseconds(20));

        var bootstrapCalls = 0;
        var state = await coordinator.RunStartupAsync((_, _) =>
        {
            Interlocked.Increment(ref bootstrapCalls);
            return Task.CompletedTask;
        });

        Assert.Equal(AppConnectivityState.OfflineLocal, state);
        Assert.Equal(0, bootstrapCalls);
        Assert.True(monitor.IsRunning);
    }

    [Fact]
    public void PageLoadOptions_DeferOnlinePlaylistsLoad_IsIndependentFromDeferInitialLoad()
    {
        var desktopOptions = new PageLoadOptions
        {
            DeferDiscoveryLoad = true,
            DeferOnlinePlaylistsLoad = true
        };

        Assert.False(desktopOptions.DeferInitialLoad);
        Assert.True(desktopOptions.DeferDiscoveryLoad);
        Assert.True(desktopOptions.DeferOnlinePlaylistsLoad);
    }

    [Fact]
    public async Task DisconnectDuringBootstrap_CancelsRequestsAndAllowsRecoveryBeforeOldLoadCompletes()
    {
        using var network = new DesktopNetworkAccess();
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(
            new StubConnectivityService { IsOnline = true }, monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance, network: network);
        var firstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.StateChanged += transition =>
        {
            if (transition.CurrentState == AppConnectivityState.OfflineLocal)
                offline.TrySetResult();
        };
        var calls = 0;
        var startup = coordinator.RunStartupAsync((recovery, _) =>
        {
            calls++;
            return recovery ? Task.CompletedTask : firstLoad.Task;
        });
        var firstToken = network.OnlineToken;
        Assert.True(network.IsOnline);
        monitor.RaiseNetworkChanged(false);
        await offline.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(firstToken.IsCancellationRequested);
        Assert.False(network.IsOnline);

        var recovery = coordinator.TryReconnectAsync();
        Assert.True(network.IsOnline);
        Assert.False(network.OnlineToken.IsCancellationRequested);
        Assert.True(firstToken.IsCancellationRequested);
        firstLoad.SetResult();
        await startup.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(await recovery.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, calls);
        Assert.True(coordinator.HasCompletedOnlineBootstrap);
    }

    [Fact]
    public async Task NetworkRestoredDuringFailedStartupProbe_UsesLatestEventToReconnect()
    {
        using var monitor = new FakeNetworkChangeMonitor();
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectivity = new StubConnectivityService { CustomProbe = _ => first.Task, IsOnline = true };
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(connectivity, monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance, networkEventDebounce: TimeSpan.Zero);
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startup = coordinator.RunStartupAsync((recovery, _) =>
        {
            loaded.TrySetResult(recovery);
            return Task.CompletedTask;
        });
        connectivity.CustomProbe = null;
        monitor.RaiseNetworkChanged();
        monitor.RaiseNetworkChanged();
        first.SetResult(false);
        await startup.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(AppConnectivityState.Online, coordinator.State);
        Assert.Equal(2, connectivity.ProbeCount);
    }

    [Fact]
    public async Task RuntimeLossAndRecovery_RechecksConnectivityWithoutDuplicatingBootstrap()
    {
        using var network = new DesktopNetworkAccess();
        var connectivity = new StubConnectivityService { IsOnline = true };
        using var monitor = new FakeNetworkChangeMonitor();
        using var coordinator = StartupConnectivityCoordinator.CreateForTesting(connectivity, monitor,
            NullLogger<StartupConnectivityCoordinator>.Instance, networkEventDebounce: TimeSpan.Zero, network: network);
        var loads = 0;
        await coordinator.RunStartupAsync((_, _) =>
        {
            loads++;
            return Task.CompletedTask;
        });
        connectivity.IsOnline = false;
        monitor.RaiseNetworkChanged();
        Assert.True(coordinator.IsOfflineLocalMode);
        Assert.False(network.IsOnline);
        connectivity.IsOnline = true;
        monitor.RaiseNetworkChanged();
        Assert.True(network.IsOnline);
        Assert.Equal(1, loads);
    }

    private sealed class StubConnectivityService : INetworkConnectivityService
    {
        private int _probeCount;

        public bool IsOnline { get; set; }
        public Func<CancellationToken, Task<bool>>? CustomProbe { get; set; }
        public int ProbeCount => Volatile.Read(ref _probeCount);

        public async Task<NetworkProbeResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _probeCount);
            return new NetworkProbeResult(CustomProbe is null ? IsOnline : await CustomProbe(cancellationToken));
        }
    }

    private sealed class FakeNetworkChangeMonitor : INetworkChangeMonitor
    {
        public event Action<bool>? NetworkChanged;
        public int StartCount { get; private set; }
        public bool IsRunning { get; private set; }

        public void Start()
        {
            StartCount++;
            IsRunning = true;
        }

        public void Stop()
        {
            IsRunning = false;
        }

        public void RaiseNetworkChanged(bool available = true)
        {
            if (IsRunning)
                NetworkChanged?.Invoke(available);
        }

        public void Dispose()
        {
            IsRunning = false;
        }
    }
}
