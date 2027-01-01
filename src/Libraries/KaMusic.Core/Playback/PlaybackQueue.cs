using KaMusic.Core.Contracts;

namespace KaMusic.Core.Playback;

/// <summary>
///     播放队列条目：以唯一 <see cref="Id" /> 区分歌单中同 Hash 的重复曲目。
/// </summary>
public sealed record PlaybackQueueEntry(Guid Id, Track Track)
{
    public static PlaybackQueueEntry Create(Track track) => new(Guid.NewGuid(), track);
}

public enum PlaybackQueueChangeKind
{
    Reset,
    Add,
    Remove,
    Move,
    Update,
    CurrentChanged,
    ModeChanged
}

public sealed record PlaybackQueueChange(
    PlaybackQueueChangeKind Kind,
    int OldIndex = -1,
    int NewIndex = -1,
    IReadOnlyList<PlaybackQueueEntry>? ChangedEntries = null);

/// <summary>
///     播放队列不可变快照（用于安全清空队列后的撤回恢复等场景）。
/// </summary>
public sealed record PlaybackQueueSnapshot(
    IReadOnlyList<PlaybackQueueEntry> Entries,
    IReadOnlyList<PlaybackQueueEntry> OriginalEntries,
    int CurrentIndex,
    bool IsShuffleMode,
    bool IsRepeatOneMode)
{
    public bool IsEmpty => Entries.Count == 0;
}

/// <summary>
///     播放队列状态机，支持窗口截取、重复条目实例定位、随机与单曲循环模式切换、细粒度变更通知与快照恢复。
/// </summary>
public sealed class PlaybackQueue
{
    public const int DefaultMaxQueueSize = 1000;

    private readonly Random _random;
    private readonly int _maxQueueSize;
    private readonly List<PlaybackQueueEntry> _entries = [];
    private readonly List<PlaybackQueueEntry> _originalEntries = [];
    private int _currentIndex = -1;

    public PlaybackQueue(Random? random = null, int maxQueueSize = DefaultMaxQueueSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueueSize);
        _random = random ?? new Random();
        _maxQueueSize = maxQueueSize;
        Items = new TrackView(_entries);
        OriginalItems = new TrackView(_originalEntries);
    }

    public event Action<PlaybackQueueChange>? Changed;

    public IReadOnlyList<PlaybackQueueEntry> Entries => _entries;
    public IReadOnlyList<PlaybackQueueEntry> OriginalEntries => _originalEntries;
    public IReadOnlyList<Track> Items { get; }
    public IReadOnlyList<Track> OriginalItems { get; }
    public int Count => _entries.Count;
    public int CurrentIndex => _currentIndex;
    public PlaybackQueueEntry? CurrentEntry =>
        _currentIndex >= 0 && _currentIndex < _entries.Count ? _entries[_currentIndex] : null;
    public Track? CurrentTrack => CurrentEntry?.Track;
    public bool IsRepeatOneMode { get; private set; }
    public bool IsShuffleMode { get; private set; }

    public PlaybackQueueEntry SetupEntries(
        PlaybackQueueEntry selected,
        IReadOnlyList<PlaybackQueueEntry>? context,
        bool isPersonalFm = false,
        bool replaceIfMissingWithoutContext = false)
    {
        ArgumentNullException.ThrowIfNull(selected);

        if (ReferenceEquals(context, _entries))
            context = null;

        PlaybackQueueChange? change = null;

        if (context is { Count: > 0 })
        {
            _originalEntries.Clear();
            _entries.Clear();

            var window = TakeWindowAroundEntry(context, selected, _maxQueueSize);
            _originalEntries.AddRange(window);

            var selectedInWindow = FindEntryIndex(window, selected);
            var anchor = selectedInWindow >= 0 ? window[selectedInWindow] : selected;

            if (IsShuffleMode && !isPersonalFm)
            {
                var shuffled = new List<PlaybackQueueEntry>(window.Count);
                var skippedAnchor = false;
                foreach (var item in window)
                {
                    if (!skippedAnchor && item.Id == anchor.Id)
                    {
                        skippedAnchor = true;
                        continue;
                    }

                    shuffled.Add(item);
                }

                ShuffleInPlace(shuffled, _random);
                _entries.Add(anchor);
                _entries.AddRange(shuffled);
                _currentIndex = 0;
            }
            else
            {
                _entries.AddRange(window);
                _currentIndex = selectedInWindow >= 0 ? selectedInWindow : 0;
            }

            change = new PlaybackQueueChange(PlaybackQueueChangeKind.Reset, NewIndex: _currentIndex);
        }
        else if (_entries.Count == 0)
        {
            _originalEntries.Add(selected);
            _entries.Add(selected);
            _currentIndex = 0;
            change = new PlaybackQueueChange(
                PlaybackQueueChangeKind.Add,
                NewIndex: 0,
                ChangedEntries: [selected]);
        }
        else
        {
            var existingIndex = FindEntryIndex(_entries, selected);
            if (existingIndex >= 0)
            {
                var previousIndex = _currentIndex;
                _currentIndex = existingIndex;
                if (previousIndex != _currentIndex)
                {
                    change = new PlaybackQueueChange(
                        PlaybackQueueChangeKind.CurrentChanged,
                        OldIndex: previousIndex,
                        NewIndex: _currentIndex,
                        ChangedEntries: [_entries[_currentIndex]]);
                }
            }
            else if (replaceIfMissingWithoutContext)
            {
                _originalEntries.Clear();
                _entries.Clear();
                _originalEntries.Add(selected);
                _entries.Add(selected);
                _currentIndex = 0;
                change = new PlaybackQueueChange(PlaybackQueueChangeKind.Reset, NewIndex: 0);
            }
        }

        if (change is not null)
            RaiseChanged(change);

        return CurrentEntry ?? selected;
    }

    public void Setup(Track current, IReadOnlyList<Track>? contextList)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (contextList is { Count: > 0 })
        {
            var entries = new List<PlaybackQueueEntry>(contextList.Count);
            PlaybackQueueEntry? selectedEntry = null;
            PlaybackQueueEntry? fallbackSelected = null;
            foreach (var track in contextList)
            {
                var entry = PlaybackQueueEntry.Create(track);
                if (selectedEntry == null && ReferenceEquals(track, current))
                    selectedEntry = entry;
                else if (fallbackSelected == null && track.HasSameIdentity(current))
                    fallbackSelected = entry;
                entries.Add(entry);
            }

            SetupEntries(selectedEntry ?? fallbackSelected ?? PlaybackQueueEntry.Create(current), entries);
        }
        else
        {
            SetupEntries(PlaybackQueueEntry.Create(current), null);
        }
    }

    public PlaybackQueueEntry? GetNextEntry(bool respectRepeatOne = false)
    {
        if (_entries.Count == 0)
            return null;

        if (respectRepeatOne && IsRepeatOneMode && _currentIndex >= 0 && _currentIndex < _entries.Count)
            return _entries[_currentIndex];

        var nextIndex = (_currentIndex + 1) % _entries.Count;
        return _entries[nextIndex];
    }

    public PlaybackQueueEntry? GetPreviousEntry()
    {
        if (_entries.Count == 0)
            return null;

        var prevIndex = _currentIndex <= 0 ? _entries.Count - 1 : _currentIndex - 1;
        return _entries[prevIndex];
    }

    public Track? GetNext(Track? current)
    {
        if (_entries.Count == 0)
            return null;

        var idx = ResolveTrackIndex(current);
        var nextIdx = (idx + 1) % _entries.Count;
        return _entries[nextIdx].Track;
    }

    public Track? GetPrevious(Track? current)
    {
        if (_entries.Count == 0)
            return null;

        var idx = ResolveTrackIndex(current);
        var prevIdx = idx - 1;
        if (prevIdx < 0)
            prevIdx = _entries.Count - 1;
        return _entries[prevIdx].Track;
    }

    public int IndexOfEntry(Guid entryId) => FindExactIdIndex(_entries, entryId);

    public bool SelectIndex(int index)
    {
        if (index < 0 || index >= _entries.Count)
            return false;

        var previousIndex = _currentIndex;
        _currentIndex = index;
        if (previousIndex != _currentIndex)
        {
            RaiseChanged(new PlaybackQueueChange(
                PlaybackQueueChangeKind.CurrentChanged,
                OldIndex: previousIndex,
                NewIndex: _currentIndex,
                ChangedEntries: [_entries[_currentIndex]]));
        }

        return true;
    }

    public bool SelectEntry(Guid entryId)
    {
        var idx = FindExactIdIndex(_entries, entryId);
        if (idx < 0)
            return false;

        return SelectIndex(idx);
    }

    public PlaybackQueueEntry? UpdateEntryTrack(Guid entryId, Track updatedTrack)
    {
        var idx = FindExactIdIndex(_entries, entryId);
        var origIdx = FindExactIdIndex(_originalEntries, entryId);
        if (idx < 0 && origIdx < 0)
            return null;

        var updated = new PlaybackQueueEntry(entryId, updatedTrack);
        if (idx >= 0)
            _entries[idx] = updated;
        if (origIdx >= 0)
            _originalEntries[origIdx] = updated;

        if (idx >= 0)
        {
            RaiseChanged(new PlaybackQueueChange(
                PlaybackQueueChangeKind.Update,
                OldIndex: idx,
                NewIndex: idx,
                ChangedEntries: [updated]));
        }

        return updated;
    }

    public void RestoreEntries(IReadOnlyList<PlaybackQueueEntry> entries, int currentIndex = -1)
    {
        _originalEntries.Clear();
        _entries.Clear();
        if (entries.Count > 0)
        {
            _originalEntries.AddRange(entries);
            _entries.AddRange(entries);
        }

        _currentIndex = currentIndex >= 0 && currentIndex < _entries.Count ? currentIndex : -1;
        RaiseChanged(new PlaybackQueueChange(PlaybackQueueChangeKind.Reset, NewIndex: _currentIndex));
    }

    public void Restore(IReadOnlyList<Track> tracks)
    {
        var entries = new List<PlaybackQueueEntry>(tracks.Count);
        foreach (var track in tracks)
            entries.Add(PlaybackQueueEntry.Create(track));

        RestoreEntries(entries, entries.Count > 0 ? 0 : -1);
    }

    public PlaybackQueueSnapshot CaptureSnapshot() => new(
        Entries: [.. _entries],
        OriginalEntries: [.. _originalEntries],
        CurrentIndex: _currentIndex,
        IsShuffleMode: IsShuffleMode,
        IsRepeatOneMode: IsRepeatOneMode);

    public bool RestoreSnapshot(PlaybackQueueSnapshot? snapshot)
    {
        if (snapshot is null)
            return false;

        _entries.Clear();
        _originalEntries.Clear();

        if (snapshot.Entries.Count > 0)
            _entries.AddRange(snapshot.Entries);

        if (snapshot.OriginalEntries.Count > 0)
            _originalEntries.AddRange(snapshot.OriginalEntries);
        else if (snapshot.Entries.Count > 0)
            _originalEntries.AddRange(snapshot.Entries);

        _currentIndex = snapshot.CurrentIndex >= 0 && snapshot.CurrentIndex < _entries.Count
            ? snapshot.CurrentIndex
            : (_entries.Count > 0 ? 0 : -1);
        IsShuffleMode = snapshot.IsShuffleMode;
        IsRepeatOneMode = snapshot.IsRepeatOneMode && !snapshot.IsShuffleMode;
        RaiseChanged(new PlaybackQueueChange(PlaybackQueueChangeKind.Reset, NewIndex: _currentIndex));
        return true;
    }

    public PlaybackQueueEntry AddEntryToNext(PlaybackQueueEntry incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        var current = CurrentEntry;
        if (current != null && incoming.Id == current.Id)
            return current;

        var existingIndex = FindExactIdIndex(_entries, incoming.Id);
        var entry = existingIndex >= 0 ? _entries[existingIndex] : incoming;
        if (existingIndex >= 0)
        {
            _entries.RemoveAt(existingIndex);
            RemoveById(_originalEntries, entry.Id);
        }

        var playIdx = current == null ? -1 : FindExactIdIndex(_entries, current.Id);
        var origIdx = current == null ? -1 : FindExactIdIndex(_originalEntries, current.Id);

        int insertedIndex;
        if (playIdx >= 0 && playIdx < _entries.Count)
        {
            insertedIndex = playIdx + 1;
            _entries.Insert(insertedIndex, entry);
        }
        else
        {
            insertedIndex = _entries.Count;
            _entries.Add(entry);
        }

        if (origIdx >= 0 && origIdx < _originalEntries.Count)
            _originalEntries.Insert(origIdx + 1, entry);
        else
            _originalEntries.Add(entry);

        _currentIndex = current == null ? -1 : FindExactIdIndex(_entries, current.Id);

        if (existingIndex >= 0)
        {
            if (existingIndex != insertedIndex)
            {
                RaiseChanged(new PlaybackQueueChange(
                    PlaybackQueueChangeKind.Move,
                    OldIndex: existingIndex,
                    NewIndex: insertedIndex,
                    ChangedEntries: [entry]));
            }
        }
        else
        {
            RaiseChanged(new PlaybackQueueChange(
                PlaybackQueueChangeKind.Add,
                NewIndex: insertedIndex,
                ChangedEntries: [entry]));
        }

        return entry;
    }

    public void AddToNext(Track track, Track? current)
    {
        ArgumentNullException.ThrowIfNull(track);

        var currentIdx = ResolveTrackIndex(current);
        var currentEntry = currentIdx >= 0 ? _entries[currentIdx] : CurrentEntry;

        var existingIdx = FindTrackIndexExcluding(_entries, track, currentEntry?.Id ?? Guid.Empty);
        var entry = existingIdx >= 0 ? _entries[existingIdx] : PlaybackQueueEntry.Create(track);
        if (existingIdx >= 0)
        {
            _entries.RemoveAt(existingIdx);
            RemoveById(_originalEntries, entry.Id);
        }

        var origIdx = currentEntry != null ? FindExactIdIndex(_originalEntries, currentEntry.Id) : -1;
        if (origIdx >= 0 && origIdx < _originalEntries.Count)
            _originalEntries.Insert(origIdx + 1, entry);
        else
            _originalEntries.Add(entry);

        var playIdx = currentEntry != null ? FindExactIdIndex(_entries, currentEntry.Id) : -1;
        int insertedIndex;
        if (playIdx >= 0 && playIdx < _entries.Count)
        {
            insertedIndex = playIdx + 1;
            _entries.Insert(insertedIndex, entry);
        }
        else
        {
            insertedIndex = _entries.Count;
            _entries.Add(entry);
        }

        if (currentEntry != null)
            _currentIndex = FindExactIdIndex(_entries, currentEntry.Id);

        if (existingIdx >= 0)
        {
            if (existingIdx != insertedIndex)
            {
                RaiseChanged(new PlaybackQueueChange(
                    PlaybackQueueChangeKind.Move,
                    OldIndex: existingIdx,
                    NewIndex: insertedIndex,
                    ChangedEntries: [entry]));
            }
        }
        else
        {
            RaiseChanged(new PlaybackQueueChange(
                PlaybackQueueChangeKind.Add,
                NewIndex: insertedIndex,
                ChangedEntries: [entry]));
        }
    }

    public void AddEntriesToEnd(IReadOnlyList<PlaybackQueueEntry> entries)
    {
        if (entries.Count == 0)
            return;

        var startIndex = _entries.Count;
        var added = new List<PlaybackQueueEntry>(entries.Count);
        foreach (var entry in entries)
        {
            _originalEntries.Add(entry);
            _entries.Add(entry);
            added.Add(entry);
        }

        RaiseChanged(new PlaybackQueueChange(
            PlaybackQueueChangeKind.Add,
            NewIndex: startIndex,
            ChangedEntries: added));
    }

    public void AddToEnd(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0)
            return;

        var entries = new List<PlaybackQueueEntry>(tracks.Count);
        foreach (var track in tracks)
            entries.Add(PlaybackQueueEntry.Create(track));

        AddEntriesToEnd(entries);
    }

    public bool InsertEntryAt(int index, PlaybackQueueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var clamped = Math.Clamp(index, 0, _entries.Count);
        _entries.Insert(clamped, entry);
        if (!IsShuffleMode && clamped <= _originalEntries.Count)
            _originalEntries.Insert(clamped, entry);
        else
            _originalEntries.Add(entry);

        if (_currentIndex >= clamped)
            _currentIndex++;

        RaiseChanged(new PlaybackQueueChange(
            PlaybackQueueChangeKind.Add,
            NewIndex: clamped,
            ChangedEntries: [entry]));
        return true;
    }

    public bool RemoveAt(int index)
    {
        if (index < 0 || index >= _entries.Count)
            return false;

        var removed = _entries[index];
        _entries.RemoveAt(index);
        RemoveById(_originalEntries, removed.Id);

        if (index < _currentIndex)
            _currentIndex--;
        else if (index == _currentIndex && _currentIndex >= _entries.Count)
            _currentIndex = _entries.Count - 1;

        RaiseChanged(new PlaybackQueueChange(
            PlaybackQueueChangeKind.Remove,
            OldIndex: index,
            ChangedEntries: [removed]));
        return true;
    }

    public bool RemoveEntry(Guid entryId)
    {
        var idx = FindExactIdIndex(_entries, entryId);
        if (idx >= 0)
            return RemoveAt(idx);

        return RemoveById(_originalEntries, entryId);
    }

    public bool Remove(Track track)
    {
        var idx = FindTrackIndex(_entries, track);
        if (idx >= 0)
            return RemoveAt(idx);

        var origIdx = FindTrackIndex(_originalEntries, track);
        if (origIdx >= 0)
        {
            _originalEntries.RemoveAt(origIdx);
            return true;
        }

        return false;
    }

    public bool Move(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= _entries.Count ||
            newIndex < 0 || newIndex >= _entries.Count ||
            oldIndex == newIndex)
        {
            return false;
        }

        var currentId = CurrentEntry?.Id;
        var item = _entries[oldIndex];
        _entries.RemoveAt(oldIndex);
        _entries.Insert(newIndex, item);

        if (!IsShuffleMode)
        {
            if (_originalEntries.Count == _entries.Count &&
                oldIndex < _originalEntries.Count &&
                newIndex < _originalEntries.Count)
            {
                var origItem = _originalEntries[oldIndex];
                _originalEntries.RemoveAt(oldIndex);
                _originalEntries.Insert(newIndex, origItem);
            }
            else
            {
                _originalEntries.Clear();
                _originalEntries.AddRange(_entries);
            }
        }

        if (currentId.HasValue)
            _currentIndex = FindExactIdIndex(_entries, currentId.Value);

        RaiseChanged(new PlaybackQueueChange(
            PlaybackQueueChangeKind.Move,
            OldIndex: oldIndex,
            NewIndex: newIndex,
            ChangedEntries: [item]));
        return true;
    }

    public void Clear()
    {
        if (_entries.Count == 0 && _originalEntries.Count == 0 && _currentIndex == -1)
            return;

        _entries.Clear();
        _originalEntries.Clear();
        _currentIndex = -1;
        RaiseChanged(new PlaybackQueueChange(PlaybackQueueChangeKind.Reset, NewIndex: -1));
    }

    public bool ToggleRepeatOne(Track? current = null, bool isPersonalFm = false)
    {
        SetRepeatOneMode(!IsRepeatOneMode, isPersonalFm, current);
        return IsRepeatOneMode;
    }

    public bool ToggleShuffle(Track? current = null, bool isPersonalFm = false)
    {
        SetShuffleMode(!IsShuffleMode, current, isPersonalFm);
        return IsShuffleMode;
    }

    public void SetRepeatOneMode(bool value, bool isPersonalFm = false, Track? current = null)
    {
        if (IsRepeatOneMode == value)
            return;

        IsRepeatOneMode = value;
        if (IsRepeatOneMode && IsShuffleMode)
        {
            SetShuffleMode(false, current, isPersonalFm);
            return;
        }

        RaiseChanged(new PlaybackQueueChange(PlaybackQueueChangeKind.ModeChanged, NewIndex: _currentIndex));
    }

    public void SetShuffleMode(bool value, Track? current = null, bool isPersonalFm = false)
    {
        if (IsShuffleMode == value)
            return;

        IsShuffleMode = value;
        if (IsShuffleMode)
            IsRepeatOneMode = false;

        if (_entries.Count == 0 || isPersonalFm)
        {
            RaiseChanged(new PlaybackQueueChange(PlaybackQueueChangeKind.ModeChanged, NewIndex: _currentIndex));
            return;
        }

        var anchor = CurrentEntry ?? (current != null ? FindTrackEntry(_entries, current) : null);

        if (IsShuffleMode)
        {
            if (anchor == null)
            {
                var toShuffleAll = new List<PlaybackQueueEntry>(_entries);
                ShuffleInPlace(toShuffleAll, _random);
                _entries.Clear();
                _entries.AddRange(toShuffleAll);
                _currentIndex = -1;
            }
            else
            {
                var toShuffle = new List<PlaybackQueueEntry>(_entries.Count);
                foreach (var item in _entries)
                {
                    if (item.Id == anchor.Id)
                        continue;
                    toShuffle.Add(item);
                }

                ShuffleInPlace(toShuffle, _random);
                _entries.Clear();
                _entries.Add(anchor);
                _entries.AddRange(toShuffle);
                _currentIndex = 0;
            }
        }
        else
        {
            if (_originalEntries.Count != _entries.Count)
            {
                _originalEntries.Clear();
                _originalEntries.AddRange(_entries);
            }

            _entries.Clear();
            _entries.AddRange(_originalEntries);
            _currentIndex = anchor != null ? FindEntryIndex(_entries, anchor) : -1;
        }

        RaiseChanged(new PlaybackQueueChange(PlaybackQueueChangeKind.Reset, NewIndex: _currentIndex));
    }

    /// <summary>
    ///     为“未指定具体曲目的整表播放”解析起始索引：
    ///     非随机模式固定返回 0；随机模式下在全列表均匀抽取，若提供 <paramref name="isCurrent" /> 且存在其他候选则优先避开当前曲目。
    /// </summary>
    public int ResolveCollectionStartIndex<T>(IReadOnlyList<T> items, Func<T, bool>? isCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            return -1;

        if (!IsShuffleMode || items.Count == 1)
            return 0;

        if (isCurrent is not null)
        {
            var eligibleCount = 0;
            for (var i = 0; i < items.Count; i++)
            {
                if (!isCurrent(items[i]))
                    eligibleCount++;
            }

            if (eligibleCount > 0)
            {
                var pick = _random.Next(eligibleCount);
                for (var i = 0; i < items.Count; i++)
                {
                    if (!isCurrent(items[i]) && pick-- == 0)
                        return i;
                }
            }
        }

        return _random.Next(items.Count);
    }

    private void RaiseChanged(PlaybackQueueChange args) => Changed?.Invoke(args);

    public static List<T> TakeWindowAround<T>(
        IReadOnlyList<T> source,
        T current,
        int maxCount,
        Func<T, T, bool> equals)
    {
        if (source.Count <= maxCount)
            return [.. source];

        var currentIndex = -1;
        for (var i = 0; i < source.Count; i++)
        {
            if (equals(source[i], current))
            {
                currentIndex = i;
                break;
            }
        }

        if (currentIndex < 0)
        {
            var head = new List<T>(maxCount);
            for (var i = 0; i < maxCount; i++)
                head.Add(source[i]);
            return head;
        }

        var before = maxCount / 2;
        var after = maxCount - before - 1;
        var start = currentIndex - before;
        var end = currentIndex + after;

        if (start < 0)
        {
            end += -start;
            start = 0;
        }

        if (end >= source.Count)
        {
            var overflow = end - source.Count + 1;
            start = Math.Max(0, start - overflow);
            end = source.Count - 1;
        }

        var count = end - start + 1;
        var result = new List<T>(count);
        for (var i = start; i <= end; i++)
            result.Add(source[i]);
        return result;
    }

    public static void ShuffleInPlace<T>(IList<T> list, Random random)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    private static List<PlaybackQueueEntry> TakeWindowAroundEntry(
        IReadOnlyList<PlaybackQueueEntry> source,
        PlaybackQueueEntry target,
        int maxCount)
    {
        if (source.Count <= maxCount)
            return [.. source];

        // 优先按精确条目 Id 定位，再退回按曲目身份定位。
        var exactExists = false;
        for (var i = 0; i < source.Count; i++)
        {
            if (source[i].Id == target.Id)
            {
                exactExists = true;
                break;
            }
        }

        return exactExists
            ? TakeWindowAround(source, target, maxCount, static (a, b) => a.Id == b.Id)
            : TakeWindowAround(source, target, maxCount, static (a, b) => a.Track.HasSameIdentity(b.Track));
    }

    // Keep both public views live without copying every track on each queue edit.
    private sealed class TrackView(List<PlaybackQueueEntry> entries) : IReadOnlyList<Track>
    {
        public int Count => entries.Count;
        public Track this[int index] => entries[index].Track;

        public IEnumerator<Track> GetEnumerator()
        {
            foreach (var entry in entries)
                yield return entry.Track;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static int FindEntryIndex(IReadOnlyList<PlaybackQueueEntry> list, PlaybackQueueEntry? target)
    {
        if (target is null)
            return -1;

        var exact = FindExactIdIndex(list, target.Id);
        if (exact >= 0)
            return exact;

        return FindTrackIndex(list, target.Track);
    }

    private static int FindExactIdIndex(IReadOnlyList<PlaybackQueueEntry> list, Guid id)
    {
        if (id == Guid.Empty)
            return -1;

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Id == id)
                return i;
        }

        return -1;
    }

    private int ResolveTrackIndex(Track? current)
    {
        if (_currentIndex >= 0 && _currentIndex < _entries.Count &&
            (current is null || _entries[_currentIndex].Track.HasSameIdentity(current)))
        {
            return _currentIndex;
        }

        return FindTrackIndex(_entries, current);
    }

    private static int FindTrackIndexExcluding(IReadOnlyList<PlaybackQueueEntry> list, Track? target, Guid excludedId)
    {
        if (target is null)
            return -1;

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Id == excludedId)
                continue;

            if (list[i].Track.HasSameIdentity(target))
                return i;
        }

        return -1;
    }

    private static int FindTrackIndex(IReadOnlyList<PlaybackQueueEntry> list, Track? target)
    {
        if (target is null)
            return -1;

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Track.HasSameIdentity(target))
                return i;
        }

        return -1;
    }

    private static PlaybackQueueEntry? FindTrackEntry(IReadOnlyList<PlaybackQueueEntry> list, Track target)
    {
        var idx = FindTrackIndex(list, target);
        return idx >= 0 ? list[idx] : null;
    }

    private static bool RemoveById(List<PlaybackQueueEntry> list, Guid id)
    {
        var idx = FindExactIdIndex(list, id);
        if (idx < 0)
            return false;

        list.RemoveAt(idx);
        return true;
    }
}
