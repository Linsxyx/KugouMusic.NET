using KaMusic.Core.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleAudio;

namespace KaMusic.Core.Playback;

public readonly record struct AutoCrossfadeCommit<TTrack>(
    TTrack Track,
    bool IsLocal,
    string? Source,
    TransitionProfile Profile,
    bool NormalizationReady = false) where TTrack : class;

/// <summary>
///     无缝过渡管线控制器：统一管理尾部声学遥测、下一首预加载、后台响度均衡、过渡分析与自动 Crossfade 触发。
/// </summary>
public class SeamlessTransitionController<TTrack> : IDisposable where TTrack : class
{
    public static readonly TimeSpan DefaultLocalLoadTimeout = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan DefaultRemoteLoadTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<IPlaybackCoordinator> _getCoordinator;
    private readonly PlaybackAudioEffectsController _audioEffects;
    private readonly ITransitionAnalysisService _transitionAnalysisService;
    private readonly Func<TTrack, Track> _toTrack;
    private readonly Func<TTrack, CancellationToken, Task<PlaybackSourceResult>> _resolveSource;
    private readonly Func<bool, TimeSpan> _getLoadTimeout;
    private readonly ILogger _logger;
    private readonly TailTelemetryBuffer _tailTelemetry = new();

    private CancellationTokenSource? _transitionWorkCancellation;
    private TransitionProfile? _activeTransitionProfile;
    private TransitionProfile? _pendingTransitionProfile;
    private TTrack? _pendingTransitionTrack;
    private TTrack? _preparingNextTrack;
    private TTrack? _preparedNextTrack;
    private string? _preparedNextSource;
    private bool _preparedNextIsLocal;
    private PreparedTrack? _preparedNextDescriptor;
    private bool _preparedNormalizationReady;
    private bool _autoTransitionStarted;
    private bool _isAnalyzingTransition;
    private string? _analysisFailureKey;
    private string? _prepareFailureKey;

    public SeamlessTransitionController(
        Func<IPlaybackCoordinator> getCoordinator,
        PlaybackAudioEffectsController audioEffects,
        ITransitionAnalysisService transitionAnalysisService,
        Func<TTrack, Track> toTrack,
        Func<TTrack, CancellationToken, Task<PlaybackSourceResult>> resolveSource,
        Func<bool, TimeSpan>? getLoadTimeout = null,
        ILogger? logger = null)
    {
        _getCoordinator = getCoordinator ?? throw new ArgumentNullException(nameof(getCoordinator));
        _audioEffects = audioEffects ?? throw new ArgumentNullException(nameof(audioEffects));
        _transitionAnalysisService = transitionAnalysisService ?? throw new ArgumentNullException(nameof(transitionAnalysisService));
        _toTrack = toTrack ?? throw new ArgumentNullException(nameof(toTrack));
        _resolveSource = resolveSource ?? throw new ArgumentNullException(nameof(resolveSource));
        _getLoadTimeout = getLoadTimeout ?? (isLocal => isLocal ? DefaultLocalLoadTimeout : DefaultRemoteLoadTimeout);
        _logger = logger ?? NullLogger.Instance;
    }

    public event Action<TTrack?>? PreparedNextChanged;

    public bool IsAutoTransitionStarted => _autoTransitionStarted;
    public bool IsAnalyzing => _isAnalyzingTransition;
    public TTrack? PreparedNextTrack => _preparedNextTrack;
    public TTrack? PreparingNextTrack => _preparingNextTrack;
    public TransitionProfile? ActiveTransitionProfile => _activeTransitionProfile;

    public bool CanRunTransition(bool isEnabled, bool isWatchdogSuppressed, double totalDurationSeconds)
    {
        var player = _getCoordinator().Player;
        return isEnabled &&
               !player.IsCrossfading &&
               !player.IsActiveLiveStream &&
               totalDurationSeconds > 0 &&
               !isWatchdogSuppressed;
    }

    public (bool CanRun, bool NeedsPreload, bool NeedsSamples) EvaluateWindow(
        bool isEnabled,
        bool isWatchdogSuppressed,
        double totalDurationSeconds,
        double remainingSec)
    {
        var canRun = CanRunTransition(isEnabled, isWatchdogSuppressed, totalDurationSeconds);
        if (!canRun)
            return (false, false, false);

        var player = _getCoordinator().Player;
        var needsPreload = remainingSec <= SeamlessTransitionPlanner.PreloadWindowSec;
        var needsSamples = remainingSec <= SeamlessTransitionPlanner.AnalysisWindowSec &&
                           !_autoTransitionStarted &&
                           !_isAnalyzingTransition &&
                           !player.IsPreparedLiveStream &&
                           (_preparingNextTrack != null || _preparedNextTrack != null) &&
                           (_pendingTransitionProfile == null || !ReferenceEquals(_pendingTransitionTrack, _preparedNextTrack));
        return (true, needsPreload, needsSamples);
    }

    public void Reset(bool cancelPreparedTrack)
    {
        CancelAndDisposeTransitionCancellation();
        _autoTransitionStarted = false;
        _isAnalyzingTransition = false;
        _preparingNextTrack = null;
        _pendingTransitionProfile = null;
        _pendingTransitionTrack = null;
        _preparedNormalizationReady = false;
        _preparedNextDescriptor = null;
        SetPreparedNextTrack(null);
        _preparedNextSource = null;
        _preparedNextIsLocal = false;
        _activeTransitionProfile = null;
        _analysisFailureKey = null;
        _prepareFailureKey = null;
        if (cancelPreparedTrack)
        {
            var player = _getCoordinator().Player;
            player.AbortCrossfade();
            player.CancelPrepared();
        }
    }

    public void InvalidateIfUpcomingChanged(TTrack? upcomingTrack, bool isPersonalFmActive)
    {
        // The standby deck belongs to the outgoing song during a crossfade.
        var target = _preparingNextTrack ?? _preparedNextTrack;
        if (target == null || isPersonalFmActive || _autoTransitionStarted || _getCoordinator().Player.IsCrossfading)
            return;

        if (!ReferenceEquals(target, upcomingTrack))
            Reset(cancelPreparedTrack: true);
    }

    public void TryCompleteFinishedCrossfade()
    {
        if (_autoTransitionStarted &&
            !_getCoordinator().Player.IsCrossfading &&
            _pendingTransitionProfile == null &&
            _pendingTransitionTrack == null &&
            _preparedNextDescriptor == null &&
            _preparedNextTrack == null)
        {
            Reset(cancelPreparedTrack: false);
        }
    }

    public void ResetTailTelemetry() => _tailTelemetry.Clear();

    public void CaptureTailTelemetry(AudioAnalysisSnapshot snapshot) => _tailTelemetry.Capture(snapshot);

    public async Task EnsurePreparedNextAsync(
        TTrack? upcomingTrack,
        int requestVersion,
        Func<int> getCurrentVersion,
        bool isEnabled,
        CancellationToken cancellationToken)
    {
        var coordinator = _getCoordinator();
        var player = coordinator.Player;
        // Queue reordering and FM can request a preload outside the playback timer.
        if (!isEnabled || _autoTransitionStarted || _preparingNextTrack != null || player.IsCrossfading)
            return;

        if (upcomingTrack == null)
            return;

        var trackModel = _toTrack(upcomingTrack);
        var nextKey = SeamlessTransitionPlanner.BuildTrackTransitionKey(trackModel);
        if (ReferenceEquals(_preparedNextTrack, upcomingTrack) &&
            player.HasPreparedTrack &&
            !string.IsNullOrWhiteSpace(_preparedNextSource))
            return;

        if (string.Equals(_prepareFailureKey, nextKey, StringComparison.Ordinal))
            return;

        var transitionCts = EnsureTransitionCancellation();
        _preparingNextTrack = upcomingTrack;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, transitionCts.Token);
            var sourceInfo = await _resolveSource(upcomingTrack, linkedCts.Token);
            if (requestVersion != getCurrentVersion() || linkedCts.IsCancellationRequested ||
                !sourceInfo.Success || string.IsNullOrWhiteSpace(sourceInfo.Source))
                return;

            if (!await coordinator.PrepareNextAsync(
                    sourceInfo.Source,
                    trackModel.Name,
                    normalizationGain: 1.0f,
                    _getLoadTimeout(sourceInfo.IsLocal),
                    linkedCts.Token))
            {
                if (!linkedCts.IsCancellationRequested && requestVersion == getCurrentVersion())
                    _prepareFailureKey = nextKey;
                return;
            }

            if (requestVersion != getCurrentVersion() || linkedCts.IsCancellationRequested)
                return;

            var preparedSource = player.PreparedSource ?? sourceInfo.Source;
            var preparedIsLocal = sourceInfo.IsLocal ||
                                  (!RemoteAudioCache.IsHttpUrl(preparedSource) && LocalMediaAccess.Exists(preparedSource));
            _prepareFailureKey = null;
            _preparedNextSource = preparedSource;
            _preparedNextIsLocal = sourceInfo.IsLocal;
            _preparedNextDescriptor = new PreparedTrack
            {
                Id = nextKey,
                Source = preparedSource,
                IsLocal = preparedIsLocal,
                DurationSeconds = trackModel.DurationSeconds
            };
            SetPreparedNextTrack(upcomingTrack);

            RefreshPreparedNormalization(getCurrentVersion);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (transitionCts.IsCancellationRequested || requestVersion != getCurrentVersion())
                return;

            _logger.LogDebug(ex, "预加载下一首失败");
            _prepareFailureKey = nextKey;
        }
        finally
        {
            // A cancelled request may finish after its replacement has started.
            if (ReferenceEquals(transitionCts, _transitionWorkCancellation))
                _preparingNextTrack = null;
        }
    }

    public void RefreshPreparedNormalization(Func<int> getCurrentVersion)
    {
        _preparedNormalizationReady = false;
        var player = _getCoordinator().Player;
        if (_preparedNextDescriptor is not { } descriptor || !player.HasPreparedTrack ||
            player.IsPreparedLiveStream || _autoTransitionStarted)
            return;

        var hasCachedGain = _audioEffects.TryGetCachedNormalizationGain(descriptor.Source, descriptor.IsLocal, out var cachedGain);
        player.SetPreparedNormalizationGain(cachedGain);
        _preparedNormalizationReady = hasCachedGain && _audioEffects.IsVolumeNormalizationEnabled;
        if (!hasCachedGain)
            _ = ApplyPreparedNormalizationInBackgroundAsync(
                getCurrentVersion(),
                getCurrentVersion,
                descriptor,
                EnsureTransitionCancellation().Token);
    }

    public async Task EnsureTransitionAnalysisAsync(
        TTrack? currentTrack,
        double currentTotalDurationSeconds,
        int requestVersion,
        Func<int> getCurrentVersion,
        CancellationToken cancellationToken)
    {
        var player = _getCoordinator().Player;
        var preparedNextDescriptor = _preparedNextDescriptor;
        var preparedNextTrack = _preparedNextTrack;
        if (_autoTransitionStarted || _isAnalyzingTransition || player.IsCrossfading ||
            player.IsActiveLiveStream || player.IsPreparedLiveStream ||
            preparedNextDescriptor == null || preparedNextTrack == null)
            return;

        var nextKey = SeamlessTransitionPlanner.BuildTrackTransitionKey(_toTrack(preparedNextTrack));
        if (ReferenceEquals(_pendingTransitionTrack, preparedNextTrack) && _pendingTransitionProfile != null)
            return;

        if (string.Equals(_analysisFailureKey, nextKey, StringComparison.Ordinal))
            return;

        var currentSource = player.ActiveSource;
        if (currentTrack == null || string.IsNullOrWhiteSpace(currentSource))
            return;

        var currentModel = _toTrack(currentTrack);
        var transitionCts = EnsureTransitionCancellation();
        _isAnalyzingTransition = true;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, transitionCts.Token);
            var currentIsLocal = (!string.IsNullOrWhiteSpace(currentModel.LocalFilePath) &&
                                  LocalMediaAccess.Exists(currentModel.LocalFilePath)) ||
                                 (!RemoteAudioCache.IsHttpUrl(currentSource) && LocalMediaAccess.Exists(currentSource));
            var currentDescriptor = new PreparedTrack
            {
                Id = SeamlessTransitionPlanner.BuildTrackTransitionKey(currentModel),
                Source = currentSource,
                IsLocal = currentIsLocal,
                DurationSeconds = currentTotalDurationSeconds,
                TailMetrics = _tailTelemetry.BuildMetrics()
            };

            var profile = await _transitionAnalysisService.AnalyzeAsync(
                currentDescriptor,
                preparedNextDescriptor,
                linkedCts.Token);
            if (requestVersion != getCurrentVersion() || linkedCts.IsCancellationRequested ||
                _autoTransitionStarted || !ReferenceEquals(preparedNextTrack, _preparedNextTrack) ||
                !ReferenceEquals(preparedNextDescriptor, _preparedNextDescriptor))
                return;

            _analysisFailureKey = null;
            _pendingTransitionTrack = preparedNextTrack;
            _pendingTransitionProfile = profile;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (transitionCts.IsCancellationRequested || _autoTransitionStarted ||
                !ReferenceEquals(preparedNextTrack, _preparedNextTrack) ||
                !ReferenceEquals(preparedNextDescriptor, _preparedNextDescriptor))
                return;

            _logger.LogDebug(ex, "过渡分析失败，回退默认参数");
            _analysisFailureKey = nextKey;
            _pendingTransitionTrack = preparedNextTrack;
            _pendingTransitionProfile = SeamlessTransitionPlanner.BuildFallbackProfile(SeamlessTransitionPlanner.FallbackMixEntrySec);
        }
        finally
        {
            if (ReferenceEquals(transitionCts, _transitionWorkCancellation))
                _isAnalyzingTransition = false;
        }
    }

    public bool TryStartAutoCrossfade(
        double remainingSec,
        double positionSec,
        bool preserveOutro,
        TTrack? upcomingTrack,
        bool isPlayingAudio,
        PlaybackGuard playbackGuard,
        out AutoCrossfadeCommit<TTrack> commit)
    {
        commit = default;
        var player = _getCoordinator().Player;
        if (_autoTransitionStarted || _preparedNextTrack == null || !player.HasPreparedTrack)
            return false;

        TransitionProfile profile;
        if (preserveOutro)
        {
            // A late analysis or a fallback profile never authorizes an early mix.
            if (!ReferenceEquals(_pendingTransitionTrack, _preparedNextTrack) ||
                _pendingTransitionProfile?.ProtectedEntryPositionSec is not double entry ||
                positionSec < entry || player.IsStopped || player.IsPaused || player.IsStalled)
                return false;

            // Catalog durations may be rounded. Use the active decoder's clock.
            remainingSec = player.GetDuration().TotalSeconds - positionSec;
            if (remainingSec < 0.35)
                return false;

            // Do not base the intro trim on a temporary 1x gain while the
            // loudness measurement for the next song is still running.
            if (_audioEffects.IsVolumeNormalizationEnabled && !_preparedNormalizationReady)
                return false;

            // A silent handoff changes only deck gain, preserving user effects.
            profile = SeamlessTransitionPlanner.BuildPreserveOutroHandoffProfile(_pendingTransitionProfile);
        }
        else
        {
            if (_pendingTransitionProfile == null || !ReferenceEquals(_pendingTransitionTrack, _preparedNextTrack))
            {
                if (remainingSec > SeamlessTransitionPlanner.FallbackMixEntrySec)
                    return false;

                _pendingTransitionTrack = _preparedNextTrack;
                _pendingTransitionProfile = SeamlessTransitionPlanner.BuildFallbackProfile(remainingSec);
            }

            profile = _pendingTransitionProfile;
            if (remainingSec > profile.MixEntrySec)
                return false;
        }

        if (!ReferenceEquals(_preparedNextTrack, upcomingTrack) ||
            !isPlayingAudio ||
            !playbackGuard.CanStartPlayback(PlaybackTriggerSource.AutoAdvance) ||
            !player.StartCrossfade(profile, remainingSec))
            return false;

        var committedTrack = _preparedNextTrack;
        var committedIsLocal = _preparedNextIsLocal;
        var committedSource = _preparedNextSource;
        var committedNormalizationReady = _preparedNormalizationReady;

        _autoTransitionStarted = true;
        _activeTransitionProfile = profile;
        _tailTelemetry.Clear();
        _pendingTransitionProfile = null;
        _pendingTransitionTrack = null;
        _preparedNormalizationReady = false;
        _preparedNextDescriptor = null;
        _preparedNextSource = null;
        _preparedNextIsLocal = false;
        SetPreparedNextTrack(null);

        commit = new AutoCrossfadeCommit<TTrack>(
            committedTrack,
            committedIsLocal,
            committedSource,
            profile,
            committedNormalizationReady);
        return true;
    }

    public void Dispose()
    {
        CancelAndDisposeTransitionCancellation();
        GC.SuppressFinalize(this);
    }

    private async Task ApplyPreparedNormalizationInBackgroundAsync(
        int requestVersion,
        Func<int> getCurrentVersion,
        PreparedTrack descriptor,
        CancellationToken cancellationToken)
    {
        try
        {
            var gain = await _audioEffects.ResolveNormalizationGainAsync(
                descriptor.Source,
                descriptor.IsLocal,
                descriptor.DurationSeconds,
                cancellationToken);
            var player = _getCoordinator().Player;
            if (requestVersion != getCurrentVersion() || cancellationToken.IsCancellationRequested ||
                _autoTransitionStarted || !ReferenceEquals(_preparedNextDescriptor, descriptor) ||
                !_audioEffects.IsVolumeNormalizationEnabled || !player.HasPreparedTrack)
                return;

            player.SetPreparedNormalizationGain(gain);
            _preparedNormalizationReady = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "后台应用预加载歌曲音量平衡失败");
        }
    }

    private CancellationTokenSource EnsureTransitionCancellation()
    {
        if (_transitionWorkCancellation == null || _transitionWorkCancellation.IsCancellationRequested)
        {
            CancelAndDisposeTransitionCancellation();
            _transitionWorkCancellation = new CancellationTokenSource();
        }

        return _transitionWorkCancellation;
    }

    private void CancelAndDisposeTransitionCancellation()
    {
        var cts = Interlocked.Exchange(ref _transitionWorkCancellation, null);
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private void SetPreparedNextTrack(TTrack? nextTrack)
    {
        if (ReferenceEquals(_preparedNextTrack, nextTrack))
            return;

        _preparedNextTrack = nextTrack;
        PreparedNextChanged?.Invoke(nextTrack);
    }
}

/// <summary>
///     直接面向 <see cref="Track" /> 的无泛型无缝过渡控制器（供 CLI、后台服务及 <see cref="PlaybackEngine" /> 使用）。
/// </summary>
public sealed class SeamlessTransitionController(
    Func<IPlaybackCoordinator> getCoordinator,
    PlaybackAudioEffectsController audioEffects,
    ITransitionAnalysisService transitionAnalysisService,
    Func<Track, CancellationToken, Task<PlaybackSourceResult>> resolveSource,
    Func<bool, TimeSpan>? getLoadTimeout = null,
    ILogger? logger = null)
    : SeamlessTransitionController<Track>(
        getCoordinator,
        audioEffects,
        transitionAnalysisService,
        static track => track,
        resolveSource,
        getLoadTimeout,
        logger);
