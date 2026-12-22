using System;
using System.Collections.Generic;
using ZLinq;
using Avalonia.Collections;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Services;

public class PlaybackQueueManager
{
    private const int MaxQueueSize = 1000;
    private readonly Random _random;
    private int _currentIndex = -1;

    public PlaybackQueueManager()
        : this(null)
    {
    }

    internal PlaybackQueueManager(Random? random)
    {
        _random = random ?? new Random();
    }

    public AvaloniaList<SongItem> PlaybackQueue { get; } = new();
    public List<SongItem> OriginalQueue { get; } = new();

    public int CurrentIndex => _currentIndex;
    public SongItem? CurrentSong =>
        _currentIndex >= 0 && _currentIndex < PlaybackQueue.Count ? PlaybackQueue[_currentIndex] : null;

    public bool IsRepeatOneMode { get; private set; }
    public bool IsShuffleMode { get; private set; }

    /// <summary>
    ///     初始化或替换播放队列；当 contextList 为空或就是当前队列时仅更新当前槽位指针。
    /// </summary>
    public void SetupQueue(SongItem song, IList<SongItem>? contextList)
    {
        if (ReferenceEquals(contextList, PlaybackQueue))
            contextList = null;

        if (contextList is { Count: > 0 })
        {
            OriginalQueue.Clear();
            PlaybackQueue.Clear();
            _currentIndex = -1;

            var finalList = EnsureUniqueInstances(TakeWindowAround(contextList, song, MaxQueueSize));
            var anchorIndex = FindPreferredIndex(finalList, song);
            var anchor = anchorIndex >= 0 ? finalList[anchorIndex] : song;

            OriginalQueue.AddRange(finalList);

            if (IsShuffleMode)
            {
                var shuffleList = new List<SongItem>(finalList.Count);
                for (var i = 0; i < finalList.Count; i++)
                {
                    if (i == anchorIndex)
                        continue;
                    shuffleList.Add(finalList[i]);
                }

                ShuffleInPlace(shuffleList);

                PlaybackQueue.Add(anchor);
                PlaybackQueue.AddRange(shuffleList);
                _currentIndex = 0;
            }
            else
            {
                PlaybackQueue.AddRange(finalList);
                _currentIndex = anchorIndex >= 0 ? anchorIndex : 0;
            }
        }
        else if (PlaybackQueue.Count == 0)
        {
            OriginalQueue.Add(song);
            PlaybackQueue.Add(song);
            _currentIndex = 0;
        }
        else
        {
            var idx = FindPreferredIndex(PlaybackQueue, song);
            if (idx >= 0)
                _currentIndex = idx;
        }
    }

    public bool SelectIndex(int index)
    {
        if (index < 0 || index >= PlaybackQueue.Count)
            return false;

        _currentIndex = index;
        return true;
    }

    public bool SelectSong(SongItem? song)
    {
        if (song is null || PlaybackQueue.Count == 0)
            return false;

        var idx = FindPreferredIndex(PlaybackQueue, song);
        if (idx < 0)
            return false;

        _currentIndex = idx;
        return true;
    }

    public SongItem? GetNext(SongItem? currentPlaying)
    {
        if (PlaybackQueue.Count == 0) return null;
        var idx = ResolveCurrentIndex(currentPlaying);
        var nextIdx = (idx + 1) % PlaybackQueue.Count;
        return PlaybackQueue[nextIdx];
    }

    public SongItem? GetPrevious(SongItem? currentPlaying)
    {
        if (PlaybackQueue.Count == 0) return null;
        var idx = ResolveCurrentIndex(currentPlaying);
        var prevIdx = idx - 1;
        if (prevIdx < 0) prevIdx = PlaybackQueue.Count - 1;
        return PlaybackQueue[prevIdx];
    }

    public void RestoreQueue(IReadOnlyList<SongItem> songs, int currentIndex = -1)
    {
        OriginalQueue.Clear();
        PlaybackQueue.Clear();
        _currentIndex = -1;

        if (songs.Count == 0)
            return;

        var normalized = EnsureUniqueInstances(songs);
        OriginalQueue.AddRange(normalized);
        PlaybackQueue.AddRange(normalized);
        _currentIndex = currentIndex >= 0 && currentIndex < PlaybackQueue.Count ? currentIndex : -1;
    }

    public void AddToNext(SongItem song, SongItem? currentPlaying)
    {
        var currentIndex = ResolveCurrentIndex(currentPlaying);
        var current = currentIndex >= 0 ? PlaybackQueue[currentIndex] : currentPlaying;
        if (current != null && ReferenceEquals(song, current))
            return;

        var existingPlayIdx = FindReferenceIndex(PlaybackQueue, song);
        if (existingPlayIdx >= 0)
            PlaybackQueue.RemoveAt(existingPlayIdx);

        RemoveByReference(OriginalQueue, song);

        var originalIdx = current != null ? FindPreferredIndex(OriginalQueue, current) : -1;
        if (originalIdx >= 0 && originalIdx < OriginalQueue.Count)
            OriginalQueue.Insert(originalIdx + 1, song);
        else
            OriginalQueue.Add(song);

        var playIdx = current != null ? FindReferenceIndex(PlaybackQueue, current) : -1;
        if (playIdx >= 0 && playIdx < PlaybackQueue.Count)
            PlaybackQueue.Insert(playIdx + 1, song);
        else
            PlaybackQueue.Add(song);

        _currentIndex = current != null ? FindReferenceIndex(PlaybackQueue, current) : -1;
    }

    public void AddToEnd(IReadOnlyList<SongItem> songs)
    {
        if (songs.Count == 0)
            return;

        var existing = new HashSet<SongItem>(PlaybackQueue, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < OriginalQueue.Count; i++)
            existing.Add(OriginalQueue[i]);

        var toAdd = new List<SongItem>(songs.Count);
        for (var i = 0; i < songs.Count; i++)
        {
            var song = songs[i];
            var entry = existing.Add(song) ? song : song.Clone();
            existing.Add(entry);
            toAdd.Add(entry);
        }

        OriginalQueue.AddRange(toAdd);
        PlaybackQueue.AddRange(toAdd);
    }

    /// <summary>
    ///     按对象引用优先移出队列槽位，避免同 Hash 重复曲目误删其他位置；返回从 PlaybackQueue 中移除的原索引，未命中返回 -1。
    /// </summary>
    public int Remove(SongItem song)
    {
        var playIdx = FindPreferredIndex(PlaybackQueue, song);
        if (playIdx >= 0)
        {
            var removed = PlaybackQueue[playIdx];
            PlaybackQueue.RemoveAt(playIdx);
            if (!RemoveByReference(OriginalQueue, removed))
                RemoveByValue(OriginalQueue, removed);
            AdjustCurrentIndexAfterRemove(playIdx);
            return playIdx;
        }

        if (!RemoveByReference(OriginalQueue, song))
            RemoveByValue(OriginalQueue, song);

        return -1;
    }

    public bool Move(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= PlaybackQueue.Count ||
            newIndex < 0 || newIndex >= PlaybackQueue.Count ||
            oldIndex == newIndex)
        {
            return false;
        }

        var current = CurrentSong;
        PlaybackQueue.Move(oldIndex, newIndex);

        if (!IsShuffleMode)
        {
            if (OriginalQueue.Count == PlaybackQueue.Count &&
                oldIndex < OriginalQueue.Count &&
                newIndex < OriginalQueue.Count)
            {
                var item = OriginalQueue[oldIndex];
                OriginalQueue.RemoveAt(oldIndex);
                OriginalQueue.Insert(newIndex, item);
            }
            else
            {
                OriginalQueue.Clear();
                OriginalQueue.AddRange(PlaybackQueue);
            }
        }

        if (current != null)
            _currentIndex = FindReferenceIndex(PlaybackQueue, current);

        return true;
    }

    public void Clear()
    {
        PlaybackQueue.Clear();
        OriginalQueue.Clear();
        _currentIndex = -1;
    }

    public bool ToggleRepeatOne(SongItem? currentSong)
    {
        IsRepeatOneMode = !IsRepeatOneMode;
        if (IsRepeatOneMode && IsShuffleMode)
            SetShuffleMode(false, currentSong);

        return IsRepeatOneMode;
    }

    public bool ToggleShuffle(SongItem? currentSong)
    {
        SetShuffleMode(!IsShuffleMode, currentSong);
        if (IsShuffleMode)
            IsRepeatOneMode = false;

        return IsShuffleMode;
    }

    private void SetShuffleMode(bool value, SongItem? currentSong)
    {
        if (IsShuffleMode == value)
            return;

        IsShuffleMode = value;
        if (PlaybackQueue.Count == 0)
            return;

        var currentIdx = ResolveCurrentIndex(currentSong);
        var anchor = currentIdx >= 0 ? PlaybackQueue[currentIdx] : null;

        if (IsShuffleMode)
        {
            var songsToShuffle = new List<SongItem>(PlaybackQueue.Count);
            for (var i = 0; i < PlaybackQueue.Count; i++)
            {
                if (i == currentIdx)
                    continue;
                songsToShuffle.Add(PlaybackQueue[i]);
            }

            ShuffleInPlace(songsToShuffle);

            PlaybackQueue.Clear();
            if (anchor != null)
            {
                PlaybackQueue.Add(anchor);
                _currentIndex = 0;
            }
            else
            {
                _currentIndex = -1;
            }

            PlaybackQueue.AddRange(songsToShuffle);
        }
        else
        {
            if (OriginalQueue.Count != PlaybackQueue.Count)
            {
                OriginalQueue.Clear();
                OriginalQueue.AddRange(PlaybackQueue);
            }

            PlaybackQueue.Clear();
            PlaybackQueue.AddRange(OriginalQueue);
            _currentIndex = anchor != null ? FindReferenceIndex(PlaybackQueue, anchor) : -1;
        }
    }

    private int ResolveCurrentIndex(SongItem? currentPlaying)
    {
        if (_currentIndex >= 0 && _currentIndex < PlaybackQueue.Count &&
            (currentPlaying == null || ReferenceEquals(PlaybackQueue[_currentIndex], currentPlaying)))
            return _currentIndex;

        if (currentPlaying != null)
        {
            var idx = FindPreferredIndex(PlaybackQueue, currentPlaying);
            if (idx >= 0)
            {
                _currentIndex = idx;
                return idx;
            }
        }

        return -1;
    }

    private void AdjustCurrentIndexAfterRemove(int removedIndex)
    {
        if (_currentIndex < 0)
            return;

        if (PlaybackQueue.Count == 0)
            _currentIndex = -1;
        else if (removedIndex < _currentIndex)
            _currentIndex--;
        else if (removedIndex == _currentIndex)
            _currentIndex = -1;
    }

    private static List<SongItem> EnsureUniqueInstances(IReadOnlyList<SongItem> source)
    {
        var result = new List<SongItem>(source.Count);
        var seen = new HashSet<SongItem>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < source.Count; i++)
        {
            var item = source[i];
            result.Add(seen.Add(item) ? item : item.Clone());
        }

        return result;
    }

    private static List<SongItem> TakeWindowAround(
        IList<SongItem> source,
        SongItem current,
        int maxCount)
    {
        var list = source as IReadOnlyList<SongItem> ?? source.AsValueEnumerable().ToList();
        var hasExactRef = FindReferenceIndex(list, current) >= 0;
        return hasExactRef
            ? KaMusic.Core.Playback.PlaybackQueue.TakeWindowAround(list, current, maxCount, ReferenceEquals)
            : KaMusic.Core.Playback.PlaybackQueue.TakeWindowAround(list, current, maxCount, static (a, b) => a == b);
    }

    private void ShuffleInPlace(List<SongItem> list) =>
        KaMusic.Core.Playback.PlaybackQueue.ShuffleInPlace(list, _random);

    internal static int FindReferenceIndex(IReadOnlyList<SongItem> list, SongItem? target)
    {
        if (target is null)
            return -1;

        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], target))
                return i;
        }

        return -1;
    }

    private static int FindValueIndex(IReadOnlyList<SongItem> list, SongItem? target)
    {
        if (target is null)
            return -1;

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == target)
                return i;
        }

        return -1;
    }

    private static int FindPreferredIndex(IReadOnlyList<SongItem> list, SongItem? target)
    {
        var refIdx = FindReferenceIndex(list, target);
        return refIdx >= 0 ? refIdx : FindValueIndex(list, target);
    }

    private static bool RemoveByReference(List<SongItem> list, SongItem target)
    {
        var idx = FindReferenceIndex(list, target);
        if (idx < 0)
            return false;

        list.RemoveAt(idx);
        return true;
    }

    private static bool RemoveByValue(List<SongItem> list, SongItem target)
    {
        var idx = FindValueIndex(list, target);
        if (idx < 0)
            return false;

        list.RemoveAt(idx);
        return true;
    }
}
