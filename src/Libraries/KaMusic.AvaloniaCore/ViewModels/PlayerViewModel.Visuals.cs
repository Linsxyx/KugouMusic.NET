using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private CancellationTokenSource? _lyricsLoadCancellation;
    private bool _onlineLyricsEnabled = true;
    private bool _onlineLyricsPending;

    public void SetOnlineLyricsEnabled(bool enabled)
    {
        if (_onlineLyricsEnabled == enabled)
            return;

        _onlineLyricsEnabled = enabled;
        if (!_onlineLyricsPending || CurrentPlayingSong is not { } song)
            return;

        if (enabled)
            StartLyricsLoad(song, song.IsLocalFile);
        else
        {
            CancelAndDisposeLyricsLoadCancellation();
            CompleteNowPlayingLyricsTransition();
        }
    }

    private void CancelAndDisposeLyricsLoadCancellation()
    {
        using var cts = Interlocked.Exchange(ref _lyricsLoadCancellation, null);
        cts?.Cancel();
    }

    private void StartLyricsLoad(SongItem song, bool isLocal)
    {
        CancelAndDisposeLyricsLoadCancellation();
        var loadVersion = Interlocked.Increment(ref _lyricsLoadVersion);
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        Volatile.Write(ref _lyricsLoadCancellation, cts);
        if (Volatile.Read(ref _disposeState) != 0)
        {
            CancelAndDisposeLyricsLoadCancellation();
            return;
        }

        BeginNowPlayingLyricsTransition();
        _ = LoadLyricsForCurrentSongAsync(song, isLocal, loadVersion, token);
    }

    private void ClearLyricsForPendingSongSwitch()
    {
        _onlineLyricsPending = false;
        CancelAndDisposeLyricsLoadCancellation();
        Interlocked.Increment(ref _lyricsLoadVersion);
        BeginNowPlayingLyricsTransition();
        _lyricsService.Clear();
        CurrentLyricLine = null;
        CurrentLyricIndex = -1;
        NextLyricLine = null;
    }

    private async Task LoadLyricsForCurrentSongAsync(SongItem song, bool isLocal, int loadVersion, CancellationToken token)
    {
        try
        {
            _onlineLyricsPending = !string.IsNullOrWhiteSpace(song.TemporaryLyricHash) ||
                                   !isLocal || string.IsNullOrWhiteSpace(song.LocalFilePath);
            if (!_onlineLyricsEnabled && _onlineLyricsPending)
            {
                if (isLocal && !string.IsNullOrWhiteSpace(song.LocalFilePath))
                    await _lyricsService.LoadLocalLyricsAsync(song.LocalFilePath, token);
                else
                    _lyricsService.Clear();
            }
            else if (!string.IsNullOrWhiteSpace(song.TemporaryLyricHash))
                await _lyricsService.LoadOnlineLyricsAsync(song.TemporaryLyricHash, song.TemporaryLyricName, token);
            else if (isLocal && !string.IsNullOrWhiteSpace(song.LocalFilePath))
                await _lyricsService.LoadLocalLyricsAsync(song.LocalFilePath, token);
            else
                await _lyricsService.LoadOnlineLyricsAsync(song.Hash, song.Name, token);

            if (token.IsCancellationRequested || loadVersion != _lyricsLoadVersion ||
                !ReferenceEquals(CurrentPlayingSong, song))
                return;

            if (_onlineLyricsEnabled)
                _onlineLyricsPending = false;

            var tickPolicy = ResolveCurrentPlaybackTickPolicy();
            if (tickPolicy.SyncLyrics)
            {
                SyncCurrentLyricFromPosition(CurrentPlaybackPositionSeconds * 1000);
                ApplyPlaybackTimerInterval(ResolveCurrentPlaybackTickPolicy().Interval);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "歌词加载失败");
            if (token.IsCancellationRequested || loadVersion != _lyricsLoadVersion ||
                !ReferenceEquals(CurrentPlayingSong, song))
                return;

            CurrentLyricLine = null;
            CurrentLyricIndex = -1;
            NextLyricLine = null;
        }
        finally
        {
            if (!token.IsCancellationRequested && loadVersion == _lyricsLoadVersion &&
                ReferenceEquals(CurrentPlayingSong, song))
                CompleteNowPlayingLyricsTransition();
        }
    }

    public Task ReloadLyricsAsync(SongItem song)
    {
        if (CurrentPlayingSong is null || CurrentPlayingSong != song)
            return Task.CompletedTask;

        CurrentPlayingSong.TemporaryLyricHash = song.TemporaryLyricHash;
        CurrentPlayingSong.TemporaryLyricName = song.TemporaryLyricName;
        StartLyricsLoad(CurrentPlayingSong, CurrentPlayingSong.IsLocalFile);
        return Task.CompletedTask;
    }

    private void BeginDelayedVisualSwitch(SongItem song, bool isLocal)
    {
        CancelAndDisposeDelayedVisualSwitchCancellation();
        _isDelayingVisualSwitch = true;

        var cts = new CancellationTokenSource();
        _delayedVisualSwitchCancellation = cts;
        _ = CompleteDelayedVisualSwitchAsync(song, isLocal, cts);
    }

    private async Task CompleteDelayedVisualSwitchAsync(SongItem song, bool isLocal, CancellationTokenSource cts)
    {
        try
        {
            var cancellationToken = cts.Token;
            await Task.Delay(SeamlessVisualSwitchDelay, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !ReferenceEquals(CurrentPlayingSong, song))
                return;

            if (Application.Current is not null)
                await Dispatcher.UIThread.Resume();
            if (cancellationToken.IsCancellationRequested || !ReferenceEquals(CurrentPlayingSong, song))
                return;

            DisplayedPlayingSong = song;

            _isDelayingVisualSwitch = false;
            StartLyricsLoad(song, isLocal);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_delayedVisualSwitchCancellation, cts))
            {
                _delayedVisualSwitchCancellation.Dispose();
                _delayedVisualSwitchCancellation = null;
            }
        }
    }

    private void BeginNowPlayingSongTransition()
    {
        if (IsBackgroundSuspended || Application.Current is null)
        {
            NowPlayingArtworkOpacity = 1;
            NowPlayingArtworkTranslateY = 0;
            return;
        }

        NowPlayingArtworkOpacity = 0.55;
        NowPlayingArtworkTranslateY = 16;
        Dispatcher.UIThread.Post(() =>
        {
            NowPlayingArtworkOpacity = 1;
            NowPlayingArtworkTranslateY = 0;
        }, DispatcherPriority.Render);
    }

    private void BeginNowPlayingLyricsTransition()
    {
        if (IsBackgroundSuspended || Application.Current is null)
        {
            NowPlayingLyricsOpacity = 1;
            NowPlayingLyricsTranslateY = 0;
            return;
        }

        NowPlayingLyricsOpacity = 0;
        NowPlayingLyricsTranslateY = 28;
    }

    private void CompleteNowPlayingLyricsTransition()
    {
        if (IsBackgroundSuspended || Application.Current is null)
        {
            NowPlayingLyricsOpacity = 1;
            NowPlayingLyricsTranslateY = 0;
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            NowPlayingLyricsOpacity = 1;
            NowPlayingLyricsTranslateY = 0;
        }, DispatcherPriority.Render);
    }
}
