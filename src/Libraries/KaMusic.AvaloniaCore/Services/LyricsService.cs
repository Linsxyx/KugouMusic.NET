using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using AvaloniaLyrics;
using KaMusic.Core.Lyrics;
using KuGou.Net.Clients;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     Avalonia 歌词展示适配层：委托 <see cref="LyricRepository" /> 与 <see cref="LyricClock" /> 执行加载、缓存与时间查找，
///     自身仅维护 UI 绑定集合（<see cref="LyricLines" /> / <see cref="RenderLyricLines" />）与切歌代次防抖。
/// </summary>
public class LyricsService
{
    private readonly LyricRepository _repository;
    private readonly LyricSelectionStore _selectionStore;
    private readonly ILogger<LyricsService> _logger;
    private readonly Lock _loadLock = new();
    private long _loadGeneration;
    private LyricLineViewModel? _currentActiveLine;

    public LyricsService(LyricClient lyricClient, ILogger<LyricsService> logger)
        : this(new LyricRepository(lyricClient, LyricParseCache.Default), LyricSelectionStore.Default, logger)
    {
    }

    private LyricsService(
        LyricRepository repository,
        LyricSelectionStore selectionStore,
        ILogger<LyricsService> logger)
    {
        _repository = repository;
        _selectionStore = selectionStore;
        _logger = logger;
    }

    public static LyricsService CreateWithRepository(
        LyricRepository repository,
        ILogger<LyricsService> logger,
        LyricSelectionStore? selectionStore = null) =>
        new(repository, selectionStore ?? LyricSelectionStore.Default, logger);

    public AvaloniaList<LyricLineViewModel> LyricLines { get; } = new();
    public AvaloniaList<LyricLine> RenderLyricLines { get; } = new();
    public int CurrentLyricIndex { get; private set; } = -1;

    public void Clear() => BeginLoad();

    private long BeginLoad()
    {
        lock (_loadLock)
        {
            var generation = ++_loadGeneration;
            ClearLines(generation);
            return generation;
        }
    }

    private void ClearLines(long generation)
    {
        _currentActiveLine = null;
        CurrentLyricIndex = -1;
        LyricLines.Clear();
        if (generation == _loadGeneration)
            RenderLyricLines.Clear();
    }

    public LyricLineViewModel? SyncLyrics(double currentMs)
    {
        var resultIndex = LyricClock.FindActiveLineIndex(LyricLines, currentMs, static line => line.StartTime);
        if (resultIndex < 0)
        {
            CurrentLyricIndex = -1;
            return null;
        }

        var activeLine = LyricLines[resultIndex];
        CurrentLyricIndex = resultIndex;

        if (_currentActiveLine != activeLine)
        {
            if (_currentActiveLine != null) _currentActiveLine.IsActive = false;
            activeLine.IsActive = true;
            _currentActiveLine = activeLine;
        }

        return activeLine;
    }

    public LyricLineViewModel? GetLineAt(int index)
    {
        return index >= 0 && index < LyricLines.Count ? LyricLines[index] : null;
    }

    public Task LoadOnlineLyricsAsync(string hash, string name, CancellationToken cancellationToken = default) =>
        LoadDocumentAsync(
            token => _repository.LoadOnlineAsync(hash, name, token),
            "获取在线歌词失败",
            cancellationToken);

    public Task<bool> LoadOnlineCandidateAsync(
        OnlineLyricCandidate candidate,
        CancellationToken cancellationToken = default) =>
        LoadDocumentAsync(
            token => _repository.LoadOnlineCandidateAsync(candidate, token),
            "按候选加载在线歌词失败",
            cancellationToken);

    /// <summary>
    ///     仅加载并解析指定候选歌词用于预览或校验，不影响当前播放歌词集合。
    /// </summary>
    public Task<ParsedLyricDocument> PreviewOnlineCandidateAsync(
        OnlineLyricCandidate candidate,
        CancellationToken cancellationToken = default) =>
        _repository.LoadOnlineCandidateAsync(candidate, cancellationToken);

    public Task<IReadOnlyList<OnlineLyricCandidate>> SearchOnlineCandidatesAsync(
        string? hash,
        string? songName,
        string? singerName = null,
        CancellationToken cancellationToken = default) =>
        _repository.SearchOnlineCandidatesAsync(hash, songName, singerName, cancellationToken);

    public OnlineLyricCandidate? GetSavedSelection(SongItem song) =>
        _selectionStore.Load(song.ToTrack().IdentityKey);

    public Task<OnlineLyricCandidate?> GetSavedSelectionAsync(
        SongItem song,
        CancellationToken cancellationToken = default)
    {
        var key = song.ToTrack().IdentityKey;
        return Task.Run(() => _selectionStore.Load(key), cancellationToken);
    }

    public void SaveSelection(SongItem song, OnlineLyricCandidate candidate) =>
        _selectionStore.Save(song.ToTrack().IdentityKey, candidate);

    public Task SaveSelectionAsync(SongItem song, OnlineLyricCandidate candidate)
    {
        var key = song.ToTrack().IdentityKey;
        return Task.Run(() => _selectionStore.Save(key, candidate));
    }

    public void ClearSelection(SongItem song) =>
        _selectionStore.Remove(song.ToTrack().IdentityKey);

    public Task ClearSelectionAsync(SongItem song)
    {
        var key = song.ToTrack().IdentityKey;
        return Task.Run(() => _selectionStore.Remove(key));
    }

    public Task<DownloadedOnlineLyric?> DownloadOnlineLyricAsync(string hash, string name) =>
        _repository.DownloadOnlineAsync(hash, name);

    public static Task EmbedLyricsAsync(
        string audioFilePath,
        DownloadedOnlineLyric lyric,
        CancellationToken cancellationToken = default) =>
        LyricRepository.EmbedLyricsAsync(audioFilePath, lyric, cancellationToken);

    public Task LoadLocalLyricsAsync(string audioFilePath, CancellationToken cancellationToken = default) =>
        LoadDocumentAsync(
            token => _repository.LoadLocalAsync(audioFilePath, token),
            "加载本地歌词失败",
            cancellationToken);

    private async Task<bool> LoadDocumentAsync(
        Func<CancellationToken, Task<ParsedLyricDocument>> loader,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        var generation = BeginLoad();
        try
        {
            var document = await loader(cancellationToken);
            if (generation != Volatile.Read(ref _loadGeneration) || document.IsEmpty)
                return false;

            AddLyricLines(document.Lines, generation, cancellationToken);
            return generation == Volatile.Read(ref _loadGeneration);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{ErrorMessage}", errorMessage);
            return false;
        }
    }

    private void AddLyricLines(
        IReadOnlyList<ParsedLyricLine> parsedLines,
        long generation,
        CancellationToken cancellationToken)
    {
        var lines = parsedLines.AsValueEnumerable().Select(ToLyricLineViewModel).ToList();
        var renderLines = parsedLines.AsValueEnumerable().Select(ConvertToRenderLine).ToArray();
        lock (_loadLock)
        {
            if (generation != Volatile.Read(ref _loadGeneration) || cancellationToken.IsCancellationRequested)
                return;

            // 集合通知可能同步触发下一次切歌。
            ClearLines(generation);
            if (generation == _loadGeneration)
                LyricLines.AddRange(lines);
            if (generation == _loadGeneration)
                RenderLyricLines.AddRange(renderLines);
        }
    }

    private static LyricLine ConvertToRenderLine(ParsedLyricLine line)
    {
        return new LyricLine
        {
            Text = line.Content,
            Translation = string.IsNullOrWhiteSpace(line.Translation) ? null : line.Translation,
            Romanization = string.IsNullOrWhiteSpace(line.Romanization) ? null : line.Romanization,
            Start = TimeSpan.FromMilliseconds(line.StartTime),
            Duration = TimeSpan.FromMilliseconds(line.Duration),
            Words = line.Words.AsValueEnumerable().Select(ConvertToRenderWord).ToArray(),
            TranslationWords = line.TranslationWords.AsValueEnumerable().Select(ConvertToRenderWord).ToArray()
        };
    }

    private static LyricWord ConvertToRenderWord(ParsedLyricWord word)
    {
        return new LyricWord
        {
            Text = word.Text,
            Start = TimeSpan.FromMilliseconds(word.StartTime),
            Duration = TimeSpan.FromMilliseconds(word.Duration)
        };
    }

    private static LyricLineViewModel ToLyricLineViewModel(ParsedLyricLine line)
    {
        var viewModel = new LyricLineViewModel
        {
            Content = line.Content,
            Translation = line.Translation,
            Romanization = line.Romanization,
            StartTime = line.StartTime,
            Duration = line.Duration,
            HasWordLevelTranslation = line.HasWordLevelTranslation,
            IsKrcWordLevel = line.IsKrcWordLevel,
            IsActive = false
        };

        foreach (var word in line.Words)
            viewModel.Words.Add(ToLyricWordViewModel(word));

        foreach (var word in line.TranslationWords)
            viewModel.TranslationWords.Add(ToLyricWordViewModel(word));

        return viewModel;
    }

    private static LyricWordViewModel ToLyricWordViewModel(ParsedLyricWord word)
    {
        return new LyricWordViewModel
        {
            Text = word.Text,
            StartTime = word.StartTime,
            Duration = word.Duration
        };
    }
}
