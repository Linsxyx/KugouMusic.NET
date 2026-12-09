using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SimpleAudio;

namespace KugouAvaloniaPlayer.ViewModels;

public partial class PlayerViewModel
{
    private bool _resumeLoadedOutputTrack;

    internal async Task<string?> ChangeAsioOutputAsync(string? deviceKey)
    {
        await _playSongLock.WaitAsync();
        try
        {
            var previousDeviceKey = SimpleAudioPlayer.ActiveAsioDeviceKey;
            if (previousDeviceKey == deviceKey)
                return null;

            var setupError = await Task.Run(() =>
                SimpleAudioPlayer.SetAsioOutputDevice(deviceKey, out var error) ? null : error ?? "无法切换 ASIO 输出。");
            if (setupError != null)
                return setupError;

            var source = _player.ActiveSource;
            if (source == null)
                return null;

            var normalizationGain = _player.ActiveNormalizationGain;
            var wasLive = _player.IsActiveLiveStream;
            var cancellationToken = _loadCancellation?.Token ?? CancellationToken.None;
            var songName = CurrentPlayingSong?.Name ?? source;
            var timeout = GetAudioLoadTimeout(File.Exists(source));

            _playbackTimer.Stop();
            ResetTransitionPipeline(true);
            ClearPendingSeeks();
            _player.Pause();
            var position = _player.GetPosition();
            _historyService.ResetListeningPosition();

            var switched = false;
            string? switchError;
            try
            {
                switched = await _playbackCoordinator.LoadAsync(source, songName, normalizationGain, timeout, cancellationToken);
                if (switched && RestoreOutputPlayback(position, wasLive))
                    return null;

                switchError = _player.LastErrorDetail ?? "切换输出时无法重新载入当前音轨。";
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "切换 ASIO 输出失败");
                switchError = "切换输出时无法重新载入当前音轨。";
            }

            if (!SimpleAudioPlayer.SetAsioOutputDevice(previousDeviceKey, out var restoreError))
            {
                SimpleAudioPlayer.SetAsioOutputDevice(null, out _);
                switchError = $"{switchError} {restoreError} 已切回系统输出。";
            }

            if (switched)
            {
                try
                {
                    if (!await _playbackCoordinator.LoadAsync(source, songName, normalizationGain, timeout, cancellationToken) ||
                        !RestoreOutputPlayback(position, wasLive))
                    {
                        IsPlayingAudio = false;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "恢复音频输出失败");
                    IsPlayingAudio = false;
                }
            }
            else if (IsPlayingAudio && _player.ActiveSource != null)
            {
                IsPlayingAudio = _player.Play();
                if (IsPlayingAudio)
                    _playbackTimer.Start();
            }
            else if (_player.ActiveSource == null)
            {
                IsPlayingAudio = false;
            }

            return switchError;
        }
        finally
        {
            _playSongLock.Release();
        }
    }

    private bool RestoreOutputPlayback(TimeSpan position, bool wasLive)
    {
        if (!wasLive)
        {
            _player.SetPosition(position);
            SetCurrentPositionSilently(_player.GetPosition().TotalSeconds);
            ResetTailTelemetry();
        }

        _resumeLoadedOutputTrack = !IsPlayingAudio;
        if (_resumeLoadedOutputTrack)
            return true;

        if (!_player.Play())
            return false;

        ResetPlaybackWatchdog();
        _playbackTimer.Start();
        return true;
    }
}
