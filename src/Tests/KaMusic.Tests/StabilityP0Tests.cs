using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using KaMusic.Core.Auth;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace KaMusic.Tests;

public sealed class LoginViewModelCountdownTests
{
    [Fact]
    public async Task SendCode_UpdatesCountdownAndIsSendingCodeOnCapturedUiSynchronizationContext()
    {
        using var uiContext = new SingleThreadSynchronizationContext();
        using var vm = CreateLoginViewModel(new StaticSuccessTransport());
        vm.Mobile = "13800138000";
        vm.CountdownInitialSeconds = 3;
        vm.CountdownInterval = TimeSpan.FromMilliseconds(20);

        var countdownValues = new List<int>();
        var countdownThreadIds = new List<int>();
        var sendingCodeThreadIds = new List<int>();
        var sendingCodeStates = new List<bool>();

        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LoginViewModel.Countdown))
            {
                countdownValues.Add(vm.Countdown);
                countdownThreadIds.Add(Environment.CurrentManagedThreadId);
            }
            else if (args.PropertyName == nameof(LoginViewModel.IsSendingCode))
            {
                sendingCodeStates.Add(vm.IsSendingCode);
                sendingCodeThreadIds.Add(Environment.CurrentManagedThreadId);
            }
        };

        await uiContext.RunAsync(() => vm.SendCodeCommand.ExecuteAsync(null));

        var countdownTask = vm.ActiveCountdownTask;
        Assert.NotNull(countdownTask);
        await countdownTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([true, false], sendingCodeStates);
        Assert.Equal([3, 2, 1, 0], countdownValues);
        Assert.NotEmpty(countdownThreadIds);
        Assert.All(countdownThreadIds, id => Assert.Equal(uiContext.ThreadId, id));
        Assert.All(sendingCodeThreadIds, id => Assert.Equal(uiContext.ThreadId, id));
        Assert.Equal(0, vm.Countdown);
        Assert.False(vm.IsSendingCode);
    }

    [Fact]
    public async Task SendCode_RestartingCountdownCancelsPriorCountdown_WithoutOverlappingDecrements()
    {
        using var uiContext = new SingleThreadSynchronizationContext();
        using var vm = CreateLoginViewModel(new StaticSuccessTransport());
        vm.Mobile = "13800138000";
        vm.CountdownInitialSeconds = 5;
        vm.CountdownInterval = TimeSpan.FromMilliseconds(35);

        var firstTickReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var valuesAfterRestart = new List<int>();
        var trackingRestart = false;

        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(LoginViewModel.Countdown))
                return;

            if (vm.Countdown <= 4)
                firstTickReached.TrySetResult();

            if (Volatile.Read(ref trackingRestart))
                valuesAfterRestart.Add(vm.Countdown);
        };

        await uiContext.RunAsync(() => vm.SendCodeCommand.ExecuteAsync(null));
        var firstTask = vm.ActiveCountdownTask;
        Assert.NotNull(firstTask);

        await firstTickReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Volatile.Write(ref trackingRestart, true);
        await uiContext.RunAsync(() => vm.SendCodeCommand.ExecuteAsync(null));
        var secondTask = vm.ActiveCountdownTask;
        Assert.NotNull(secondTask);
        Assert.NotSame(firstTask, secondTask);

        await firstTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(firstTask.IsCompletedSuccessfully);

        await secondTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(secondTask.IsCompletedSuccessfully);

        var restartStartIndex = valuesAfterRestart.IndexOf(5);
        Assert.True(restartStartIndex >= 0, $"Expected restart value 5 in sequence: [{string.Join(", ", valuesAfterRestart)}]");
        Assert.Equal([5, 4, 3, 2, 1, 0], valuesAfterRestart.Skip(restartStartIndex).ToArray());
    }

    [Fact]
    public async Task Dispose_CancelsActiveCountdownCleanly_AndPreventsNewCountdowns()
    {
        using var vm = CreateLoginViewModel(new StaticSuccessTransport());
        vm.Mobile = "13800138000";
        vm.CountdownInitialSeconds = 60;
        vm.CountdownInterval = TimeSpan.FromSeconds(10);

        await vm.SendCodeCommand.ExecuteAsync(null);
        var activeTask = vm.ActiveCountdownTask;
        Assert.NotNull(activeTask);
        Assert.Equal(60, vm.Countdown);
        Assert.False(activeTask.IsCompleted);

        vm.Dispose();
        vm.Dispose();

        await activeTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(activeTask.IsCompletedSuccessfully);
        Assert.Equal(60, vm.Countdown);

        await vm.SendCodeCommand.ExecuteAsync(null);
        Assert.Same(activeTask, vm.ActiveCountdownTask);
    }

    [Fact]
    public async Task Dispose_WhileSendCodeInFlight_DoesNotStartCountdownAfterResponse()
    {
        var transport = new GatedSuccessTransport();
        using var vm = CreateLoginViewModel(transport);
        vm.Mobile = "13800138000";
        vm.CountdownInitialSeconds = 10;
        vm.CountdownInterval = TimeSpan.FromMilliseconds(20);

        var sendTask = vm.SendCodeCommand.ExecuteAsync(null);
        await transport.RequestStarted.WaitAsync(TimeSpan.FromSeconds(2));

        vm.Dispose();
        transport.ReleaseSuccess();

        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(vm.ActiveCountdownTask);
        Assert.Equal(0, vm.Countdown);
    }

    private static LoginViewModel CreateLoginViewModel(IKgTransport transport)
    {
        var session = new KgSessionManager(new CookieContainer(), new InMemorySessionPersistence());
        var loginClient = new LoginClient(transport, session);
        var registerClient = new RegisterClient(transport, session);
        return new LoginViewModel(
            loginClient,
            registerClient,
            new WeakReferenceMessenger(),
            NullLogger<LoginViewModel>.Instance);
    }

    private sealed class StaticSuccessTransport : IKgTransport
    {
        public Task<JsonElement> SendAsync(KgRequest request)
        {
            using var doc = JsonDocument.Parse("""{"status":1,"errcode":0,"data":{}}""");
            return Task.FromResult(doc.RootElement.Clone());
        }
    }

    private sealed class GatedSuccessTransport : IKgTransport
    {
        private readonly TaskCompletionSource _requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<JsonElement> _response = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RequestStarted => _requestStarted.Task;

        public Task<JsonElement> SendAsync(KgRequest request)
        {
            _requestStarted.TrySetResult();
            return _response.Task;
        }

        public void ReleaseSuccess()
        {
            using var doc = JsonDocument.Parse("""{"status":1,"errcode":0,"data":{}}""");
            _response.TrySetResult(doc.RootElement.Clone());
        }
    }

    private sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;

        public int ThreadId => _thread.ManagedThreadId;

        public SingleThreadSynchronizationContext()
        {
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "StabilityP0Tests.UiThread"
            };
            _thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
            }
        }

        public Task RunAsync(Func<Task> action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try
                {
                    await action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        private void RunLoop()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(2));
            _queue.Dispose();
        }
    }
}

[Collection("App storage")]
public sealed class SettingsManagerOutputDeviceDecouplingTests : IDisposable
{
    private readonly string _originalData = AppStoragePaths.DataDirectory;
    private readonly string _originalCache = AppStoragePaths.CacheDirectory;
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, $"stability-p0-{Guid.NewGuid():N}");

    public SettingsManagerOutputDeviceDecouplingTests()
    {
        AppStoragePaths.Configure(Path.Combine(_root, "files"), Path.Combine(_root, "cache"));
        Directory.CreateDirectory(AppStoragePaths.DataDirectory);
        SettingsManager.ConfigureProtector(new PassThroughSessionProtector());
        SettingsManager.ConfigureOutputDeviceValidator(null);
    }

    public void Dispose()
    {
        SettingsManager.FlushPendingSave();
        SettingsManager.ConfigureOutputDeviceValidator(null);
        SettingsManager.ConfigureProtector(new PassThroughSessionProtector());
        AppDatabase.CloseAllPools();
        AppStoragePaths.Configure(_originalData, _originalCache);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void LoadAndNormalizeSettings_WithoutValidator_DoesNotProbeAudioHardware_AndPreservesConfiguredDeviceId()
    {
        AppSqliteStore.SaveValue("settings", "app", """{"AudioOutputDeviceId":42}""");

        SettingsManager.Load();

        Assert.Equal(42, SettingsManager.Settings.AudioOutputDeviceId);

        SettingsManager.Settings.AudioOutputDeviceId = -7;
        SettingsManager.NormalizeSettings();

        Assert.Equal(AppSettings.SystemDefaultAudioOutputDeviceId, SettingsManager.Settings.AudioOutputDeviceId);
    }

    [Fact]
    public void LoadAndNormalizeSettings_WithInjectedValidator_RespectsAvailableAndUnavailableDevices()
    {
        var probedDeviceIds = new List<int>();
        SettingsManager.ConfigureOutputDeviceValidator(id =>
        {
            probedDeviceIds.Add(id);
            return id == 3;
        });

        AppSqliteStore.SaveValue("settings", "app", """{"AudioOutputDeviceId":3}""");
        SettingsManager.Load();
        Assert.Equal(3, SettingsManager.Settings.AudioOutputDeviceId);
        Assert.Equal([3], probedDeviceIds);

        AppSqliteStore.SaveValue("settings", "app", """{"AudioOutputDeviceId":99}""");
        SettingsManager.Load();
        Assert.Equal(AppSettings.SystemDefaultAudioOutputDeviceId, SettingsManager.Settings.AudioOutputDeviceId);
        Assert.Equal([3, 99], probedDeviceIds);

        AppSqliteStore.SaveValue("settings", "app", """{"AudioOutputDeviceId":-1}""");
        SettingsManager.Load();
        Assert.Equal(AppSettings.SystemDefaultAudioOutputDeviceId, SettingsManager.Settings.AudioOutputDeviceId);
        Assert.Equal([3, 99], probedDeviceIds);
    }

    [Fact]
    public void ValidateAudioOutputDevice_FallsBackToSystemDefault_WhenValidatorRejectsOrThrows()
    {
        AppSqliteStore.SaveValue("settings", "app", """{"AudioOutputDeviceId":7}""");
        SettingsManager.Load();
        Assert.Equal(7, SettingsManager.Settings.AudioOutputDeviceId);

        Assert.False(SettingsManager.ValidateAudioOutputDevice(id => id == 7));
        Assert.Equal(7, SettingsManager.Settings.AudioOutputDeviceId);

        Assert.True(SettingsManager.ValidateAudioOutputDevice(_ => false));
        Assert.Equal(AppSettings.SystemDefaultAudioOutputDeviceId, SettingsManager.Settings.AudioOutputDeviceId);

        SettingsManager.Settings.AudioOutputDeviceId = 8;
        Assert.True(SettingsManager.ValidateAudioOutputDevice(
            _ => throw new InvalidOperationException("Simulated audio backend failure")));
        Assert.Equal(AppSettings.SystemDefaultAudioOutputDeviceId, SettingsManager.Settings.AudioOutputDeviceId);
    }
}
