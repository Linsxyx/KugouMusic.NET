using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using Avalonia.Collections;
using KaMusic.Core.Playback;
using KugouAvaloniaPlayer.ViewModels;
using ZLinq;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
///     <see cref="KaMusic.Core.Playback.PlaybackQueue" /> 与 UI <see cref="AvaloniaList{T}" /> 的薄双向视图投影：
///     核心队列顺序、随机、单曲循环与快照均以 <see cref="KaMusic.Core.Playback.PlaybackQueue" /> 为单一事实源，
///     本类仅维护 <see cref="PlaybackQueueEntry.Id" /> ↔ <see cref="SongItem" /> 的槽位对象映射与增量列表同步。
/// </summary>
public class PlaybackQueueManager : IDisposable
{
    private readonly KaMusic.Core.Playback.PlaybackQueue _coreQueue;
    private readonly Dictionary<Guid, SongItem> _entryToSong = new();
    private readonly Dictionary<SongItem, Guid> _songToEntry = new(ReferenceEqualityComparer.Instance);
    private PlaybackEngine? _engine;
    private bool _isSyncingFromCore;
    private bool _isPushingToCore;
    private bool _disposed;

    public PlaybackQueueManager()
        : this(new KaMusic.Core.Playback.PlaybackQueue())
    {
    }

    internal PlaybackQueueManager(Random? random)
        : this(new KaMusic.Core.Playback.PlaybackQueue(random))
    {
    }

    public PlaybackQueueManager(KaMusic.Core.Playback.PlaybackQueue coreQueue)
    {
        _coreQueue = coreQueue ?? throw new ArgumentNullException(nameof(coreQueue));
        _coreQueue.Changed += OnCoreQueueChanged;
        PlaybackQueue.CollectionChanged += OnAvaloniaQueueCollectionChanged;
        RebuildProjection();
    }

    internal KaMusic.Core.Playback.PlaybackQueue CoreQueue => _coreQueue;

    public AvaloniaList<SongItem> PlaybackQueue { get; } = new();
    public List<SongItem> OriginalQueue { get; } = new();

    public int CurrentIndex => _coreQueue.CurrentIndex;
    public SongItem? CurrentSong =>
        _coreQueue.CurrentEntry is { } entry ? ResolveSong(entry) : null;

    public bool IsRepeatOneMode => _coreQueue.IsRepeatOneMode;
    public bool IsShuffleMode => _coreQueue.IsShuffleMode;

    internal void BindEngine(PlaybackEngine engine) => _engine = engine;

    internal void UnbindEngine() => _engine = null;

    /// <summary>
    ///     获取或创建 <see cref="SongItem" /> 对应的队列槽位条目（同一对象引用复用同一 <see cref="Guid" />）。
    /// </summary>
    public PlaybackQueueEntry GetOrCreateEntry(SongItem song)
    {
        ArgumentNullException.ThrowIfNull(song);
        if (_songToEntry.TryGetValue(song, out var id))
            return new PlaybackQueueEntry(id, song.ToTrack());

        var entry = PlaybackQueueEntry.Create(song.ToTrack());
        RegisterMapping(entry.Id, song);
        return entry;
    }

    /// <summary>
    ///     优先按对象引用解析队列中已有槽位条目，再退回值等价匹配。
    /// </summary>
    public PlaybackQueueEntry? TryFindExistingEntry(SongItem? song)
    {
        if (song is null)
            return null;

        if (_songToEntry.TryGetValue(song, out var id))
        {
            var idx = _coreQueue.IndexOfEntry(id);
            if (idx >= 0)
                return _coreQueue.Entries[idx];
        }

        var fallbackIdx = FindPreferredIndex(PlaybackQueue, song);
        if (fallbackIdx >= 0 && fallbackIdx < _coreQueue.Count)
            return _coreQueue.Entries[fallbackIdx];

        return null;
    }

    /// <summary>
    ///     为整批上下文歌曲构建槽位条目列表（同引用自动克隆保证槽位独立），并返回选中曲目对应的条目。
    /// </summary>
    public IReadOnlyList<PlaybackQueueEntry> BuildEntriesForContext(
        IList<SongItem> context,
        SongItem selectedSong,
        out PlaybackQueueEntry selectedEntry)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(selectedSong);

        var list = context as IReadOnlyList<SongItem> ?? [.. context];
        var normalized = EnsureUniqueInstances(list);
        var anchorIdx = FindPreferredIndex(normalized, selectedSong);
        var entries = new List<PlaybackQueueEntry>(normalized.Count);
        PlaybackQueueEntry? anchor = null;

        for (var i = 0; i < normalized.Count; i++)
        {
            var item = normalized[i];
            var entry = GetOrCreateEntry(item);
            entries.Add(entry);
            if (i == anchorIdx)
                anchor = entry;
        }

        selectedEntry = anchor ?? GetOrCreateEntry(selectedSong);
        return entries;
    }

    /// <summary>
    ///     为追加至队尾的曲目列表构建独立槽位条目（若引用已存在于队列中则自动克隆独立实例）。
    /// </summary>
    public IReadOnlyList<PlaybackQueueEntry> BuildEntriesForAppend(IReadOnlyList<SongItem> songs)
    {
        if (songs.Count == 0)
            return [];

        var existing = new HashSet<SongItem>(PlaybackQueue, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < OriginalQueue.Count; i++)
            existing.Add(OriginalQueue[i]);

        var entries = new List<PlaybackQueueEntry>(songs.Count);
        for (var i = 0; i < songs.Count; i++)
        {
            var song = songs[i];
            var uniqueSong = existing.Add(song) ? song : song.Clone();
            existing.Add(uniqueSong);
            var entry = PlaybackQueueEntry.Create(uniqueSong.ToTrack());
            RegisterMapping(entry.Id, uniqueSong);
            entries.Add(entry);
        }

        return entries;
    }

    /// <summary>
    ///     将核心 <see cref="PlaybackQueueEntry" /> 投影回稳定引用的 UI <see cref="SongItem" />。
    /// </summary>
    public SongItem ResolveSong(PlaybackQueueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (_entryToSong.TryGetValue(entry.Id, out var existing))
        {
            if (entry.Track.AlbumAudioId > 0 && existing.AlbumAudioId <= 0)
                existing.AlbumAudioId = entry.Track.AlbumAudioId;
            return existing;
        }

        var created = SongItem.FromTrack(entry.Track);
        RegisterMapping(entry.Id, created);
        return created;
    }

    public IReadOnlyDictionary<Guid, SongItem> CaptureSongMap()
    {
        var map = new Dictionary<Guid, SongItem>(_entryToSong.Count);
        foreach (var entry in _coreQueue.Entries)
        {
            if (_entryToSong.TryGetValue(entry.Id, out var song))
                map[entry.Id] = song;
        }

        foreach (var entry in _coreQueue.OriginalEntries)
        {
            if (!map.ContainsKey(entry.Id) && _entryToSong.TryGetValue(entry.Id, out var song))
                map[entry.Id] = song;
        }

        return map;
    }

    public void RegisterSongMap(IReadOnlyDictionary<Guid, SongItem>? map)
    {
        if (map is null || map.Count == 0)
            return;

        foreach (var (id, song) in map)
            RegisterMapping(id, song);
    }

    /// <summary>
    ///     初始化或替换播放队列；当 contextList 为空或就是当前队列时仅更新当前槽位指针。
    /// </summary>
    public void SetupQueue(SongItem song, IList<SongItem>? contextList)
    {
        ArgumentNullException.ThrowIfNull(song);

        if (ReferenceEquals(contextList, PlaybackQueue))
            contextList = null;

        if (contextList is { Count: > 0 })
        {
            var entries = BuildEntriesForContext(contextList, song, out var selectedEntry);
            _coreQueue.SetupEntries(selectedEntry, entries);
            return;
        }

        var existing = TryFindExistingEntry(song) ?? GetOrCreateEntry(song);
        _coreQueue.SetupEntries(existing, null);
    }

    public bool SelectIndex(int index) => _coreQueue.SelectIndex(index);

    public bool SelectSong(SongItem? song)
    {
        if (song is null || PlaybackQueue.Count == 0)
            return false;

        var entry = TryFindExistingEntry(song);
        return entry != null && _coreQueue.SelectEntry(entry.Id);
    }

    public SongItem? GetNext(SongItem? currentPlaying)
    {
        if (_coreQueue.Count == 0)
            return null;

        SyncCurrentIndexFromHint(currentPlaying);
        return _coreQueue.GetNextEntry(respectRepeatOne: false) is { } next ? ResolveSong(next) : null;
    }

    public SongItem? GetPrevious(SongItem? currentPlaying)
    {
        if (_coreQueue.Count == 0)
            return null;

        SyncCurrentIndexFromHint(currentPlaying);
        return _coreQueue.GetPreviousEntry() is { } prev ? ResolveSong(prev) : null;
    }

    public void RestoreQueue(IReadOnlyList<SongItem> songs, int currentIndex = -1)
    {
        if (songs.Count == 0)
        {
            _coreQueue.Clear();
            return;
        }

        var normalized = EnsureUniqueInstances(songs);
        var entries = new List<PlaybackQueueEntry>(normalized.Count);
        for (var i = 0; i < normalized.Count; i++)
            entries.Add(GetOrCreateEntry(normalized[i]));

        _coreQueue.RestoreEntries(entries, currentIndex);
    }

    public void AddToNext(SongItem song, SongItem? currentPlaying)
    {
        ArgumentNullException.ThrowIfNull(song);
        SyncCurrentIndexFromHint(currentPlaying);

        var current = CurrentSong ?? currentPlaying;
        if (current != null && ReferenceEquals(song, current))
            return;

        var entry = TryFindExistingEntry(song) ?? GetOrCreateEntry(song);
        _coreQueue.AddEntryToNext(entry);
    }

    public void AddToEnd(IReadOnlyList<SongItem> songs)
    {
        var entries = BuildEntriesForAppend(songs);
        if (entries.Count > 0)
            _coreQueue.AddEntriesToEnd(entries);
    }

    /// <summary>
    ///     按对象引用优先移出队列槽位，避免同 Hash 重复曲目误删其他位置；返回从 PlaybackQueue 中移除的原索引，未命中返回 -1。
    /// </summary>
    public int Remove(SongItem song)
    {
        ArgumentNullException.ThrowIfNull(song);
        var playIdx = FindPreferredIndex(PlaybackQueue, song);
        if (playIdx >= 0 && playIdx < _coreQueue.Count)
        {
            _coreQueue.RemoveAt(playIdx);
            return playIdx;
        }

        if (_songToEntry.TryGetValue(song, out var id))
            _coreQueue.RemoveEntry(id);
        else
            _coreQueue.Remove(song.ToTrack());

        return -1;
    }

    public bool Move(int oldIndex, int newIndex) => _coreQueue.Move(oldIndex, newIndex);

    public void Clear() => _coreQueue.Clear();

    public bool ToggleRepeatOne(SongItem? currentSong)
    {
        SyncCurrentIndexFromHint(currentSong);
        return _coreQueue.ToggleRepeatOne(currentSong?.ToTrack());
    }

    public bool ToggleShuffle(SongItem? currentSong)
    {
        SyncCurrentIndexFromHint(currentSong);
        return _coreQueue.ToggleShuffle(currentSong?.ToTrack());
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _engine = null;
        _coreQueue.Changed -= OnCoreQueueChanged;
        PlaybackQueue.CollectionChanged -= OnAvaloniaQueueCollectionChanged;
        GC.SuppressFinalize(this);
    }

    private void SyncCurrentIndexFromHint(SongItem? currentPlaying)
    {
        if (currentPlaying is null)
            return;

        var current = CurrentSong;
        if (current != null && ReferenceEquals(current, currentPlaying))
            return;

        var idx = FindPreferredIndex(PlaybackQueue, currentPlaying);
        if (idx >= 0)
            _coreQueue.SelectIndex(idx);
    }

    private void OnCoreQueueChanged(PlaybackQueueChange e)
    {
        if (_isPushingToCore)
            return;

        switch (e.Kind)
        {
            case PlaybackQueueChangeKind.CurrentChanged:
            case PlaybackQueueChangeKind.ModeChanged:
                return;

            case PlaybackQueueChangeKind.Update:
                if (e.ChangedEntries != null)
                {
                    foreach (var entry in e.ChangedEntries)
                        _ = ResolveSong(entry);
                }

                return;
        }

        _isSyncingFromCore = true;
        try
        {
            SyncOriginalQueueMirror();

            switch (e.Kind)
            {
                case PlaybackQueueChangeKind.Move
                    when e.OldIndex >= 0 && e.OldIndex < PlaybackQueue.Count &&
                         e.NewIndex >= 0 && e.NewIndex < PlaybackQueue.Count &&
                         PlaybackQueue.Count == _coreQueue.Count:
                    PlaybackQueue.Move(e.OldIndex, e.NewIndex);
                    break;

                case PlaybackQueueChangeKind.Remove
                    when e.OldIndex >= 0 && e.OldIndex < PlaybackQueue.Count &&
                         PlaybackQueue.Count == _coreQueue.Count + 1:
                    PlaybackQueue.RemoveAt(e.OldIndex);
                    PruneUnusedMappings();
                    break;

                case PlaybackQueueChangeKind.Add
                    when e.ChangedEntries is { Count: > 0 } added &&
                         e.NewIndex >= 0 && e.NewIndex <= PlaybackQueue.Count &&
                         PlaybackQueue.Count + added.Count == _coreQueue.Count:
                {
                    var mapped = new List<SongItem>(added.Count);
                    for (var i = 0; i < added.Count; i++)
                        mapped.Add(ResolveSong(added[i]));

                    if (e.NewIndex == PlaybackQueue.Count)
                        PlaybackQueue.AddRange(mapped);
                    else if (mapped.Count == 1)
                        PlaybackQueue.Insert(e.NewIndex, mapped[0]);
                    else
                        PlaybackQueue.InsertRange(e.NewIndex, mapped);
                    break;
                }

                default:
                    RebuildAvaloniaListCore();
                    break;
            }
        }
        finally
        {
            _isSyncingFromCore = false;
        }
    }

    private void OnAvaloniaQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isSyncingFromCore)
            return;

        // 兼容外部或测试代码直接修改 AvaloniaList<SongItem> 的路径，双向同步回核心 PlaybackQueue。
        _isPushingToCore = true;
        try
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add when e.NewItems is { Count: > 0 }:
                {
                    var entries = new List<PlaybackQueueEntry>(e.NewItems.Count);
                    foreach (var raw in e.NewItems)
                    {
                        if (raw is SongItem song)
                            entries.Add(GetOrCreateEntry(song));
                    }

                    if (entries.Count > 0)
                    {
                        if (e.NewStartingIndex < 0 || e.NewStartingIndex == _coreQueue.Count)
                        {
                            _coreQueue.AddEntriesToEnd(entries);
                        }
                        else
                        {
                            for (var i = 0; i < entries.Count; i++)
                                _coreQueue.InsertEntryAt(e.NewStartingIndex + i, entries[i]);
                        }
                    }

                    break;
                }

                case NotifyCollectionChangedAction.Remove when e.OldStartingIndex >= 0 && e.OldItems is { Count: > 0 }:
                {
                    for (var i = 0; i < e.OldItems.Count; i++)
                    {
                        if (e.OldStartingIndex < _coreQueue.Count)
                            _coreQueue.RemoveAt(e.OldStartingIndex);
                    }

                    break;
                }

                case NotifyCollectionChangedAction.Move when e.OldStartingIndex >= 0 && e.NewStartingIndex >= 0:
                    _coreQueue.Move(e.OldStartingIndex, e.NewStartingIndex);
                    break;

                default:
                {
                    var currentId = _coreQueue.CurrentEntry?.Id;
                    var entries = new List<PlaybackQueueEntry>(PlaybackQueue.Count);
                    var nextCurrentIndex = -1;
                    for (var i = 0; i < PlaybackQueue.Count; i++)
                    {
                        var entry = GetOrCreateEntry(PlaybackQueue[i]);
                        entries.Add(entry);
                        if (currentId.HasValue && entry.Id == currentId.Value)
                            nextCurrentIndex = i;
                    }

                    _coreQueue.RestoreEntries(entries, nextCurrentIndex);
                    break;
                }
            }

            SyncOriginalQueueMirror();
        }
        finally
        {
            _isPushingToCore = false;
        }

        _engine?.NotifyExternalQueueMutation();
    }

    private void RebuildProjection()
    {
        _isSyncingFromCore = true;
        try
        {
            SyncOriginalQueueMirror();
            RebuildAvaloniaListCore();
        }
        finally
        {
            _isSyncingFromCore = false;
        }
    }

    private void RebuildAvaloniaListCore()
    {
        PlaybackQueue.Clear();
        if (_coreQueue.Count > 0)
        {
            var mapped = new List<SongItem>(_coreQueue.Count);
            var entries = _coreQueue.Entries;
            for (var i = 0; i < entries.Count; i++)
                mapped.Add(ResolveSong(entries[i]));
            PlaybackQueue.AddRange(mapped);
        }

        PruneUnusedMappings();
    }

    private void SyncOriginalQueueMirror()
    {
        OriginalQueue.Clear();
        var origEntries = _coreQueue.OriginalEntries;
        for (var i = 0; i < origEntries.Count; i++)
            OriginalQueue.Add(ResolveSong(origEntries[i]));
    }

    private void RegisterMapping(Guid id, SongItem song)
    {
        _entryToSong[id] = song;
        _songToEntry[song] = id;
    }

    private void PruneUnusedMappings()
    {
        if (_entryToSong.Count <= _coreQueue.Count + _coreQueue.OriginalEntries.Count + 16)
            return;

        var activeIds = new HashSet<Guid>();
        foreach (var entry in _coreQueue.Entries)
            activeIds.Add(entry.Id);
        foreach (var entry in _coreQueue.OriginalEntries)
            activeIds.Add(entry.Id);

        List<Guid>? staleIds = null;
        foreach (var id in _entryToSong.Keys)
        {
            if (!activeIds.Contains(id))
            {
                staleIds ??= [];
                staleIds.Add(id);
            }
        }

        if (staleIds is null)
            return;

        foreach (var id in staleIds)
        {
            if (_entryToSong.Remove(id, out var song) &&
                _songToEntry.TryGetValue(song, out var mappedId) &&
                mappedId == id)
            {
                _songToEntry.Remove(song);
            }
        }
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
}
