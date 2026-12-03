using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KuGou.Net.Abstractions.Models;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.Services;
using Microsoft.Extensions.Logging;
using SimpleAudio.Capture;

namespace KugouAvaloniaPlayer.ViewModels;

public sealed partial class AudioMatchDialogViewModel : ObservableObject, IDisposable
{
    private const string DefaultSongCover = "avares://KugouAvaloniaPlayer/Assets/default_song.webp";
    private const int CaptureDurationSeconds = 6;

    private readonly SystemAudioCapture _audioCapture;
    private readonly SongClient _songClient;
    private readonly IPlaybackCommands _playbackCommands;
    private readonly SearchViewModel _searchViewModel;
    private readonly Action _closeDialog;
    private readonly ILogger _logger;

    private CancellationTokenSource? _captureCts;
    private bool _disposed;

    public AudioMatchDialogViewModel(
        SystemAudioCapture audioCapture,
        SongClient songClient,
        IPlaybackCommands playbackCommands,
        SearchViewModel searchViewModel,
        Action closeDialog,
        ILogger logger)
    {
        _audioCapture = audioCapture;
        _songClient = songClient;
        _playbackCommands = playbackCommands;
        _searchViewModel = searchViewModel;
        _closeDialog = closeDialog;
        _logger = logger;
        Results.CollectionChanged += OnResultsCollectionChanged;
    }

    public AvaloniaList<SongItem> Results { get; } = [];

    /// <summary>
    /// 0 = 系统内录（Loopback / CoreAudio Tap），1 = 麦克风输入。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreferLoopback))]
    public partial int CaptureModeIndex { get; set; }

    public bool PreferLoopback => CaptureModeIndex == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyHint))]
    [NotifyCanExecuteChangedFor(nameof(StartRecognizeCommand))]
    public partial bool IsListening { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyHint))]
    [NotifyCanExecuteChangedFor(nameof(StartRecognizeCommand))]
    public partial bool IsMatching { get; set; }

    [ObservableProperty]
    public partial double CaptureProgress { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "准备开始听歌识曲...";

    [ObservableProperty]
    public partial string? DetailHint { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyHint))]
    public partial bool HasCompletedOnce { get; set; }

    public bool IsIdle => !IsListening && !IsMatching;
    public bool HasResults => Results.Count > 0;
    public bool ShowEmptyHint => HasCompletedOnce && IsIdle && Results.Count == 0;

    private void OnResultsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowEmptyHint));
    }

    partial void OnCaptureModeIndexChanged(int value)
    {
        if (!_disposed && IsIdle)
        {
            _ = StartRecognizeAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartRecognize))]
    public async Task StartRecognizeAsync()
    {
        if (_disposed)
            return;

        CancelCurrentOperation();
        var cts = new CancellationTokenSource();
        _captureCts = cts;
        var ct = cts.Token;

        Results.Clear();
        HasCompletedOnce = false;
        DetailHint = null;
        CaptureProgress = 0;
        IsListening = true;
        IsMatching = false;

        var modeLabel = PreferLoopback ? "系统音频" : "麦克风";
        StatusText = $"正在聆听{modeLabel}（{CaptureDurationSeconds} 秒）...";

        try
        {
            var captureTask = _audioCapture.CaptureAsync(
                TimeSpan.FromSeconds(CaptureDurationSeconds),
                new AudioCaptureOptions
                {
                    PreferLoopback = PreferLoopback,
                    FillSilenceWhenIdle = true
                },
                ct);

            // 更新采集进度与剩余秒数提示
            var startTime = DateTimeOffset.UtcNow;
            while (!captureTask.IsCompleted && !ct.IsCancellationRequested)
            {
                var elapsed = (DateTimeOffset.UtcNow - startTime).TotalSeconds;
                var progress = Math.Clamp(elapsed / CaptureDurationSeconds * 100.0, 0, 100);
                CaptureProgress = progress;
                var remaining = Math.Max(1, (int)Math.Ceiling(CaptureDurationSeconds - elapsed));
                StatusText = $"正在聆听{modeLabel}（剩余 {remaining} 秒）...";

                try
                {
                    await Task.Delay(100, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            var captureResult = await captureTask;
            ct.ThrowIfCancellationRequested();

            CaptureProgress = 100;
            IsListening = false;

            if (!captureResult.HasAudibleSignal)
            {
                HasCompletedOnce = true;
                StatusText = $"未检测到有效{modeLabel}";
                DetailHint = PreferLoopback
                    ? (OperatingSystem.IsMacOS()
                        ? "请确认系统正在播放音乐，且已在“系统设置 → 隐私与安全性 → 录屏与系统录音”中授予权限。"
                        : "请确认系统正在播放音乐且未被静音。")
                    : "请确认麦克风未静音并靠近音源。";
                return;
            }

            IsMatching = true;
            StatusText = "正在识别歌曲...";
            DetailHint = $"采集源：{captureResult.DeviceName}（{captureResult.SourceSampleRate} Hz → 8000 Hz PCM）";

            var response = await _songClient.GetAudioMatchAsync(captureResult.PcmData);
            ct.ThrowIfCancellationRequested();

            if (response?.Data is { Count: > 0 })
            {
                foreach (var item in response.Data)
                {
                    var song = MapToSongItem(item);
                    if (!string.IsNullOrWhiteSpace(song.Name))
                    {
                        Results.Add(song);
                    }
                }

                StatusText = Results.Count > 0
                    ? $"识别到 {Results.Count} 首候选歌曲"
                    : "未能识别到匹配的歌曲";
                if (Results.Count == 0)
                {
                    DetailHint = "建议在副歌或人声较清晰处重新尝试识别。";
                }
            }
            else
            {
                StatusText = "未能识别到匹配的歌曲";
                DetailHint = "建议在副歌或人声较清晰处重新尝试识别。";
            }

            IsMatching = false;
            HasCompletedOnce = true;
        }
        catch (OperationCanceledException)
        {
            IsListening = false;
            IsMatching = false;
            StatusText = "已取消识曲";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "听歌识曲失败");
            IsListening = false;
            IsMatching = false;
            HasCompletedOnce = true;
            StatusText = "听歌识曲失败";
            DetailHint = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_captureCts, cts))
            {
                _captureCts = null;
            }

            cts.Dispose();
        }
    }

    private bool CanStartRecognize() => !IsListening && !IsMatching;

    [RelayCommand]
    private async Task PlaySongAsync(SongItem? song)
    {
        if (song is null)
            return;

        CancelCurrentOperation();
        _closeDialog();
        await _playbackCommands.PlayAsync(song, Results);
    }

    [RelayCommand]
    private void AddToNext(SongItem? song)
    {
        if (song is null)
            return;

        _playbackCommands.AddToNext(song);
    }

    [RelayCommand]
    private void SearchSong(SongItem? song)
    {
        if (song is null)
            return;

        CancelCurrentOperation();
        _closeDialog();

        var keyword = string.IsNullOrWhiteSpace(song.Singer)
            ? song.Name
            : $"{song.Name} {song.Singer}";
        _searchViewModel.SearchKeyword = keyword;
        _searchViewModel.CurrentSearchType = Models.SearchType.Song;
        _searchViewModel.IsOpen = true;
        if (_searchViewModel.SearchCommand.CanExecute(null))
        {
            _searchViewModel.SearchCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void Close()
    {
        CancelCurrentOperation();
        _closeDialog();
    }

    private void CancelCurrentOperation()
    {
        try
        {
            _captureCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Results.CollectionChanged -= OnResultsCollectionChanged;
        CancelCurrentOperation();
    }

    private static SongItem MapToSongItem(AudioMatchItem item)
    {
        var hash = !string.IsNullOrWhiteSpace(item.Hash128)
            ? item.Hash128
            : !string.IsNullOrWhiteSpace(item.Hash320)
                ? item.Hash320
                : item.HashFlac;

        var title = string.IsNullOrWhiteSpace(item.SongNameSuffix)
            ? item.SongName
            : $"{item.SongName} {item.SongNameSuffix}".Trim();

        var rawDuration = item.TimeLength128 ?? item.TimeLength320 ?? item.TimeLengthFlac ?? 0;
        var durationSeconds = rawDuration > 10_000 ? rawDuration / 1000.0 : rawDuration;

        var singers = item.Authors
            .Where(a => !string.IsNullOrWhiteSpace(a.AuthorName))
            .Select(a => new SingerLite { Id = a.AuthorId, Name = a.AuthorName })
            .ToList();

        return new SongItem
        {
            Name = title,
            Singer = item.SingerName,
            Hash = hash,
            AudioId = item.AudioId,
            AlbumAudioId = item.MixSongId,
            AlbumId = item.AlbumId,
            AlbumName = item.Album.FirstOrDefault()?.AlbumName ?? string.Empty,
            Cover = string.IsNullOrWhiteSpace(item.UnionCover) ? DefaultSongCover : item.UnionCover,
            DurationSeconds = durationSeconds,
            Singers = singers
        };
    }
}
