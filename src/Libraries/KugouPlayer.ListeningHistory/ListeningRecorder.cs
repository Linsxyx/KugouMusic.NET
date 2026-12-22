using System.Diagnostics;
using System.Threading.Channels;

// 听歌记录器：把「播放开始 / 进度采样 / 播完 / 停止」转成串行的数据库写入，宿主只需在播放器回调里调用，不阻塞 UI 线程。

namespace KugouPlayer.ListeningHistory;

/// <summary>
///     听歌记录器。
///     <list type="bullet">
///         <item><see cref="TrackStarted" />：立即插入事件行（历史列表马上可见）。</item>
///         <item><see cref="Tick" />：高频调用，只做内存累加；每 <c>flushInterval</c> 结算一次到库。</item>
///         <item>切歌 / 停止 / 播完时立即结算，强退最多丢一个结算周期。</item>
///     </list>
///     所有数据库写入在单个后台消费者上串行执行，保证同一事件的增量不会乱序。
/// </summary>
public sealed class ListeningRecorder : IAsyncDisposable
{
    private readonly ListeningHistoryStore _store;
    private readonly string _client;
    private readonly Func<string> _userIdProvider;
    private readonly Action<Exception>? _onError;
    private readonly Func<double> _clock;
    private readonly double _flushIntervalSec;
    private readonly ListeningTracker _tracker = new();
    private readonly Channel<Action> _writes = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _consumer;
    private readonly Lock _gate = new();

    private Session? _session;
    private double _lastFlushAt;

    /// <param name="store">存储层。</param>
    /// <param name="client">写入方标识，见 <see cref="ListeningClients" />。</param>
    /// <param name="userIdProvider">返回当前登录用户 ID，未登录返回 "0"。</param>
    /// <param name="onError">后台写入异常回调。</param>
    /// <param name="flushInterval">周期结算间隔，默认 60 秒。</param>
    /// <param name="clock">单调时钟（秒），测试时可注入。</param>
    public ListeningRecorder(
        ListeningHistoryStore store,
        string client,
        Func<string> userIdProvider,
        Action<Exception>? onError = null,
        TimeSpan? flushInterval = null,
        Func<double>? clock = null)
    {
        _store = store;
        _client = client;
        _userIdProvider = userIdProvider;
        _onError = onError;
        _flushIntervalSec = (flushInterval ?? TimeSpan.FromSeconds(60)).TotalSeconds;
        _clock = clock ?? (static () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _lastFlushAt = _clock();
        _consumer = Task.Run(ConsumeAsync);
    }

    /// <summary>历史数据发生变化（新增播放 / 删除 / 导入）后触发，在后台线程回调。</summary>
    public event EventHandler? HistoryChanged;

    /// <summary>每当实听计时器确认一段有效收听时长（毫秒）时触发，供云端等级同步复用。</summary>
    public event Action<ListeningTrack, double>? ListenTimeCredited;

    public ListeningHistoryStore Store => _store;

    /// <summary>当前用户 ID（未登录为 "0"）。</summary>
    public string CurrentUserId => NormalizeUserId(_userIdProvider());

    /// <summary>开始播放一首歌：结算上一首并插入新事件。</summary>
    public void TrackStarted(ListeningTrack track, DateTimeOffset? startedAt = null)
    {
        var userId = CurrentUserId;
        var when = startedAt ?? DateTimeOffset.Now;
        Session session;
        lock (_gate)
        {
            FlushLocked();
            _tracker.Reset();
            session = new Session(userId, track);
            _session = session;
            _lastFlushAt = _clock();
        }

        Enqueue(() =>
        {
            session.EventId = _store.BeginPlay(userId, track, when, _client);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>
    ///     进度采样，可在 UI 线程高频调用（只做内存累加）。
    /// </summary>
    /// <param name="positionSeconds">当前进度（秒）。</param>
    /// <param name="playbackRate">倍速。</param>
    /// <param name="counting">是否处于可计时状态：播放中且非缓冲、非拖动。</param>
    public void Tick(double positionSeconds, double playbackRate, bool counting)
    {
        ListeningTrack? creditedTrack = null;
        double credited = 0;

        lock (_gate)
        {
            if (_session is null)
                return;

            var now = _clock();
            credited = _tracker.Sample(now, positionSeconds, playbackRate, counting);
            if (credited > 0)
            {
                _session.PendingMs += credited;
                creditedTrack = _session.Track;
            }

            if (now - _lastFlushAt >= _flushIntervalSec)
            {
                _lastFlushAt = now;
                FlushLocked();
            }
        }

        if (creditedTrack is not null && credited > 0)
            ListenTimeCredited?.Invoke(creditedTrack, credited);
    }

    /// <summary>拖动进度完成后调用，丢弃跨越拖动的那一段。</summary>
    public void ResetPosition()
    {
        lock (_gate)
            _tracker.Reset();
    }

    /// <summary>当前歌曲自然播完或自动过渡到下一首。</summary>
    public void TrackCompleted()
    {
        lock (_gate)
        {
            var session = _session;
            if (session is null)
                return;

            FlushLocked();
            Enqueue(() => _store.MarkCompleted(session.EventId));
        }
    }

    /// <summary>立即结算当前累计时长。</summary>
    public void Flush()
    {
        lock (_gate)
            FlushLocked();
    }

    /// <summary>停止播放：结算并结束当前会话。</summary>
    public void Stop()
    {
        lock (_gate)
        {
            FlushLocked();
            _tracker.Reset();
            _session = null;
        }
    }

    /// <summary>删除一首歌的全部历史。</summary>
    public Task<int> DeleteSongAsync(string songKey) =>
        EnqueueWithResult(() => _store.DeleteSong(CurrentUserId, songKey), notify: true);

    /// <summary>按曲目身份（songKey / mixSongId / 在线 hash）删除本机历史。</summary>
    public Task<int> DeleteSongByIdentityAsync(string? songKey, long mixSongId, string? hash) =>
        EnqueueWithResult(() => _store.DeleteSongByIdentity(CurrentUserId, songKey, mixSongId, hash), notify: true);

    /// <summary>删除范围内历史；null 表示全部。</summary>
    public Task<int> DeleteRangeAsync(ListeningRange? range) =>
        EnqueueWithResult(() => _store.DeleteRange(CurrentUserId, range), notify: true);

    /// <summary>导入旧版历史。</summary>
    public Task<int> ImportLegacyAsync(string userId, IReadOnlyList<(ListeningTrack Track, DateTimeOffset PlayedAt)> items) =>
        EnqueueWithResult(() => _store.ImportLegacy(NormalizeUserId(userId), items), notify: items.Count > 0);

    /// <summary>回填历史歌曲缺失的 mix_song_id。</summary>
    public Task<int> UpdateMixSongIdsAsync(IReadOnlyList<(string SongKey, long MixSongId)> updates) =>
        EnqueueWithResult(() => _store.UpdateMixSongIds(CurrentUserId, updates), notify: false);

    /// <summary>等待已排队的写入全部完成。</summary>
    public Task DrainAsync() => EnqueueWithResult(static () => 0, notify: false);

    public async ValueTask DisposeAsync()
    {
        Stop();
        _writes.Writer.TryComplete();
        await _consumer.ConfigureAwait(false);
    }

    internal static string NormalizeUserId(string? userId) =>
        string.IsNullOrWhiteSpace(userId) ? "0" : userId.Trim();

    private void FlushLocked()
    {
        var session = _session;
        if (session is null)
            return;

        var listened = (long)Math.Round(session.PendingMs);
        if (listened <= 0)
            return;

        session.PendingMs -= listened;
        Enqueue(() => _store.AddListenTime(session.EventId, listened));
    }

    private bool Enqueue(Action write)
    {
        if (_writes.Writer.TryWrite(write))
            return true;

        _onError?.Invoke(new InvalidOperationException("听歌记录器已关闭，写入被丢弃。"));
        return false;
    }

    private Task<int> EnqueueWithResult(Func<int> write, bool notify)
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = Enqueue(() =>
        {
            try
            {
                var result = write();
                completion.TrySetResult(result);
                if (notify)
                    HistoryChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
                throw;
            }
        });
        if (!queued)
            completion.TrySetException(new ObjectDisposedException(nameof(ListeningRecorder)));
        return completion.Task;
    }

    private async Task ConsumeAsync()
    {
        await foreach (var write in _writes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                write();
            }
            catch (Exception ex)
            {
                _onError?.Invoke(ex);
            }
        }
    }

    private sealed class Session(string userId, ListeningTrack track)
    {
        public string UserId { get; } = userId;

        public ListeningTrack Track { get; } = track;

        /// <summary>由后台写入线程在 BeginPlay 完成后赋值；后续写入同在该线程按序执行，因此无需同步。</summary>
        public long EventId { get; set; }

        public double PendingMs { get; set; }
    }
}
