using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using KugouAvaloniaPlayer.Models;
using KaMusic.Core.Radio;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using Xunit;
using KaMusic.Core.Playback;

namespace KaMusic.Mobile.Tests;

public sealed class PlaybackWatchdogTests : IDisposable
{
    private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);
    private readonly DelayedSource _source = new();
    private readonly RecoveryLog _log = new();
    private readonly SongItem _current = new() { Name = "当前", Hash = "current" };
    private readonly SongItem _next = new() { Name = "下一首", Hash = "next" };

    private PlayerViewModel CreatePlayer()
    {
        var player = _app.EnsureRootInitialized().ShellViewModel.Player;
        Source(player) = _source;
        Logger(player) = _log;
        player.PlaybackQueue.AddRange([_current, _next]);
        player.CurrentPlayingSong = player.DisplayedPlayingSong = _current;
        player.IsPlayingAudio = true;
        return player;
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NaturalEnd_SuppressesWatchdogBeforeDispatchAndDuringResolution(bool repeat)
    {
        var player = CreatePlayer();
        player.ApplyPlayMode(repeat ? PlayMode.RepeatOne : PlayMode.Normal, saveSettings: false);
        OnPlaybackEnded(player);
        AssertWaiting(player);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(repeat ? _current : _next, _source.Requested);
        AssertWaiting(player);

        // 解析终止且没有后继请求时，不能永远保持“播放中”。
        var stopped = WaitForStop(player);
        _source.Fail();
        await stopped;
        Assert.False(player.IsPlayingAudio);
        Assert.False(_log.Recovered.Task.IsCompleted);
    }

    private static Task WaitForStop(PlayerViewModel player)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(player.IsPlayingAudio) && !player.IsPlayingAudio)
                stopped.TrySetResult();
        };
        return stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [AvaloniaFact]
    public async Task PersonalFmEnd_WaitsForFmBeforeSourceResolution()
    {
        var player = CreatePlayer();
        var fm = PersonalFm(player);
        await fm.StartAsync([_current, _next], default, default);
        var gate = FmLock(fm.Engine);
        await gate.WaitAsync();
        var stopped = WaitForStop(player);
        try
        {
            OnPlaybackEnded(player);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(_source.Requested);
            AssertWaiting(player);
        }
        finally
        {
            // 清空会话再放行，模拟没有下一首，避免真实网络上报。
            fm.Clear();
            gate.Release();
        }
        await stopped;
        Assert.False(_log.Recovered.Task.IsCompleted);
    }

    [AvaloniaFact]
    public async Task PauseWhileResolvingAfterEnd_DoesNotRequestTheFinishedSong()
    {
        var player = CreatePlayer();
        OnPlaybackEnded(player);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(_next, _source.Requested);
        player.TogglePlayPauseCommand.Execute(null);
        Assert.False(player.IsPlayingAudio);
        var gate = PlayLock(player);
        Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(3)));
        gate.Release();
        Assert.Same(_next, _source.Requested);
        Assert.False(_log.Recovered.Task.IsCompleted);
    }

    [AvaloniaFact]
    public async Task ManualChange_SuppressesRecoveryWhileQueuedAndResolving_ThenRearmsOnFailure()
    {
        var player = CreatePlayer();
        var gate = PlayLock(player);
        await gate.WaitAsync();
        var change = player.PlayNextCommand.ExecuteAsync(null);
        try
        {
            Assert.Null(_source.Requested);
            AssertWaiting(player);
        }
        finally
        {
            gate.Release();
        }

        await _source.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Same(_next, _source.Requested);
        AssertWaiting(player);
        _source.Fail();
        await change;

        // 原曲未自然结束，手动切歌失败后仍应处理真实的意外停止。
        TickAfterTimeout(player);
        Assert.Equal(1, Attempts(player));
        await _log.Recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(player.IsPlayingAudio);
    }

    private void AssertWaiting(PlayerViewModel player)
    {
        // 连续跨过恢复阈值和最大重试次数，不能重播旧流或提前通知系统暂停。
        for (var i = 0; i < 3; i++)
            TickAfterTimeout(player);
        CheckPlaybackStallWatchdog(player, 30);
        StalledSince(player) = Environment.TickCount64 - 7000;
        CheckPlaybackStallWatchdog(player, 30);
        Assert.Equal(0, Attempts(player));
        Assert.False(_log.Recovered.Task.IsCompleted);
        Assert.True(player.IsPlayingAudio);
        Assert.Same(_current, player.DisplayedPlayingSong);
    }

    private static void TickAfterTimeout(PlayerViewModel player)
    {
        StoppedSince(player) = Environment.TickCount64 - 2000;
        OnPlaybackTimerTick(player, null, EventArgs.Empty);
    }

    public void Dispose() => _app.Shutdown();

    private sealed class DelayedSource : IPlaybackSourceRecoveryService
    {
        private readonly TaskCompletionSource<PlaybackSourceResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SongItem? Requested { get; private set; }

        public Task<PlaybackSourceResult> ResolveWithRecoveryAsync(SongItem song, string quality, CancellationToken token)
        {
            Requested = song;
            Started.TrySetResult();
            return _result.Task.WaitAsync(token);
        }

        public void Fail() => _result.SetResult(PlaybackSourceResult.Failed(
            PlaybackSourceFailureReason.LoginRequired, PlaybackSourceOrigin.KugouCatalog));
    }

    private sealed class RecoveryLog : ILogger<PlayerViewModel>
    {
        public TaskCompletionSource Recovered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        {
            if (level == LogLevel.Warning && format(state, ex).Contains("recovered="))
                Recovered.TrySetResult();
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void OnPlaybackEnded(PlayerViewModel player);
    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void OnPlaybackTimerTick(PlayerViewModel player, object? sender, EventArgs args);
    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void CheckPlaybackStallWatchdog(PlayerViewModel player, double positionSeconds);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playbackSourceRecoveryService")]
    private static extern ref IPlaybackSourceRecoveryService Source(PlayerViewModel player);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_logger")]
    private static extern ref ILogger<PlayerViewModel> Logger(PlayerViewModel player);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playSongLock")]
    private static extern ref SemaphoreSlim PlayLock(PlayerViewModel player);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_personalFmService")]
    private static extern ref PersonalFmService PersonalFm(PlayerViewModel player);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lock")]
    private static extern ref SemaphoreSlim FmLock(PersonalFmEngine engine);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_watchdogStoppedSinceTick")]
    private static extern ref long StoppedSince(PlayerViewModel player);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_watchdogStalledSinceTick")]
    private static extern ref long StalledSince(PlayerViewModel player);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_watchdogRecoveryAttempts")]
    private static extern ref int Attempts(PlayerViewModel player);
}
