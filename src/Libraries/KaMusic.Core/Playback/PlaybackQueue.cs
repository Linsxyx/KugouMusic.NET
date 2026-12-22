using KaMusic.Core.Contracts;

namespace KaMusic.Core.Playback;

/// <summary>
///     纯无 UI 播放队列状态机（零 AvaloniaList 依赖，供纯核心引擎、CLI 与单测直接使用）。
/// </summary>
public sealed class PlaybackQueue
{
    public const int DefaultMaxQueueSize = 1000;

    private readonly Random _random;
    private readonly int _maxQueueSize;
    private readonly List<Track> _queue = [];
    private readonly List<Track> _originalQueue = [];

    public PlaybackQueue(Random? random = null, int maxQueueSize = DefaultMaxQueueSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueueSize);
        _random = random ?? new Random();
        _maxQueueSize = maxQueueSize;
    }

    public IReadOnlyList<Track> Items => _queue;
    public IReadOnlyList<Track> OriginalItems => _originalQueue;
    public int Count => _queue.Count;
    public bool IsRepeatOneMode { get; private set; }
    public bool IsShuffleMode { get; private set; }

    public void Setup(Track current, IReadOnlyList<Track>? contextList)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (contextList is { Count: > 0 })
        {
            _originalQueue.Clear();
            _queue.Clear();

            var window = TakeWindowAround(contextList, current, _maxQueueSize, static (a, b) => a.HasSameIdentity(b));
            _originalQueue.AddRange(window);

            if (IsShuffleMode)
            {
                var shuffled = new List<Track>(window.Count);
                var foundCurrent = false;
                foreach (var item in window)
                {
                    if (!foundCurrent && item.HasSameIdentity(current))
                    {
                        foundCurrent = true;
                        continue;
                    }

                    shuffled.Add(item);
                }

                ShuffleInPlace(shuffled, _random);
                _queue.Add(current);
                _queue.AddRange(shuffled);
            }
            else
            {
                _queue.AddRange(window);
            }
        }
        else if (_queue.Count == 0)
        {
            _originalQueue.Add(current);
            _queue.Add(current);
        }
    }

    public Track? GetNext(Track? current)
    {
        if (_queue.Count == 0)
            return null;

        var idx = FindIndex(_queue, current);
        var nextIdx = (idx + 1) % _queue.Count;
        return _queue[nextIdx];
    }

    public Track? GetPrevious(Track? current)
    {
        if (_queue.Count == 0)
            return null;

        var idx = FindIndex(_queue, current);
        var prevIdx = idx - 1;
        if (prevIdx < 0)
            prevIdx = _queue.Count - 1;
        return _queue[prevIdx];
    }

    public void Restore(IReadOnlyList<Track> tracks)
    {
        _originalQueue.Clear();
        _queue.Clear();
        if (tracks.Count == 0)
            return;

        _originalQueue.AddRange(tracks);
        _queue.AddRange(tracks);
    }

    public void AddToNext(Track track, Track? current)
    {
        ArgumentNullException.ThrowIfNull(track);

        RemoveFirst(_queue, track);
        RemoveFirst(_originalQueue, track);

        var originalIdx = FindIndex(_originalQueue, current);
        if (originalIdx >= 0 && originalIdx < _originalQueue.Count)
            _originalQueue.Insert(originalIdx + 1, track);
        else
            _originalQueue.Add(track);

        var playIdx = FindIndex(_queue, current);
        if (playIdx >= 0 && playIdx < _queue.Count)
            _queue.Insert(playIdx + 1, track);
        else
            _queue.Add(track);
    }

    public void AddToEnd(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0)
            return;

        _originalQueue.AddRange(tracks);
        _queue.AddRange(tracks);
    }

    public bool Remove(Track track)
    {
        var removedQueue = RemoveFirst(_queue, track);
        var removedOriginal = RemoveFirst(_originalQueue, track);
        return removedQueue || removedOriginal;
    }

    public bool Move(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= _queue.Count ||
            newIndex < 0 || newIndex >= _queue.Count ||
            oldIndex == newIndex)
        {
            return false;
        }

        var item = _queue[oldIndex];
        _queue.RemoveAt(oldIndex);
        _queue.Insert(newIndex, item);

        if (!IsShuffleMode)
        {
            if (_originalQueue.Count == _queue.Count &&
                oldIndex < _originalQueue.Count &&
                newIndex < _originalQueue.Count)
            {
                var origItem = _originalQueue[oldIndex];
                _originalQueue.RemoveAt(oldIndex);
                _originalQueue.Insert(newIndex, origItem);
            }
            else
            {
                _originalQueue.Clear();
                _originalQueue.AddRange(_queue);
            }
        }

        return true;
    }

    public void Clear()
    {
        _queue.Clear();
        _originalQueue.Clear();
    }

    public bool ToggleRepeatOne(Track? current)
    {
        IsRepeatOneMode = !IsRepeatOneMode;
        if (IsRepeatOneMode && IsShuffleMode)
            SetShuffleMode(false, current);

        return IsRepeatOneMode;
    }

    public bool ToggleShuffle(Track? current)
    {
        SetShuffleMode(!IsShuffleMode, current);
        if (IsShuffleMode)
            IsRepeatOneMode = false;

        return IsShuffleMode;
    }

    public void SetShuffleMode(bool value, Track? current)
    {
        if (IsShuffleMode == value)
            return;

        IsShuffleMode = value;
        if (_queue.Count == 0)
            return;

        if (IsShuffleMode)
        {
            var toShuffle = new List<Track>(_queue.Count);
            foreach (var item in _queue)
            {
                if (current is not null && item.HasSameIdentity(current))
                    continue;
                toShuffle.Add(item);
            }

            ShuffleInPlace(toShuffle, _random);
            _queue.Clear();
            if (current is not null)
                _queue.Add(current);
            _queue.AddRange(toShuffle);
        }
        else
        {
            if (_originalQueue.Count != _queue.Count)
            {
                _originalQueue.Clear();
                _originalQueue.AddRange(_queue);
            }

            _queue.Clear();
            _queue.AddRange(_originalQueue);
        }
    }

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

    private static int FindIndex(List<Track> list, Track? target)
    {
        if (target is null)
            return -1;

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].HasSameIdentity(target))
                return i;
        }

        return -1;
    }

    private static bool RemoveFirst(List<Track> list, Track target)
    {
        var idx = FindIndex(list, target);
        if (idx < 0)
            return false;

        list.RemoveAt(idx);
        return true;
    }
}
