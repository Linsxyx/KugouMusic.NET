using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.Startup;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KaMusic.Tests;

public sealed class StartupSingleInstanceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _pipeName;
    private readonly string _mutexName;

    public StartupSingleInstanceTests()
    {
        var token = Guid.NewGuid().ToString("N")[..8];
        _tempDir = Path.Combine(Path.GetTempPath(), $"km-si-{token}");
        Directory.CreateDirectory(_tempDir);
        _pipeName = $"KugouAvaloniaPlayer.TestPipe.{token}";
        _mutexName = $"KugouAvaloniaPlayer.TestMutex.{token}";
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 临时测试目录清理失败不影响断言结果
        }
    }

    private StartupInstanceOptions CreateOptions(
        int forwardRetryCount = 5,
        int connectTimeoutMs = 500,
        int retryDelayMs = 40) =>
        new(
            MutexName: _mutexName,
            PipeName: _pipeName,
            UnixEndpointDirectory: _tempDir,
            ForwardRetryCount: forwardRetryCount,
            ConnectTimeoutMilliseconds: connectTimeoutMs,
            RetryDelayMilliseconds: retryDelayMs);

    [Fact]
    public async Task SecondaryInstanceForwardsActivationToPrimaryAndShowsMainWindow()
    {
        var options = CreateOptions();
        var windowService = new RecordingMainWindowService();
        using var activationService = new RecordingStartupActivationService(
            new StartupActivationService(NullLogger<StartupActivationService>.Instance, windowService));

        using var primary = new StartupInstanceCoordinator(options);
        Assert.Equal(StartupInstanceLaunchResult.LaunchAsPrimary, primary.TryAcquireOrForward([]));
        Assert.True(primary.OwnsInstanceLock);

        using var server = StartupActivationServer.CreateForTesting(
            activationService,
            new InlineDispatcher(),
            NullLogger<StartupActivationServer>.Instance,
            options);
        server.Start();

        using var secondary = new StartupInstanceCoordinator(options);
        var result = secondary.TryAcquireOrForward(["--from-desktop-menu"]);

        Assert.Equal(StartupInstanceLaunchResult.ForwardedToPrimary, result);
        Assert.False(secondary.OwnsInstanceLock);

        var received = await activationService.WaitNextRequestAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(StartupActivationConstants.ActivateKind, received.Kind);
        Assert.Equal(["--from-desktop-menu"], received.Args);
        Assert.Equal(1, windowService.ShowCount);
    }

    [Fact]
    public async Task RepeatedSecondaryActivationsDeliverReliablyWithoutSocketRebindGap()
    {
        var options = CreateOptions();
        var windowService = new RecordingMainWindowService();
        using var activationService = new RecordingStartupActivationService(
            new StartupActivationService(NullLogger<StartupActivationService>.Instance, windowService));

        using var primary = new StartupInstanceCoordinator(options);
        Assert.Equal(StartupInstanceLaunchResult.LaunchAsPrimary, primary.TryAcquireOrForward([]));

        using var server = StartupActivationServer.CreateForTesting(
            activationService,
            new InlineDispatcher(),
            NullLogger<StartupActivationServer>.Instance,
            options);
        server.Start();

        const int attempts = 5;
        for (var i = 0; i < attempts; i++)
        {
            using var secondary = new StartupInstanceCoordinator(options);
            Assert.Equal(
                StartupInstanceLaunchResult.ForwardedToPrimary,
                secondary.TryAcquireOrForward([$"arg-{i}"]));

            var received = await activationService.WaitNextRequestAsync(TimeSpan.FromSeconds(3));
            Assert.Equal([$"arg-{i}"], received.Args);
        }

        Assert.Equal(attempts, windowService.ShowCount);
    }

    [Fact]
    public async Task ServerRecoversAutomaticallyFromStaleUnixSocketFile()
    {
        if (OperatingSystem.IsWindows())
            return;

        var options = CreateOptions();
        var staleSocketPath = options.ResolveUnixSocketPath();
        await File.WriteAllTextAsync(staleSocketPath, "stale-socket-placeholder");
        Assert.True(File.Exists(staleSocketPath));

        var windowService = new RecordingMainWindowService();
        using var activationService = new RecordingStartupActivationService(
            new StartupActivationService(NullLogger<StartupActivationService>.Instance, windowService));

        using var primary = new StartupInstanceCoordinator(options);
        Assert.Equal(StartupInstanceLaunchResult.LaunchAsPrimary, primary.TryAcquireOrForward([]));

        using var server = StartupActivationServer.CreateForTesting(
            activationService,
            new InlineDispatcher(),
            NullLogger<StartupActivationServer>.Instance,
            options);
        server.Start();

        using var secondary = new StartupInstanceCoordinator(options);
        Assert.Equal(StartupInstanceLaunchResult.ForwardedToPrimary, secondary.TryAcquireOrForward([]));

        await activationService.WaitNextRequestAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, windowService.ShowCount);

        server.Stop();
        Assert.False(File.Exists(staleSocketPath));
    }

    [Fact]
    public void SecondaryTakesOverAfterPrimaryReleasesLockAndLockFileRemainsStable()
    {
        var options = CreateOptions(forwardRetryCount: 2, connectTimeoutMs: 100, retryDelayMs: 20);
        var lockPath = options.ResolveUnixLockFilePath();

        var primary = new StartupInstanceCoordinator(options);
        Assert.Equal(StartupInstanceLaunchResult.LaunchAsPrimary, primary.TryAcquireOrForward([]));
        Assert.True(primary.OwnsInstanceLock);

        primary.Dispose();
        Assert.False(primary.OwnsInstanceLock);
        if (!OperatingSystem.IsWindows())
            Assert.True(File.Exists(lockPath));

        using var nextPrimary = new StartupInstanceCoordinator(options);
        Assert.Equal(StartupInstanceLaunchResult.LaunchAsPrimary, nextPrimary.TryAcquireOrForward([]));
        Assert.True(nextPrimary.OwnsInstanceLock);
    }

    [Fact]
    public void SecondaryExitsWithoutSpawningDuplicateWhenPrimaryHoldsLockWithoutServer()
    {
        var options = CreateOptions(forwardRetryCount: 3, connectTimeoutMs: 80, retryDelayMs: 20);

        using var primary = new StartupInstanceCoordinator(options);
        Assert.Equal(StartupInstanceLaunchResult.LaunchAsPrimary, primary.TryAcquireOrForward([]));

        using var secondary = new StartupInstanceCoordinator(options);
        var result = secondary.TryAcquireOrForward([]);

        Assert.Equal(StartupInstanceLaunchResult.PrimaryRunningWithoutAck, result);
        Assert.False(secondary.OwnsInstanceLock);
    }

    [Fact]
    public async Task SecondaryTakesOverMidRetryWhenPrimaryReleasesLockDuringForwardWindow()
    {
        var options = CreateOptions(forwardRetryCount: 15, connectTimeoutMs: 80, retryDelayMs: 30);

        var primary = new StartupInstanceCoordinator(options);
        Assert.Equal(StartupInstanceLaunchResult.LaunchAsPrimary, primary.TryAcquireOrForward([]));

        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(80);
            primary.Dispose();
        });

        using var secondary = new StartupInstanceCoordinator(options);
        var result = secondary.TryAcquireOrForward([]);
        await releaseTask;

        Assert.Equal(StartupInstanceLaunchResult.LaunchAsPrimaryAfterForwardRetryFailure, result);
        Assert.True(secondary.OwnsInstanceLock);
    }

    [Fact]
    public async Task ActivationServiceShowsWindowForBothEmptyAndArgBearingActivateRequests()
    {
        var windowService = new RecordingMainWindowService();
        var service = new StartupActivationService(NullLogger<StartupActivationService>.Instance, windowService);

        await service.HandleAsync(StartupActivationRequest.CreateActivate([]), CancellationToken.None);
        await service.HandleAsync(StartupActivationRequest.CreateActivate(["file.mp3"], "token-123"), CancellationToken.None);
        await service.HandleAsync(new StartupActivationRequest("unknown", []), CancellationToken.None);

        Assert.Equal(2, windowService.ShowCount);
    }

    [Fact]
    public void UnixEndpointResolverPrefersXdgRuntimeDirAndRespectsSocketPathLimit()
    {
        var runtimeRoot = Path.Combine(_tempDir, "xdg");
        Directory.CreateDirectory(runtimeRoot);

        var linuxResolved = StartupEndpointResolver.ResolveUnixEndpointDirectory(
            StartupActivationConstants.UnixDirectoryName,
            isLinux: true,
            isMacOS: false,
            xdgRuntimeDir: runtimeRoot,
            localAppData: "/should/not/be/preferred",
            tempPath: _tempDir,
            userScopeKey: "1000");

        Assert.Equal(Path.Combine(runtimeRoot, StartupActivationConstants.UnixDirectoryName), linuxResolved);
        Assert.True(StartupEndpointResolver.IsSocketPathWithinLimit(linuxResolved));

        // 构造超过 100 字节上限的超长路径，验证自动跳过并回退到合法短路径
        var overlongLocalAppData = Path.Combine(_tempDir, new string('a', 95));
        var fallbackResolved = StartupEndpointResolver.ResolveUnixEndpointDirectory(
            StartupActivationConstants.UnixDirectoryName,
            isLinux: false,
            isMacOS: true,
            xdgRuntimeDir: null,
            localAppData: overlongLocalAppData,
            tempPath: _tempDir,
            userScopeKey: "1000");

        Assert.NotEqual(Path.Combine(overlongLocalAppData, "kugou", "run"), fallbackResolved);
        Assert.True(Encoding.UTF8.GetByteCount(Path.Combine(fallbackResolved, StartupActivationConstants.UnixSocketFileName)) <=
                    StartupActivationConstants.MaxUnixSocketPathBytes);
    }

    private sealed class RecordingMainWindowService : IMainWindowService
    {
        public int ShowCount;
        public void ShowMainWindow() => Interlocked.Increment(ref ShowCount);
        public void Minimize() { }
        public void ToggleFullScreen() { }
        public void ToggleMaximize() { }
        public void Close() { }
    }

    private sealed class RecordingStartupActivationService(IStartupActivationService inner) : IStartupActivationService, IDisposable
    {
        private readonly ConcurrentQueue<StartupActivationRequest> _requests = new();
        private readonly SemaphoreSlim _signal = new(0);

        public async Task HandleAsync(StartupActivationRequest request, CancellationToken cancellationToken)
        {
            await inner.HandleAsync(request, cancellationToken);
            _requests.Enqueue(request);
            _signal.Release();
        }

        public async Task<StartupActivationRequest> WaitNextRequestAsync(TimeSpan timeout)
        {
            Assert.True(await _signal.WaitAsync(timeout), "Timed out waiting for startup activation request.");
            Assert.True(_requests.TryDequeue(out var request));
            return request;
        }

        public void Dispose() => _signal.Dispose();
    }

    private sealed class InlineDispatcher : IUiDispatcherService
    {
        public Dispatcher Dispatcher => Dispatcher.UIThread;
        public bool CheckAccess() => true;
        public void RunOrPost(Action action) => action();
        public void RunOrPost(Action action, DispatcherPriority priority) => action();
    }
}
