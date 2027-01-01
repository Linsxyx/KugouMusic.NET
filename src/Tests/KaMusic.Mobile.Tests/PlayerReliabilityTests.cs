using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using KaMusic.Core.Contracts;
using KaMusic.Mobile.Services;
using KuGou.Net.Abstractions;
using KuGou.Net.Clients;
using KuGou.Net.Infrastructure.Http;
using KuGou.Net.Protocol.Session;
using KuGou.Net.Protocol.Transport;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using KugouAvaloniaPlayer.ViewModels;
using ManagedBass;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;
using Xunit;
using KaMusic.Core.Playback;

namespace KaMusic.Mobile.Tests;

public sealed class PlayerReliabilityTests : IDisposable
{
    private const string OriginalUrl = "https://example.invalid/music.wav?sig=old";
    private const string RenewedUrl = "https://example.invalid/music.wav?sig=new";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly MobileTestApp _app = Assert.IsType<MobileTestApp>(Application.Current);
    private readonly Session _session = new();
    private readonly Resolver _resolver = new();
    private readonly SongItem _song = new() { Name = "First", Hash = "first", DurationSeconds = 20 };
    private readonly SongItem _next = new() { Name = "Second", Hash = "second", DurationSeconds = 20 };
    private readonly PlayerViewModel _vm;
    private readonly Coordinator _audio;

    public PlayerReliabilityTests()
    {
        _app.Shutdown();
        MobileApp.ConfigurePlatform(new Platform(_session));
        SimpleAudioPlayer.Initialize(0);
        _vm = _app.EnsureRootInitialized().ShellViewModel.Player;
        _audio = new Coordinator(Playback(_vm.Engine).Player);
        Playback(_vm.Engine) = _audio;
        Source(_vm.Engine) = _resolver;
        _vm.SetSeamlessTransitionEnabled(false);
        _vm.SetVolumeNormalizationEnabled(false);
        _vm.MusicQuality = AudioQuality.High;
        _vm.PlaybackQueue.AddRange([_song, _next]);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingOnlyNextSongDiscardsPreloadBeforeAutoTransition(bool preserveOutro)
    {
        await _vm.PlaySongAsync(_song);
        _vm.SetSeamlessTransitionEnabled(true);
        _vm.SetPreserveOutro(preserveOutro);
        await EnsurePreparedNextTrackAsync(_vm, PlayVersion(_vm), CancellationToken.None);
        Assert.True(_audio.Player.HasPreparedTrack);

        await _vm.RemoveFromQueueCommand.ExecuteAsync(_next);
        TryStartAutoCrossfade(_vm, 2, 18);

        Assert.Same(_song, _vm.CurrentPlayingSong);
        Assert.False(_audio.Player.IsCrossfading);
        Assert.False(_audio.Player.HasPreparedTrack);
        Assert.True(_audio.Player.IsPlaying);
    }

    [AvaloniaFact]
    public void PlaybackClockNotifiesOnlyWhenDisplayedSecondChanges()
    {
        _vm.IsDraggingProgress = true;
        _vm.CurrentPositionSeconds = 0;
        var seconds = new List<int>();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.CurrentWholeSeconds))
                seconds.Add(_vm.CurrentWholeSeconds);
        };

        _vm.CurrentPositionSeconds = 0.99;
        _vm.CurrentPositionSeconds = 1;
        _vm.CurrentPositionSeconds = 1.75;
        Assert.Equal(1.75, _vm.CurrentPosition.TotalSeconds);
        _vm.CurrentPositionSeconds = 65.25;
        _vm.CurrentPositionSeconds = 0.5;
        Assert.Equal([1, 65, 0], seconds);
    }

    [AvaloniaFact]
    public async Task EditingQueueKeepsUnchangedPreloadAndReplacesItWhenNextChanges()
    {
        await _vm.PlaySongAsync(_song);
        _vm.SetSeamlessTransitionEnabled(true);
        await EnsurePreparedNextTrackAsync(_vm, PlayVersion(_vm), CancellationToken.None);
        var third = new SongItem { Name = "Third", Hash = "third" };
        _vm.PlaybackQueue.Add(third);
        Assert.True(_audio.Player.HasPreparedTrack);

        ((IPlaybackCommands)_vm).AddToNext(third);
        Assert.False(_audio.Player.HasPreparedTrack);
        await EnsurePreparedNextTrackAsync(_vm, PlayVersion(_vm), CancellationToken.None);
        Assert.Equal(["Second", "Third"], _audio.Prepared);
        Assert.True(_audio.Player.HasPreparedTrack);
    }

    [AvaloniaFact]
    public async Task LatePreloadCannotReplaceNewUpcomingSong()
    {
        await _vm.PlaySongAsync(_song);
        _vm.SetSeamlessTransitionEnabled(true);
        var delayed = _resolver.DelayNext();
        var pending = EnsurePreparedNextTrackAsync(_vm, PlayVersion(_vm), CancellationToken.None);
        var token = _resolver.Requests.Last().Token;
        Assert.False(pending.IsCompleted);

        await _vm.RemoveFromQueueCommand.ExecuteAsync(_next);
        _vm.PlaybackQueue.Add(new SongItem { Name = "Third", Hash = "third" });
        await EnsurePreparedNextTrackAsync(_vm, PlayVersion(_vm), CancellationToken.None);
        delayed.SetResult(Remote(OriginalUrl));
        await pending.WaitAsync(Timeout);

        Assert.True(token.IsCancellationRequested);
        Assert.Equal(["Third"], _audio.Prepared);
        Assert.True(_audio.Player.HasPreparedTrack);
    }

    [AvaloniaFact]
    public async Task ReorderingQueueDuringCrossfadeKeepsTheActiveTransition()
    {
        await _vm.PlaySongAsync(_song);
        _vm.SetSeamlessTransitionEnabled(true);
        _vm.SetPreserveOutro(false);
        _vm.PlaybackQueue.Add(new SongItem { Name = "Third", Hash = "third" });
        await EnsurePreparedNextTrackAsync(_vm, PlayVersion(_vm), CancellationToken.None);
        TryStartAutoCrossfade(_vm, 2, 18);
        Assert.Same(_next, _vm.CurrentPlayingSong);
        Assert.True(_audio.Player.IsCrossfading);

        Assert.True(_vm.MoveQueueItem(2, 0));
        Assert.True(_audio.Player.IsCrossfading);
        Assert.Same(_next, _vm.CurrentPlayingSong);
    }

    [AvaloniaFact]
    public async Task AutoCrossfadeBeforePreparedNormalizationCompletes_StillAppliesNormalizationToActiveTrack()
    {
        var loudWave = CreateLoudWave(durationSeconds: 2, amplitude: 0.8f);
        var firstUri = $"test-vm-norm://first-{Guid.NewGuid():N}.wav";
        var nextUri = $"test-vm-norm://next-{Guid.NewGuid():N}.wav";
        var enteredAnalysis = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowAnalysis = new ManualResetEventSlim(false);
        SimpleAudioPlayer.CustomSourceOpener = source =>
            string.Equals(source, nextUri, StringComparison.Ordinal)
                ? new GatedWaveStream(loudWave, enteredAnalysis, allowAnalysis)
                : null;

        try
        {
            _resolver.ResolveForTrack = track => track.Hash == _next.Hash
                ? PlaybackSourceResult.Local(nextUri)
                : PlaybackSourceResult.Local(firstUri);
            _vm.MusicVolume = 0.8f;
            _vm.SetVolumeNormalizationEnabled(true);
            _vm.SetSeamlessTransitionEnabled(true);
            _vm.SetPreserveOutro(false);

            await _vm.PlaySongAsync(_song);
            await EnsurePreparedNextTrackAsync(_vm, PlayVersion(_vm), CancellationToken.None);
            await enteredAnalysis.Task.WaitAsync(Timeout);
            Assert.True(_audio.Player.HasPreparedTrack);

            // Commit auto-crossfade while the next track's loudness analysis is still blocked.
            TryStartAutoCrossfade(_vm, 2, 18);
            Assert.Same(_next, _vm.CurrentPlayingSong);
            Assert.Equal(1.0f, _audio.Player.ActiveNormalizationGain, precision: 3);

            allowAnalysis.Set();

            var deadline = DateTime.UtcNow + Timeout;
            while (DateTime.UtcNow < deadline && _audio.Player.ActiveNormalizationGain >= 0.7f)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(25);
            }

            Assert.InRange(_audio.Player.ActiveNormalizationGain, 0.1f, 0.7f);
        }
        finally
        {
            allowAnalysis.Set();
            SimpleAudioPlayer.CustomSourceOpener = null;
        }
    }

    [AvaloniaFact]
    public async Task RemovingAnotherSongDoesNotCancelSingleRepeat()
    {
        await _vm.PlaySongAsync(_song);
        _vm.SetSeamlessTransitionEnabled(true);
        _vm.ApplyPlayMode(PlayMode.RepeatOne, saveSettings: false);
        await EnsurePreparedNextTrackAsync(_vm, PlayVersion(_vm), CancellationToken.None);

        await _vm.RemoveFromQueueCommand.ExecuteAsync(_next);

        Assert.True(_audio.Player.HasPreparedTrack);
        Assert.Equal(["First"], _audio.Prepared);
    }

    [AvaloniaFact]
    public async Task DuplicateHashAtTail_AutoAdvanceWrapsToFirstSongInsteadOfLoopingLastTwo()
    {
        var s0 = new SongItem { Name = "Zero", Hash = "h0", DurationSeconds = 20 };
        var a1 = new SongItem { Name = "DupA-1", Hash = "dup", DurationSeconds = 20 };
        var b = new SongItem { Name = "BeforeLast", Hash = "hb", DurationSeconds = 20 };
        var a2 = new SongItem { Name = "DupA-2", Hash = "dup", DurationSeconds = 20 };

        await _vm.PlaySongAsync(s0, [s0, a1, b, a2]);
        Assert.Same(s0, _vm.CurrentPlayingSong);

        async Task AdvanceByPlaybackEndAsync(SongItem expected)
        {
            OnPlaybackEnded(_vm);
            await WaitUntilAsync(() => ReferenceEquals(_vm.CurrentPlayingSong, expected) && _vm.IsPlayingAudio);
        }

        await AdvanceByPlaybackEndAsync(a1);
        await AdvanceByPlaybackEndAsync(b);
        await AdvanceByPlaybackEndAsync(a2);
        // 放完最后一首重复 Hash 曲目后应回到第 0 首，而不是回到 BeforeLast 陷入最后两首循环
        await AdvanceByPlaybackEndAsync(s0);

        Assert.Same(s0, _vm.CurrentPlayingSong);
    }

    [AvaloniaFact]
    public async Task RemovingInactiveDuplicate_LeavesActiveDuplicatePlaying()
    {
        var a1 = new SongItem { Name = "DupA-1", Hash = "dup", DurationSeconds = 20 };
        var b = new SongItem { Name = "Middle", Hash = "hb", DurationSeconds = 20 };
        var a2 = new SongItem { Name = "DupA-2", Hash = "dup", DurationSeconds = 20 };

        await _vm.PlaySongAsync(a2, [a1, b, a2]);
        Assert.Same(a2, _vm.CurrentPlayingSong);

        await _vm.RemoveFromQueueCommand.ExecuteAsync(a1);

        Assert.Same(a2, _vm.CurrentPlayingSong);
        Assert.Equal(2, _vm.PlaybackQueue.Count);
        Assert.DoesNotContain(_vm.PlaybackQueue, s => ReferenceEquals(s, a1));
        Assert.Contains(_vm.PlaybackQueue, s => ReferenceEquals(s, a2));
        Assert.True(_audio.Player.IsPlaying);
    }

    [AvaloniaFact]
    public async Task HandlePlayError_AfterCurrentSongAssigned_SyncsOriginalQueueAndAdvancesToNextSong()
    {
        var s0 = new SongItem { Name = "First", Hash = "h0", DurationSeconds = 20 };
        var s1 = new SongItem { Name = "Broken", Hash = "h1", DurationSeconds = 20 };
        var s2 = new SongItem { Name = "Third", Hash = "h2", DurationSeconds = 20 };
        _resolver.ResolveForTrack = track => track.Hash == "h1" ? Remote(Coordinator.BadUrl) : Remote(OriginalUrl);

        await _vm.PlaySongAsync(s0, [s0, s1, s2]);
        Assert.Same(s0, _vm.CurrentPlayingSong);

        // 切到 s1：解析成功进入 LoadAsync 失败，触发 HandlePlayError 后应移除 s1 并接着播 s2，不能跳回 s0
        await _vm.PlayNextCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => ReferenceEquals(_vm.CurrentPlayingSong, s2) && _vm.IsPlayingAudio);

        Assert.Same(s2, _vm.CurrentPlayingSong);
        Assert.Equal(["First", "Third"], _vm.PlaybackQueue.Select(s => s.Name));
        Assert.Equal(["First", "Third"], QueueManager(_vm).OriginalQueue.Select(s => s.Name));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate())
                return;
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate());
    }

    [AvaloniaFact]
    public async Task FavoriteChangesAndToggleCommandNotifyMediaSession()
    {
        UseFavorites(_song);
        await _vm.PlaySongAsync(_song);
        _vm.IsLiked = true;
        Assert.Equal([true], _session.FavoriteStates);

        await _vm.ToggleLikeCommand.ExecuteAsync(null);
        Assert.False(_vm.IsLiked);
        await _vm.ToggleLikeCommand.ExecuteAsync(null);
        Assert.True(_vm.IsLiked);
        await _vm.ToggleLikeCommand.ExecuteAsync(null);
        Assert.False(_vm.IsLiked);
        Assert.Equal([true, false, true, false], _session.FavoriteStates);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadingFavoritesRefreshesDisplayedOrCurrentSongOnUiThread(bool hasDisplayedSong)
    {
        UseFavorites(_song);
        _vm.CurrentPlayingSong = hasDisplayedSong ? _next : _song;
        _vm.DisplayedPlayingSong = hasDisplayedSong ? _song : null;
        Assert.False(_vm.IsLiked);

        await Task.Run(_vm.LoadLikeListAsync).WaitAsync(Timeout);

        Assert.True(_vm.IsLiked);
        Assert.Equal([true], _session.FavoriteStates);
    }

    [AvaloniaFact]
    public async Task LateUnlikeCannotClearNextSongsFavoriteState()
    {
        var transport = UseFavorites(_song, _next);
        var remove = transport.DelayRemove();
        await _vm.PlaySongAsync(_song);
        await _vm.LoadLikeListAsync();
        Assert.True(_vm.IsLiked);
        var toggle = _vm.ToggleLikeCommand.ExecuteAsync(null);
        Assert.False(toggle.IsCompleted);

        await _vm.PlaySongAsync(_next);
        remove.SetResult();
        await toggle.WaitAsync(Timeout);

        Assert.False(Favorites(_vm).IsLiked(_song.Hash));
        Assert.Same(_next, _vm.CurrentPlayingSong);
        Assert.True(_vm.IsLiked);
        Assert.Equal([true], _session.FavoriteStates);
    }

    [AvaloniaFact]
    public async Task DisconnectBlocksSystemPlayButExplicitUserCanResume()
    {
        await _vm.PlaySongAsync(_song);
        Assert.True(_audio.Player.IsPlaying);
        await Task.Run(() => _session.Fire(SystemAudioEvent.RouteDisconnected));
        Dispatcher.UIThread.RunJobs();
        Assert.False(_vm.IsPlayingAudio);
        Assert.True(_audio.Player.IsPaused);
        Assert.Equal(PlaybackPauseReason.RouteDisconnect, _session.Reason);
        _session.Fire(SystemAudioEvent.SystemMediaPlayRequested);
        Assert.False(_vm.IsPlayingAudio);
        Assert.Equal(0, _session.SyncRequests);
        _vm.TogglePlayPauseCommand.Execute(null);
        Assert.True(_audio.Player.IsPlaying);
        Assert.Equal(PlaybackTriggerSource.User, Guard(_vm).LastStartSource);
        Assert.Equal(1, _session.SyncRequests);
    }

    [AvaloniaTheory]
    [InlineData(PlaybackPauseReason.None)]
    [InlineData(PlaybackPauseReason.User)]
    [InlineData(PlaybackPauseReason.RouteDisconnect)]
    [InlineData(PlaybackPauseReason.AudioFocusLoss)]
    public async Task OnlyUninterruptedTransientPauseResumesOnGain(PlaybackPauseReason interruption)
    {
        await _vm.PlaySongAsync(_song);
        _session.Fire(SystemAudioEvent.AudioFocusLostTransient);
        Assert.True(_audio.Player.IsPaused);
        Assert.False(_vm.IsPlayingAudio);
        Assert.Equal(PlaybackPauseReason.AudioFocusTransient, _session.ReasonAtPause);
        switch (interruption)
        {
            case PlaybackPauseReason.User:
                PausePlayback(_vm, interruption, true);
                break;
            case PlaybackPauseReason.RouteDisconnect:
                _session.Fire(SystemAudioEvent.RouteDisconnected);
                break;
            case PlaybackPauseReason.AudioFocusLoss:
                _session.Fire(SystemAudioEvent.AudioFocusLost);
                break;
        }
        if (interruption != PlaybackPauseReason.None)
            Assert.Equal(interruption, _session.Reason);
        _session.Fire(SystemAudioEvent.AudioFocusGained);
        var resumed = interruption == PlaybackPauseReason.None;
        Assert.Equal(resumed, _vm.IsPlayingAudio);
        Assert.Equal(resumed, _audio.Player.IsPlaying);
        if (resumed)
            Assert.Equal(PlaybackTriggerSource.AudioFocusResume, Guard(_vm).LastStartSource);
    }

    [AvaloniaFact]
    public async Task DeniedFocusNeverStartsLoadedSongOrRemovesIt()
    {
        var focus = _session.DelayFocus();
        var play = _vm.PlaySongAsync(_song);
        Assert.Single(_audio.Loads);
        Assert.False(_audio.Player.IsPlaying);
        Assert.False(play.IsCompleted);
        focus.SetResult(false);
        await play.WaitAsync(Timeout);
        Dispatcher.UIThread.RunJobs();
        Assert.False(_audio.Player.IsPlaying);
        Assert.False(_vm.IsPlayingAudio);
        Assert.Equal(PlaybackPauseReason.AudioFocusLoss, _session.Reason);
        Assert.Equal([_song, _next], _vm.PlaybackQueue);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackgroundResumeWaitsForFocusAndHonorsDisconnect(bool disconnect)
    {
        await _vm.PlaySongAsync(_song);
        _vm.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PlaybackPauseReason.User, _session.ReasonAtPause);
        _session.SyncAllowed = false;
        var focus = _session.DelayFocus();
        _session.Fire(SystemAudioEvent.SystemMediaPlayRequested);
        Assert.False(_audio.Player.IsPlaying);
        Assert.Equal(2, _session.Preparations);
        if (disconnect)
            _session.Fire(SystemAudioEvent.RouteDisconnected);
        focus.SetResult(true);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(!disconnect, _vm.IsPlayingAudio);
        Assert.Equal(!disconnect, _audio.Player.IsPlaying);
        if (!disconnect)
            Assert.Equal(PlaybackTriggerSource.SystemMediaControl, Guard(_vm).LastStartSource);
    }

    [AvaloniaFact]
    public async Task DisconnectDuringUserPlayInvalidatesLateFocusGrant()
    {
        var focus = _session.DelayFocus();
        var play = _vm.PlaySongAsync(_song);
        _session.Fire(SystemAudioEvent.RouteDisconnected);
        focus.SetResult(true);
        await play.WaitAsync(Timeout);
        Assert.False(_vm.IsPlayingAudio);
        Assert.False(_audio.Player.IsPlaying);
        Assert.Equal(PlaybackPauseReason.RouteDisconnect, _session.Reason);
        Assert.Equal([_song, _next], _vm.PlaybackQueue);
    }

    [AvaloniaFact]
    public async Task FastSkipCancelsResolverBeforeWaitingForPlaybackLock()
    {
        var slow = _resolver.DelayNext();
        var first = _vm.PlaySongAsync(_song);
        var token = Assert.Single(_resolver.Requests).Token;
        var second = _vm.PlaySongAsync(_next);
        Assert.True(token.IsCancellationRequested);
        await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.False(slow.Task.IsCompleted);
        Assert.Same(_next, _vm.CurrentPlayingSong);
        Assert.Single(_audio.Loads);
        Assert.True(_vm.IsPlayingAudio);
    }

    [AvaloniaFact]
    public async Task SkipSupersedesPendingQualitySwitchAndCancelsOldLyrics()
    {
        await _vm.PlaySongAsync(_song);
        var lyrics = LyricsCancellation(_vm)!.Token;
        var slow = _resolver.DelayNext();
        var quality = _vm.SwitchQualityAsync(AudioQuality.Lossless);
        var token = _resolver.Requests[^1].Token;
        var next = _vm.PlaySongAsync(_next);
        Assert.True(token.IsCancellationRequested);
        slow.SetResult(Remote("https://example.invalid/stale.wav"));
        Assert.False(await quality.WaitAsync(Timeout));
        await next.WaitAsync(Timeout);
        Assert.True(lyrics.IsCancellationRequested);
        Assert.False(_vm.IsSwitchingQuality);
        Assert.Equal(AudioQuality.High, _vm.MusicQuality);
        Assert.Equal([OriginalUrl, OriginalUrl], _audio.Loads);
        Assert.Same(_next, _vm.CurrentPlayingSong);
        Assert.True(_audio.Player.IsPlaying);
    }

    [AvaloniaFact]
    public async Task QualitySwitchMustReacquireFocusBeforeRestarting()
    {
        await _vm.PlaySongAsync(_song);
        var focus = _session.DelayFocus();
        var change = _vm.SwitchQualityAsync(AudioQuality.Lossless);
        await WaitUntilAsync(() => _session.Preparations == 2);
        Assert.False(_audio.Player.IsPlaying);
        focus.SetResult(false);
        Assert.False(await change.WaitAsync(Timeout));
        Assert.False(_vm.IsPlayingAudio);
        Assert.Equal(PlaybackPauseReason.AudioFocusLoss, _session.ReasonAtPause);
        Assert.Equal([_song, _next], _vm.PlaybackQueue);
    }

    [AvaloniaFact]
    public async Task DisposeCancelsResolutionAndUnregistersEvents()
    {
        _resolver.DelayNext();
        var play = _vm.PlaySongAsync(_song);
        var token = Assert.Single(_resolver.Requests).Token;
        var callback = Assert.IsType<Action<SystemAudioEvent>>(_session.Handler);
        _vm.Dispose();
        Assert.Null(_session.Handler);
        callback(SystemAudioEvent.RouteDisconnected);
        Assert.True(token.IsCancellationRequested);
        await play.WaitAsync(Timeout);
        Assert.Empty(_audio.Loads);
        Assert.Equal(PlaybackPauseReason.None, _session.Reason);
    }

    [AvaloniaTheory]
    [InlineData(false, HttpStatusCode.Forbidden, "same")]
    [InlineData(true, HttpStatusCode.Gone, "resolve")]
    [InlineData(true, HttpStatusCode.OK, "load")]
    [InlineData(true, HttpStatusCode.Forbidden, "none")]
    public async Task FailedStreamRecoversAtSavedPositionWithoutAdvancing(bool ended, HttpStatusCode status, string failure)
    {
        await StartFailedStream(status);
        _resolver.Resolve = quality => quality == AudioQuality.High ? failure switch
        {
            "same" => Remote(OriginalUrl),
            "resolve" => Unavailable(),
            "load" => Remote(Coordinator.BadUrl),
            _ => Remote(RenewedUrl)
        } : Remote(RenewedUrl);

        if (ended)
        {
            OnPlaybackEnded(_vm);
            Dispatcher.UIThread.RunJobs();
        }
        else
            OnPlaybackTimerTick(_vm, null, EventArgs.Empty);

        Assert.Equal(failure == "none" ? [AudioQuality.High] : new[] { AudioQuality.High, AudioQuality.Standard },
            _resolver.Requests.Skip(1).Select(r => r.Quality));
        Assert.All(_resolver.Requests, request => Assert.Equal(_song.Hash, request.Track.Hash));
        Assert.Equal(RenewedUrl, _audio.Loads[^1]);
        Assert.Equal(failure == "load" ? 3 : 2, _audio.Loads.Count);
        Assert.True(_vm.IsPlayingAudio);
        Assert.True(_audio.Player.IsPlaying);
        Assert.False(_vm.IsBuffering);
        Assert.InRange(_vm.CurrentPositionSeconds, 6.99, 7.25);
        Assert.InRange(_audio.Player.GetPosition().TotalSeconds, 6.95, 7.5);
        Assert.Equal(2, _session.Preparations);
        Assert.Equal(1, _vm.RemoteRecovery.Attempts);
        Assert.Equal(AudioQuality.High, _vm.MusicQuality);
        Assert.Equal(AudioQuality.High, SettingsManager.Settings.MusicQuality);
        Assert.Equal([_song, _next], _vm.PlaybackQueue);
    }

    [AvaloniaFact]
    public async Task PrematureEndDuringQualityResolutionRecoversCurrentSong()
    {
        await StartFailedStream(HttpStatusCode.Gone);
        _resolver.DelayNext();
        var quality = _vm.SwitchQualityAsync(AudioQuality.Lossless);
        var token = _resolver.Requests[^1].Token;
        _resolver.Resolve = _ => Remote(RenewedUrl);
        OnPlaybackEnded(_vm);
        Dispatcher.UIThread.RunJobs();
        Assert.False(await quality.WaitAsync(Timeout));
        var gate = PlayLock(_vm);
        Assert.True(await gate.WaitAsync(Timeout));
        gate.Release();
        Assert.True(token.IsCancellationRequested);
        Assert.Same(_song, _vm.CurrentPlayingSong);
        Assert.Equal([OriginalUrl, RenewedUrl], _audio.Loads);
        Assert.True(_audio.Player.IsPlaying);
        Assert.Equal(AudioQuality.High, _vm.MusicQuality);
    }

    [AvaloniaFact]
    public async Task BackgroundWatchdogEscalatesRemoteFailureWithoutDeviceRestart()
    {
        await StartFailedStream(HttpStatusCode.OK);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _resolver.Resolve = _ => Remote(RenewedUrl);
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(_vm.IsBuffering) && !_vm.IsBuffering)
                resumed.TrySetResult();
        };
        TriggerBackgroundPlaybackRecovery(_vm, "test");
        await resumed.Task.WaitAsync(Timeout);
        Assert.Equal([OriginalUrl, RenewedUrl], _audio.Loads);
        Assert.True(_vm.IsPlayingAudio);
        Assert.Same(_song, _vm.CurrentPlayingSong);
    }

    [AvaloniaFact]
    public async Task FailedRecoveryStopsAndKeepsTheQueue()
    {
        await StartFailedStream(HttpStatusCode.Forbidden);
        _resolver.Resolve = _ => Unavailable();
        OnPlaybackEnded(_vm);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, _resolver.Requests.Count);
        AssertStoppedWithQueue();
    }

    [AvaloniaFact]
    public async Task RepeatedFailuresWithoutProgressStopAfterTwoRecoveries()
    {
        await _vm.PlaySongAsync(_song);
        var version = PlayVersion(_vm);
        for (var i = 0; i < 3; i++)
            await TryRecoverRemoteSourceAsync(_vm, _song, version, 7);
        Assert.Equal(3, _audio.Loads.Count);
        AssertStoppedWithQueue();
    }

    [AvaloniaFact]
    public async Task ConcurrentRecoveryCoalescesAndCannotRestartAfterPause()
    {
        await _vm.PlaySongAsync(_song);
        var slow = _resolver.DelayNext();
        var version = PlayVersion(_vm);
        var recovery = TryRecoverRemoteSourceAsync(_vm, _song, version, 7);
        await TryRecoverRemoteSourceAsync(_vm, _song, version, 7).WaitAsync(Timeout);
        Assert.Equal(2, _resolver.Requests.Count);
        _vm.TogglePlayPauseCommand.Execute(null);
        slow.SetResult(Remote(RenewedUrl));
        await recovery.WaitAsync(Timeout);
        Assert.Single(_audio.Loads);
        Assert.False(_vm.IsPlayingAudio);
        Assert.False(_vm.IsBuffering);
        Assert.Equal(PlaybackPauseReason.User, _session.Reason);
    }

    private void AssertStoppedWithQueue()
    {
        Assert.False(_vm.IsPlayingAudio);
        Assert.False(_audio.Player.IsPlaying);
        Assert.False(_vm.IsBuffering);
        Assert.Equal(PlaybackPauseReason.SystemStop, _session.ReasonAtPause);
        Assert.Same(_song, _vm.CurrentPlayingSong);
        Assert.Equal([_song, _next], _vm.PlaybackQueue);
    }

    [AvaloniaFact]
    public async Task SwitchAudioOutputBackend_WhilePaused_ResumesFromSavedPositionWithoutRestarting()
    {
        await _vm.PlaySongAsync(_song);
        _audio.Player.SetPosition(TimeSpan.FromSeconds(8));
        PausePlayback(_vm, PlaybackPauseReason.User, cancelPendingChange: false);
        var loadsBeforeSwitch = _audio.Loads.Count;

        var error = await _vm.SwitchAudioOutputBackendAsync(
            () => AudioOutputBackendSwitchResult.Succeeded,
            () => null);

        Assert.Null(error);
        Assert.Equal(loadsBeforeSwitch + 1, _audio.Loads.Count);
        Assert.False(_vm.IsPlayingAudio);
        Assert.True(_audio.Player.IsStopped);
        Assert.InRange(_vm.CurrentPositionSeconds, 7.5, 8.5);

        ((IPlaybackCommands)_vm).TogglePlayPause();

        Assert.Equal(loadsBeforeSwitch + 1, _audio.Loads.Count);
        Assert.True(_vm.IsPlayingAudio);
        Assert.True(_audio.Player.IsPlaying);
        Assert.InRange(_audio.Player.GetPosition().TotalSeconds, 7.5, 9.5);
    }

    [AvaloniaFact]
    public async Task SwitchAudioOutputBackend_WhilePlaying_ReloadsAtCurrentPositionAndResumes()
    {
        await _vm.PlaySongAsync(_song);
        _audio.Player.SetPosition(TimeSpan.FromSeconds(6));
        var loadsBeforeSwitch = _audio.Loads.Count;

        var error = await _vm.SwitchAudioOutputBackendAsync(
            () => AudioOutputBackendSwitchResult.Succeeded,
            () => null);

        Assert.Null(error);
        Assert.Equal(loadsBeforeSwitch + 1, _audio.Loads.Count);
        Assert.True(_vm.IsPlayingAudio);
        Assert.True(_audio.Player.IsPlaying);
        Assert.InRange(_audio.Player.GetPosition().TotalSeconds, 5.5, 7.5);
    }

    [AvaloniaFact]
    public async Task SwitchAudioOutputBackend_WhenReloadFails_RollsBackAndKeepsPlaying()
    {
        await _vm.PlaySongAsync(_song);
        _audio.Player.SetPosition(TimeSpan.FromSeconds(5));
        var rolledBack = false;
        _audio.FailNextLoad = true;

        var error = await _vm.SwitchAudioOutputBackendAsync(
            () => AudioOutputBackendSwitchResult.Succeeded,
            () =>
            {
                rolledBack = true;
                return null;
            });

        Assert.NotNull(error);
        Assert.True(rolledBack);
        Assert.True(_vm.IsPlayingAudio);
        Assert.True(_audio.Player.IsPlaying);
    }

    private async Task StartFailedStream(HttpStatusCode status)
    {
        // A short response forces the real progressive stream to reconnect via Range.
        using var handler = new ShortResponse(status);
        using var client = new HttpClient(handler);
        using var source = await RemoteAudioCache.OpenPlaybackSourceAsync(OriginalUrl, client).WaitAsync(Timeout);
        var completion = RemoteAudioCache.ResolveCompletedFileAsync(OriginalUrl, client);
        handler.Resume.SetResult();
        Assert.Null(await completion.WaitAsync(Timeout));
        _audio.FirstStream = source;
        await _vm.PlaySongAsync(_song);
        Assert.True(_audio.Player.IsActiveRemoteSourceFailed);
        Assert.Equal(status != HttpStatusCode.OK, _audio.Player.IsActiveRemoteUrlExpired);
        SetCurrentPositionSilently(_vm, 7);
    }

    public void Dispose()
    {
        _app.Shutdown();
        MobileApp.ConfigurePlatform(new MobileTestApp.TestPlatform());
        RemoteAudioCache.Evict(OriginalUrl);
        if (Bass.GetDeviceInfo(0, out var info) && info.IsInitialized)
        {
            Bass.CurrentDevice = 0;
            Bass.Free();
        }
    }

    private static PlaybackSourceResult Remote(string url) => PlaybackSourceResult.Remote(url, PlaybackSourceOrigin.KugouCatalog);
    private static PlaybackSourceResult Unavailable() =>
        PlaybackSourceResult.Failed(PlaybackSourceFailureReason.Unavailable, PlaybackSourceOrigin.KugouCatalog);

    private FavoriteTransport UseFavorites(params SongItem[] songs)
    {
        var transport = new FavoriteTransport(songs);
        var session = new KgSessionManager(new CookieContainer());
        session.Session.UserId = "1";
        session.Session.Token = "token";
        var user = new UserClient(transport, session);
        var playlist = new PlaylistClient(transport, session);
        Favorites(_vm) = new FavoritePlaylistService(user, playlist, session, null!, null!, null!, null!,
            NullLogger<FavoritePlaylistService>.Instance);
        return transport;
    }

    private sealed class FavoriteTransport(SongItem[] songs) : IKgTransport
    {
        private TaskCompletionSource? _remove;
        public TaskCompletionSource DelayRemove() => _remove = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<JsonElement> SendAsync(KgRequest request)
        {
            switch (request.Path)
            {
                case "/v7/get_all_list":
                    return JsonSerializer.SerializeToElement(new
                    {
                        status = 1,
                        data = new { info = new[] { new { listid = 2, name = "我喜欢", list_create_gid = "gid" } } }
                    });
                case "/pubsongs/v2/get_other_list_file_nofilt":
                    var items = songs.Select((song, i) => new { name = song.Name, hash = song.Hash, fileid = i + 1 });
                    return JsonSerializer.SerializeToElement(new { status = 1, data = new { count = songs.Length, songs = items } });
                case "/v4/delete_songs":
                    if (_remove != null)
                        await _remove.Task;
                    break;
                case "/cloudlist.service/v6/add_song":
                    break;
                default:
                    throw new InvalidOperationException(request.Path);
            }
            return JsonSerializer.SerializeToElement(new { status = 1 });
        }
    }

    private sealed class Platform(Session session) : DefaultMobilePlatformServices
    {
        public override string DataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        public override bool IsHeadlessTest => true;
        public override bool IsAudioEnabled => true;
        public override ISystemMediaSessionService CreateSystemMediaSessionService() => session;
    }

    private sealed class Session : ISystemMediaSessionService
    {
        private TaskCompletionSource<bool>? _focus;
        public bool IsSupported => true;
        public bool SyncAllowed { get; set; } = true;
        public int SyncRequests { get; private set; }
        public int Preparations { get; private set; }
        public PlaybackPauseReason Reason { get; private set; }
        public PlaybackPauseReason ReasonAtPause { get; private set; }
        public List<bool> FavoriteStates { get; } = [];
        public void UpdateFavoriteState(bool isLiked)
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            FavoriteStates.Add(isLiked);
        }
        public Action<SystemAudioEvent>? Handler { get; private set; }
        public void Fire(SystemAudioEvent value) => Handler!(value);
        public void SetAudioEventHandler(Action<SystemAudioEvent>? handler) => Handler = handler;
        public void SetPauseReason(PlaybackPauseReason reason) => Reason = reason;
        public void UpdatePlaybackState(bool isPlaying)
        {
            if (!isPlaying) ReasonAtPause = Reason;
        }
        public TaskCompletionSource<bool> DelayFocus() => _focus = new();
        public Task<bool> PrepareForPlaybackAsync(CancellationToken cancellationToken)
        {
            Preparations++;
            return _focus?.Task ?? Task.FromResult(true);
        }
        public bool TryPrepareForPlaybackSync()
        {
            SyncRequests++;
            return SyncAllowed;
        }
        public void Initialize(object? host, PlayerViewModel player) { }
        public Task UpdateSongAsync(SongItem? song) => Task.CompletedTask;
        public void UpdateTimeline(double position, double duration) { }
        public void Shutdown() { }
        public void Dispose() { }
    }

    private sealed class Resolver : ITrackSourceRecoveryService
    {
        private TaskCompletionSource<PlaybackSourceResult>? _slow;
        public Func<string, PlaybackSourceResult> Resolve { get; set; } = _ => Remote(OriginalUrl);
        public Func<Track, PlaybackSourceResult>? ResolveForTrack { get; set; }
        public List<(Track Track, string Quality, CancellationToken Token)> Requests { get; } = [];
        public TaskCompletionSource<PlaybackSourceResult> DelayNext() =>
            _slow = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PlaybackSourceResult> ResolveWithRecoveryAsync(Track track, string quality, CancellationToken token)
        {
            Requests.Add((track, quality, token));
            return Interlocked.Exchange(ref _slow, null)?.Task
                   ?? Task.FromResult(ResolveForTrack?.Invoke(track) ?? Resolve(quality));
        }
    }

    private sealed class Coordinator(DualTrackAudioPlayer player) : IPlaybackCoordinator
    {
        public const string BadUrl = "https://example.invalid/bad.wav";
        public DualTrackAudioPlayer Player => player;
        public List<string> Loads { get; } = [];
        public List<string> Prepared { get; } = [];
        public RemoteAudioPlaybackSource? FirstStream { get; set; }
        public bool FailNextLoad { get; set; }

        public Task<bool> LoadAsync(string source, string songName, float normalizationGain, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Loads.Add(source);
            if (FailNextLoad)
            {
                FailNextLoad = false;
                return Task.FromResult(false);
            }
            if (source == BadUrl) return Task.FromResult(false);
            if (Loads.Count == 1 && FirstStream != null)
                return Task.FromResult(Player.Load(FirstStream));
            var stream = new MemoryStream(Wave, writable: false);
            return Task.FromResult(Player.Load(stream, stream.Length, source, useUnbuffered: true));
        }

        public Task<bool> PrepareNextAsync(string source, string songName, float normalizationGain, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Prepared.Add(songName);
            var stream = new MemoryStream(Wave, writable: false);
            return Task.FromResult(Player.PrepareNext(stream, stream.Length, source, useUnbuffered: true));
        }
        public void InvalidatePendingLoads() { }
        public void Dispose() { }
    }

    private sealed class ShortResponse(HttpStatusCode status) : HttpMessageHandler
    {
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Headers.Range != null)
            {
                await Resume.Task.WaitAsync(token);
                return new HttpResponseMessage(status);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Wave) { Headers = { ContentLength = Wave.Length + 1 } }
            };
        }
    }

    private static byte[] CreateLoudWave(int durationSeconds, float amplitude)
    {
        const int sampleRate = 22050;
        const short channels = 2;
        var frames = sampleRate * durationSeconds;
        var bytes = frames * channels * sizeof(short);
        using var stream = new MemoryStream(44 + bytes);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * sizeof(short));
        writer.Write((short)(channels * sizeof(short)));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        for (var i = 0; i < frames; i++)
        {
            var sample = (short)(short.MaxValue * amplitude * Math.Sin(2 * Math.PI * 440.0 * i / sampleRate));
            writer.Write(sample);
            writer.Write(sample);
        }

        return stream.ToArray();
    }

    private sealed class GatedWaveStream(
        byte[] data,
        TaskCompletionSource enteredAnalysis,
        ManualResetEventSlim allowAnalysis) : MemoryStream(data, writable: false)
    {
        private int _gated;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= 4096 && Interlocked.Exchange(ref _gated, 1) == 0)
            {
                enteredAnalysis.TrySetResult();
                allowAnalysis.Wait(TimeSpan.FromSeconds(10));
            }

            return base.Read(buffer, offset, count);
        }
    }

    private static readonly byte[] Wave = CreateSilentWave();

    private static byte[] CreateSilentWave()
    {
        const int bytes = 8000 * 2 * 20;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(16000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        stream.SetLength(44 + bytes);
        return stream.ToArray();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_queueManager")]
    private static extern ref PlaybackQueueManager QueueManager(PlayerViewModel vm);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_coordinator")]
    private static extern ref IPlaybackCoordinator Playback(PlaybackEngine engine);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_favoriteService")]
    private static extern ref FavoritePlaylistService Favorites(PlayerViewModel vm);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sourceRecovery")]
    private static extern ref ITrackSourceRecoveryService Source(PlaybackEngine engine);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lyricsLoadCancellation")]
    private static extern ref CancellationTokenSource? LyricsCancellation(PlayerViewModel vm);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playLock")]
    private static extern ref SemaphoreSlim PlayLock(PlaybackEngine engine);
    private static PlaybackGuard Guard(PlayerViewModel vm) => vm.Guard;
    private static SemaphoreSlim PlayLock(PlayerViewModel vm) => PlayLock(vm.Engine);
    private static int PlayVersion(PlayerViewModel vm) => vm.Engine.PlayRequestVersion;
    private static void PausePlayback(PlayerViewModel vm, PlaybackPauseReason reason, bool cancelPendingChange) =>
        vm.Engine.Pause(reason, cancelPendingChange);
    private static void OnPlaybackEnded(PlayerViewModel vm) => vm.Engine.HandlePlaybackEnded();
    private static Task EnsurePreparedNextTrackAsync(PlayerViewModel vm, int version, CancellationToken token) =>
        vm.Engine.EnsurePreparedNextAsync(version, token);
    private static void TryStartAutoCrossfade(PlayerViewModel vm, double remainingSec, double positionSec) =>
        vm.Engine.TryStartAutoCrossfade(remainingSec, positionSec);
    private static void TriggerBackgroundPlaybackRecovery(PlayerViewModel vm, string reason) =>
        vm.Engine.TriggerBackgroundRecovery(reason);
    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void OnPlaybackTimerTick(PlayerViewModel vm, object? sender, EventArgs args);
    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void SetCurrentPositionSilently(PlayerViewModel vm, double seconds);
    private static Task TryRecoverRemoteSourceAsync(PlayerViewModel vm, SongItem song, int version, double seconds) =>
        vm.Engine.TryRecoverRemoteSourceAsync(vm.Engine.CurrentEntry ?? PlaybackQueueEntry.Create(song.ToTrack()), version, seconds);
}
