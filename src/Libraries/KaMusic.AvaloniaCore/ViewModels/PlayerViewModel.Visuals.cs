using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private Task<PlaybackSourceResult> ResolvePlaybackSourceAsync(
        SongItem song,
        CancellationToken cancellationToken,
        string? quality = null)
    {
        // 部分网络请求只能在返回后检查取消，切歌不应继续占用播放锁。
        return _playbackSourceRecoveryService.ResolveWithRecoveryAsync(song, quality ?? MusicQuality, cancellationToken)
            .WaitAsync(cancellationToken);
    }

    private CancellationTokenSource? _lyricsLoadCancellation;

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
            var loadedFromSaved = false;
            var savedSelection = await _lyricsService.GetSavedSelectionAsync(song, token);
            if (savedSelection is not null)
                loadedFromSaved = await _lyricsService.LoadOnlineCandidateAsync(savedSelection, token);

            // 已保存版本若因 AccessKey 过期或内容为空而加载失败，自动回退默认匹配链路避免卡在无歌词。
            if (!loadedFromSaved && !token.IsCancellationRequested && loadVersion == _lyricsLoadVersion)
            {
                if (!string.IsNullOrWhiteSpace(song.TemporaryLyricHash))
                    await _lyricsService.LoadOnlineLyricsAsync(song.TemporaryLyricHash, song.TemporaryLyricName, token);
                else if (isLocal && !string.IsNullOrWhiteSpace(song.LocalFilePath))
                    await _lyricsService.LoadLocalLyricsAsync(song.LocalFilePath, token);
                else
                    await _lyricsService.LoadOnlineLyricsAsync(song.Hash, song.Name, token);
            }

            if (token.IsCancellationRequested || loadVersion != _lyricsLoadVersion ||
                !ReferenceEquals(CurrentPlayingSong, song))
                return;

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

    private static bool IsLocalLyricTrack(SongItem song) =>
        !string.IsNullOrWhiteSpace(song.LocalFilePath) &&
        !string.Equals(song.LocalSourceType, LocalMusicLibraryService.SourceTypeJellyfin, StringComparison.OrdinalIgnoreCase) &&
        !song.LocalFilePath.StartsWith("jellyfin://", StringComparison.OrdinalIgnoreCase);

    public Task ReloadLyricsAsync(SongItem song)
    {
        if (CurrentPlayingSong is null ||
            (!ReferenceEquals(CurrentPlayingSong, song) && !CurrentPlayingSong.ToTrack().HasSameIdentity(song.ToTrack())))
            return Task.CompletedTask;

        CurrentPlayingSong.TemporaryLyricHash = song.TemporaryLyricHash;
        CurrentPlayingSong.TemporaryLyricName = song.TemporaryLyricName;
        StartLyricsLoad(CurrentPlayingSong, IsLocalLyricTrack(CurrentPlayingSong));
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
        if (IsBackgroundSuspended)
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
        if (IsBackgroundSuspended)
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
        if (IsBackgroundSuspended)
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
