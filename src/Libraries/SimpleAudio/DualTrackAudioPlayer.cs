using System.Diagnostics;

namespace SimpleAudio;

public sealed class DualTrackAudioPlayer : IDisposable
{
    private readonly object _crossfadeGate = new();
    private readonly SimpleAudioPlayer _deckA = new();
    private readonly SimpleAudioPlayer _deckB = new();
    private readonly Action _deckAEndedHandler;
    private readonly Action _deckBEndedHandler;
    private CancellationTokenSource? _crossfadeCancellation;

    private volatile SimpleAudioPlayer _activeDeck;
    private SimpleAudioPlayer? _fadingDeck;
    private SimpleAudioPlayer _standbyDeck;

    private volatile AudioProcessingProfile _profile = AudioProcessingProfile.Default;
    private Task? _crossfadeTask;
    private float _crossfadeProgress;
    private float _deckANormalizationGain = 1.0f;
    private float _deckBNormalizationGain = 1.0f;
    private string? _activeSource;
    private string? _preparedSource;
    private bool _activeIsLiveStream;
    private bool _preparedIsLiveStream;

    public DualTrackAudioPlayer()
    {
        _activeDeck = _deckA;
        _standbyDeck = _deckB;

        _deckAEndedHandler = () => HandleDeckPlaybackEnded(_deckA);
        _deckBEndedHandler = () => HandleDeckPlaybackEnded(_deckB);

        _deckA.PlaybackEnded += _deckAEndedHandler;
        _deckB.PlaybackEnded += _deckBEndedHandler;
    }

    public event Action? PlaybackEnded;

    public bool IsPlaying => _activeDeck.IsPlaying;

    public bool IsPaused => _activeDeck.IsPaused;

    public bool IsStopped => _activeDeck.IsStopped;

    public bool IsStalled => _activeDeck.IsStalled;

    public bool IsCrossfading { get; private set; }

    public float CrossfadeProgress => _crossfadeProgress;

    public bool HasPreparedTrack => !string.IsNullOrWhiteSpace(_preparedSource);

    public string? ActiveSource => _activeSource;

    public float ActiveNormalizationGain => GetStoredNormalizationGain(_activeDeck);

    public string? PreparedSource => _preparedSource;

    public bool IsActiveLiveStream => _activeIsLiveStream;

    public RemoteAudioFailureKind ActiveRemoteFailureKind => _activeDeck.ActiveRemoteFailureKind;

    public bool IsActiveRemoteUrlExpired => _activeDeck.IsActiveRemoteUrlExpired;

    public bool IsActiveRemoteSourceFailed => _activeDeck.IsActiveRemoteSourceFailed;

    public bool IsPreparedLiveStream => _preparedIsLiveStream;

    public string? LastErrorDetail { get; private set; }

    public AudioProcessingProfile ProcessingProfile => _profile;

    public AudioChannelMode ChannelMode => _profile.ChannelMode;

    public int SourceChannelCount => _activeDeck.SourceChannelCount;

    public int OutputChannelCount => _activeDeck.OutputChannelCount;

    public string SourceChannelLayoutName => _activeDeck.SourceChannelLayoutName;

    public string OutputChannelLayoutName => _activeDeck.OutputChannelLayoutName;

    /// <summary>
    ///     一次性应用完整音频处理配置到所有轨道（若当前正在交叉过渡，不重置正在运行的过渡增益/滤波包络）。
    /// </summary>
    public void ApplyProcessingProfile(AudioProcessingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profile = profile.Normalize();
        ForEachDeck(deck => deck.ApplyProcessingProfile(_profile, GetEffectiveNormalizationGain(deck), resetTransition: false));
    }

    public void SetChannelMode(AudioChannelMode mode)
    {
        _profile = _profile.WithChannelMode(mode);
        ForEachDeck(deck => deck.SetChannelMode(mode));
    }

    public bool Load(string url, float normalizationGain = 1.0f)
    {
        AbortCrossfade();
        if (!PrepareNext(url, normalizationGain))
        {
            return false;
        }

        _activeDeck.Stop();
        return SwitchToPrepared();
    }

    public bool Load(RemoteAudioPlaybackSource playbackSource, float normalizationGain = 1.0f)
    {
        AbortCrossfade();
        if (!PrepareNext(playbackSource, normalizationGain))
        {
            return false;
        }

        _activeDeck.Stop();
        return SwitchToPrepared();
    }

    public bool Load(
        Stream inputStream,
        long contentLength,
        string sourceDescription,
        IDisposable? owner = null,
        float normalizationGain = 1.0f,
        bool useUnbuffered = false)
    {
        AbortCrossfade();
        if (!PrepareNext(inputStream, contentLength, sourceDescription, owner, normalizationGain, useUnbuffered))
            return false;

        _activeDeck.Stop();
        return SwitchToPrepared();
    }

    public bool PrepareNext(string url, float normalizationGain = 1.0f)
    {
        LastErrorDetail = null;
        _standbyDeck.Stop();
        SetStoredNormalizationGain(_standbyDeck, normalizationGain);
        ApplyDeckSettings(_standbyDeck);

        if (!_standbyDeck.Load(url))
        {
            SetStoredNormalizationGain(_standbyDeck, 1.0f);
            _preparedSource = null;
            _preparedIsLiveStream = false;
            LastErrorDetail = _standbyDeck.LastErrorDetail ?? $"预加载音频失败: source={url}";
            return false;
        }

        _preparedSource = url;
        _preparedIsLiveStream = RemoteAudioCache.IsKnownLiveStream(url);
        return true;
    }

    public bool PrepareNext(RemoteAudioPlaybackSource playbackSource, float normalizationGain = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(playbackSource);

        LastErrorDetail = null;
        _standbyDeck.Stop();
        SetStoredNormalizationGain(_standbyDeck, normalizationGain);
        ApplyDeckSettings(_standbyDeck);

        if (!_standbyDeck.Load(playbackSource))
        {
            SetStoredNormalizationGain(_standbyDeck, 1.0f);
            _preparedSource = null;
            _preparedIsLiveStream = false;
            LastErrorDetail = _standbyDeck.LastErrorDetail ?? $"预加载音频失败: source={playbackSource.SourceDescription}";
            return false;
        }

        _preparedSource = playbackSource.SourceDescription;
        _preparedIsLiveStream = playbackSource.IsLiveStream;
        return true;
    }

    public bool PrepareNext(
        Stream inputStream,
        long contentLength,
        string sourceDescription,
        IDisposable? owner = null,
        float normalizationGain = 1.0f,
        bool useUnbuffered = false)
    {
        LastErrorDetail = null;
        _standbyDeck.Stop();
        SetStoredNormalizationGain(_standbyDeck, normalizationGain);
        ApplyDeckSettings(_standbyDeck);

        if (!_standbyDeck.Load(inputStream, contentLength, sourceDescription, owner, useUnbuffered))
        {
            SetStoredNormalizationGain(_standbyDeck, 1.0f);
            _preparedSource = null;
            _preparedIsLiveStream = false;
            LastErrorDetail = _standbyDeck.LastErrorDetail ?? $"预加载音频失败: source={sourceDescription}";
            return false;
        }

        _preparedSource = sourceDescription;
        _preparedIsLiveStream = !useUnbuffered && contentLength <= 0;
        return true;
    }

    public bool SwitchToPrepared()
    {
        if (!HasPreparedTrack)
        {
            LastErrorDetail = "没有可切换的预加载音频流。";
            return false;
        }

        SwapDecks();
        ApplyDeckSettings(_activeDeck);
        _activeSource = _preparedSource;
        _activeIsLiveStream = _preparedIsLiveStream;
        _preparedSource = null;
        _preparedIsLiveStream = false;
        LastErrorDetail = null;
        return true;
    }

    public void CancelPrepared()
    {
        _standbyDeck.Stop();
        SetStoredNormalizationGain(_standbyDeck, 1.0f);
        _standbyDeck.SetNormalizationGain(1.0f);
        _preparedSource = null;
        _preparedIsLiveStream = false;
        LastErrorDetail = null;
    }

    public bool Play()
    {
        var played = _activeDeck.Play();
        LastErrorDetail = _activeDeck.LastErrorDetail;
        if (played && _fadingDeck is { IsPaused: true } fading)
            fading.Play();
        return played;
    }

    public bool TryRecoverPlayback()
    {
        var active = _activeDeck;
        if (!active.TryRecoverActivePlayback())
            return false;

        // 已停止的淡出轨交给过渡任务清理，不能从头启动它。
        if (_fadingDeck is { IsStopped: false } fading && active == _activeDeck)
            fading.TryRecoverActivePlayback();
        return true;
    }

    public void Pause()
    {
        _activeDeck.Pause();
        _fadingDeck?.Pause();
    }

    public void Stop()
    {
        AbortCrossfade();
        _activeDeck.Stop();
        _standbyDeck.Stop();
        SetStoredNormalizationGain(_activeDeck, 1.0f);
        SetStoredNormalizationGain(_standbyDeck, 1.0f);
        _activeSource = null;
        _preparedSource = null;
        _activeIsLiveStream = false;
        _preparedIsLiveStream = false;
        LastErrorDetail = null;
    }

    public void SetVolume(float volume)
    {
        _profile = _profile.WithVolume(volume);
        ForEachDeck(deck => deck.SetVolume(_profile.Volume));
    }

    public bool SetOutputDevice(int deviceId)
    {
        var activeChanged = _activeDeck.SetOutputDevice(deviceId);
        var standbyChanged = _standbyDeck.SetOutputDevice(deviceId);
        var fadingChanged = _fadingDeck?.SetOutputDevice(deviceId) ?? true;
        return activeChanged && standbyChanged && fadingChanged;
    }

    public float GetVolume()
    {
        return _activeDeck.GetVolume();
    }

    public void SetPlaybackSpeed(float speed)
    {
        _profile = _profile.WithPlaybackSpeed(speed);
        ForEachDeck(deck => deck.SetPlaybackSpeed(_profile.PlaybackSpeed));
    }

    public float GetPlaybackSpeed()
    {
        return _profile.PlaybackSpeed;
    }

    public void SetVolumeNormalizationEnabled(bool enabled)
    {
        _profile = _profile.WithVolumeNormalization(enabled);
        ForEachDeck(deck => deck.SetNormalizationGain(GetEffectiveNormalizationGain(deck)));
    }

    public void SetActiveNormalizationGain(float gain)
    {
        SetStoredNormalizationGain(_activeDeck, gain);
        _activeDeck.SetNormalizationGain(GetEffectiveNormalizationGain(_activeDeck));
    }

    public void SetPreparedNormalizationGain(float gain)
    {
        SetStoredNormalizationGain(_standbyDeck, gain);
        _standbyDeck.SetNormalizationGain(GetEffectiveNormalizationGain(_standbyDeck));
    }

    public void SetPosition(TimeSpan time)
    {
        _activeDeck.SetPosition(time);
    }

    public void SetPosition(double percentage)
    {
        _activeDeck.SetPosition(percentage);
    }

    public TimeSpan GetDuration()
    {
        return _activeDeck.GetDuration();
    }

    public TimeSpan GetPosition()
    {
        return _activeDeck.GetPosition();
    }

    public AudioAnalysisSnapshot GetActiveAnalysisSnapshot()
    {
        return _activeDeck.GetRealtimeAnalysisSnapshot();
    }

    public void SetEQ(float[]? gains)
    {
        if (gains == null || gains.Length != AudioProcessingProfile.EqBandCount)
        {
            return;
        }

        _profile = _profile.WithEq(gains);
        var eqCopy = _profile.CopyEqGains();
        ForEachDeck(deck => deck.SetEQ(eqCopy));
    }

    public void SetSurround(bool enable)
    {
        _profile = _profile.WithSurround(enable);
        ForEachDeck(deck => deck.SetSurround(enable));
    }

    public void SetStereoWidth(float width)
    {
        _profile = _profile.WithSpatial(stereoWidth: width);
        ForEachDeck(deck => deck.SetStereoWidth(_profile.StereoWidth));
    }

    public void SetReverbAmount(float amount)
    {
        _profile = _profile.WithSpatial(reverbAmount: amount);
        ForEachDeck(deck => deck.SetReverbAmount(_profile.ReverbAmount));
    }

    public void SetReverbTime(float milliseconds)
    {
        _profile = _profile.WithSpatial(reverbTimeMs: milliseconds);
        ForEachDeck(deck => deck.SetReverbTime(_profile.ReverbTimeMs));
    }

    public void SetChorusMix(float mix)
    {
        _profile = _profile.WithSpatial(chorusMix: mix);
        ForEachDeck(deck => deck.SetChorusMix(_profile.ChorusMix));
    }

    public void SetEchoMix(float mix)
    {
        _profile = _profile.WithSpatial(echoMix: mix);
        ForEachDeck(deck => deck.SetEchoMix(_profile.EchoMix));
    }

    public bool StartCrossfade(TransitionProfile profile, double? availableOverlapSec = null)
    {
        lock (_crossfadeGate)
        {
            if (IsCrossfading || !HasPreparedTrack)
            {
                return false;
            }

            var incomingDeck = _standbyDeck;
            var outgoingDeck = _activeDeck;
            var incomingSource = _preparedSource;
            if (incomingSource == null)
            {
                return false;
            }

            ApplyDeckSettings(incomingDeck);
            // Unknown intro: start at zero and use the same gain-only ramp.
            // Null is reserved for an ordinary two-track crossfade.
            float? entryGain = profile.IsSilentHandoff && profile.ProtectedEntryPositionSec.HasValue
                ? GetSilentEntryGain(profile.SustainedIntroRms, GetEffectiveNormalizationGain(incomingDeck)) ?? 0f
                : null;
            incomingDeck.SetTransitionGain(entryGain ?? 0f);
            if (!entryGain.HasValue)
            {
                incomingDeck.SetTransitionTone(profile.IncomingToneDepth);
                incomingDeck.SetReverbAmount(profile.IncomingReverbAmount);
                incomingDeck.SetStereoWidth(profile.StereoWidth * 0.85f);
            }
            if (!incomingDeck.Play())
            {
                LastErrorDetail = incomingDeck.LastErrorDetail ?? $"智能过渡启动新音轨失败: source={incomingSource}";
                incomingDeck.Stop();
                SetStoredNormalizationGain(incomingDeck, 1.0f);
                _preparedSource = null;
                _preparedIsLiveStream = false;
                return false;
            }

            _activeDeck = incomingDeck;
            _standbyDeck = outgoingDeck;
            _fadingDeck = outgoingDeck;
            _activeSource = incomingSource;
            _activeIsLiveStream = _preparedIsLiveStream;
            _preparedSource = null;
            _preparedIsLiveStream = false;
            _crossfadeProgress = 0f;
            IsCrossfading = true;
            _crossfadeCancellation = new CancellationTokenSource();
            _crossfadeTask = RunCrossfadeAsync(outgoingDeck, incomingDeck, profile, availableOverlapSec, entryGain, _crossfadeCancellation.Token);
            return true;
        }
    }

    public void AbortCrossfade()
    {
        CancellationTokenSource? cancellation;
        Task? crossfadeTask;
        SimpleAudioPlayer? fadingDeck;
        lock (_crossfadeGate)
        {
            if (!IsCrossfading)
            {
                return;
            }

            cancellation = _crossfadeCancellation;
            _crossfadeCancellation = null;
            crossfadeTask = _crossfadeTask;
            _crossfadeTask = null;
            fadingDeck = _fadingDeck;
            IsCrossfading = false;
            _crossfadeProgress = 0f;
            _fadingDeck = null;
        }

        if (cancellation != null)
        {
            cancellation.Cancel();
            DisposeCancellationWhenTaskCompletes(crossfadeTask, cancellation);
        }

        if (fadingDeck != null)
        {
            fadingDeck.Stop();
            ApplyDeckSettings(fadingDeck);
        }

        ApplyDeckSettings(_activeDeck);
    }

    public void Dispose()
    {
        AbortCrossfade();
        _deckA.PlaybackEnded -= _deckAEndedHandler;
        _deckB.PlaybackEnded -= _deckBEndedHandler;
        _deckA.Dispose();
        _deckB.Dispose();
    }

    private void HandleDeckPlaybackEnded(SimpleAudioPlayer deck)
    {
        if (ReferenceEquals(deck, _fadingDeck))
        {
            return;
        }

        if (ReferenceEquals(deck, _activeDeck))
        {
            if (IsCrossfading)
            {
                // 避免在 BASS 同步回调线程直接同步停止旧轨，改为异步清理过渡状态并继续上报结束事件。
                _ = Task.Run(AbortCrossfade);
            }

            PlaybackEnded?.Invoke();
        }
    }

    private void ForEachDeck(Action<SimpleAudioPlayer> apply)
    {
        var active = _activeDeck;
        var standby = _standbyDeck;
        var fading = _fadingDeck;

        apply(active);
        if (!ReferenceEquals(standby, active))
            apply(standby);
        if (fading != null && !ReferenceEquals(fading, active) && !ReferenceEquals(fading, standby))
            apply(fading);
    }

    private void ApplyDeckSettings(SimpleAudioPlayer deck)
    {
        deck.ApplyProcessingProfile(_profile, GetEffectiveNormalizationGain(deck), resetTransition: true);
    }

    private float GetEffectiveNormalizationGain(SimpleAudioPlayer? deck)
    {
        if (!_profile.VolumeNormalizationEnabled || deck == null)
        {
            return 1.0f;
        }

        return GetStoredNormalizationGain(deck);
    }

    private float GetStoredNormalizationGain(SimpleAudioPlayer deck)
    {
        return ReferenceEquals(deck, _deckA)
            ? Volatile.Read(ref _deckANormalizationGain)
            : Volatile.Read(ref _deckBNormalizationGain);
    }

    private void SetStoredNormalizationGain(SimpleAudioPlayer deck, float gain)
    {
        var clamped = Math.Clamp(
            gain,
            TrackVolumeNormalizer.MinNormalizationGain,
            TrackVolumeNormalizer.MaxNormalizationGain);
        if (ReferenceEquals(deck, _deckA))
        {
            Volatile.Write(ref _deckANormalizationGain, clamped);
        }
        else
        {
            Volatile.Write(ref _deckBNormalizationGain, clamped);
        }
    }

    private void SwapDecks()
    {
        (_activeDeck, _standbyDeck) = (_standbyDeck, _activeDeck);
    }

    internal static float? GetSilentEntryGain(double? sustainedRms, float normalizationGain)
    {
        if (sustainedRms is not double rms || !double.IsFinite(rms) || rms < 0 ||
            !float.IsFinite(normalizationGain) || normalizationGain <= 0)
            return null;

        // Approximate post-normalization RMS before user volume, not integrated LUFS.
        // Leave ordinary openings alone. Limit the temporary trim to 3 dB.
        var level = rms * normalizationGain;
        if (level <= 0)
            return 1f;
        var excessDb = 20 * Math.Log10(level) + 12;
        var trimDb = Math.Clamp(excessDb * 0.5, 0, 3);
        return (float)Math.Pow(10, -trimDb / 20);
    }

    internal static float RestoreIntroGain(float initialGain, double elapsedSec)
    {
        var t = Math.Clamp(elapsedSec / 0.45, 0, 1);
        return Lerp(initialGain, 1f, (float)(t * t * (3 - 2 * t)));
    }

    private async Task RunCrossfadeAsync(
        SimpleAudioPlayer outgoingDeck,
        SimpleAudioPlayer incomingDeck,
        TransitionProfile profile,
        double? availableOverlapSec,
        float? entryGain,
        CancellationToken cancellationToken)
    {
        var plannedOverlapSec = profile.OverlapSec > 0
            ? profile.OverlapSec
            : Math.Min(profile.MixEntrySec, profile.MixDurationSec);
        plannedOverlapSec = Math.Max(0.35, plannedOverlapSec);
        var overlapSec = Math.Min(plannedOverlapSec, Math.Max(0.35, availableOverlapSec ?? plannedOverlapSec));
        var releaseSec = profile.ReleaseSec > 0
            ? profile.ReleaseSec
            : Math.Max(0.7, profile.MixDurationSec - overlapSec);
        releaseSec = Math.Clamp(releaseSec, 0.55, 4.5);
        var durationSec = Math.Max(0.5, overlapSec + releaseSec);
        var breathSec = Math.Clamp(profile.MixBreathSec, overlapSec * 0.12, Math.Max(0.12, overlapSec * 0.78));
        var stopwatch = Stopwatch.StartNew();
        double? outgoingEndedAtSec = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var elapsedSec = stopwatch.Elapsed.TotalSeconds;
                if (outgoingEndedAtSec == null && outgoingDeck.IsStopped)
                {
                    outgoingEndedAtSec = elapsedSec;
                }

                var overlapRatio = outgoingEndedAtSec.HasValue
                    ? 1.0
                    : Math.Clamp(elapsedSec / overlapSec, 0.0, 1.0);
                var releaseElapsedSec = outgoingEndedAtSec.HasValue
                    ? elapsedSec - outgoingEndedAtSec.Value
                    : elapsedSec - overlapSec;
                var releaseRatio = Math.Clamp(releaseElapsedSec / releaseSec, 0.0, 1.0);
                var ratio = Math.Clamp(elapsedSec / durationSec, 0.0, 1.0);
                _crossfadeProgress = (float)ratio;
                if (entryGain is float initial)
                {
                    // The old deck is still running through verified silence.
                    // Its nominal gain should not consume the new track's headroom.
                    outgoingDeck.SetTransitionGain(0f);
                    incomingDeck.SetTransitionGain(RestoreIntroGain(initial, elapsedSec));
                }
                else
                {
                    ApplyCrossfadeState(
                        outgoingDeck,
                        incomingDeck,
                        profile,
                        elapsedSec,
                        overlapSec,
                        overlapRatio,
                        releaseRatio,
                        breathSec,
                        outgoingEndedAtSec.HasValue);
                }
                if (ratio >= 1.0 || outgoingEndedAtSec.HasValue && releaseRatio >= 1.0)
                {
                    break;
                }

                await Task.Delay(45, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            stopwatch.Stop();
        }

        CancellationTokenSource? completedCancellation;
        lock (_crossfadeGate)
        {
            if (!IsCrossfading || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            IsCrossfading = false;
            _crossfadeProgress = 0f;
            completedCancellation = _crossfadeCancellation;
            _crossfadeCancellation = null;
            _crossfadeTask = null;
            _fadingDeck = null;
        }

        completedCancellation?.Dispose();
        outgoingDeck.Stop();
        ApplyDeckSettings(outgoingDeck);
        ApplyDeckSettings(incomingDeck);
    }

    private static void DisposeCancellationWhenTaskCompletes(Task? task, CancellationTokenSource cancellation)
    {
        if (task == null || task.IsCompleted)
        {
            cancellation.Dispose();
            return;
        }

        _ = task.ContinueWith(
            static (completedTask, state) =>
            {
                if (completedTask.IsFaulted)
                {
                    _ = completedTask.Exception;
                }

                ((CancellationTokenSource)state!).Dispose();
            },
            cancellation,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ApplyCrossfadeState(
        SimpleAudioPlayer outgoingDeck,
        SimpleAudioPlayer incomingDeck,
        TransitionProfile profile,
        double elapsedSec,
        double overlapSec,
        double overlapRatio,
        double releaseRatio,
        double breathSec,
        bool outgoingReleased)
    {
        var safeOverlapRatio = Math.Clamp(overlapRatio, 0.0, 1.0);
        var safeReleaseRatio = Math.Clamp(releaseRatio, 0.0, 1.0);
        var outgoingCore = Math.Cos(safeOverlapRatio * Math.PI * 0.5);
        var outgoingDuckCurve = 1.0 - (0.14 * safeOverlapRatio) - (0.12 * Math.Pow(safeOverlapRatio, 2.2));
        var outgoingShape = 1.02 + profile.OutgoingDuckStrength * 0.38;
        var outgoingCurve = Math.Pow(Math.Max(0.0, outgoingCore * Math.Max(0.0, outgoingDuckCurve)), outgoingShape);
        var incomingRatio = elapsedSec <= breathSec
            ? 0
            : (Math.Min(elapsedSec, overlapSec) - breathSec) / Math.Max(0.001, overlapSec - breathSec);
        var incomingCurve = EaseOutSine(incomingRatio);
        var outgoingGain = outgoingReleased ? 0f : (float)Math.Clamp(outgoingCurve, 0.0, 1.0);
        var incomingBase = 0.82f - profile.IncomingToneDepth * 0.12f;
        var incomingTarget = 0.93f - Math.Max(0f, profile.IncomingToneDepth - 0.16f) * 0.08f;
        var incomingGain = (float)Math.Clamp((incomingBase + incomingCurve * (incomingTarget - incomingBase)) * profile.IncomingGainCap, 0.0, 1.0);
        var combinedCap = 1.02f + profile.IncomingGainCap * 0.03f;
        if (!outgoingReleased && outgoingGain + incomingGain > combinedCap)
        {
            incomingGain = Math.Max(0f, combinedCap - outgoingGain);
        }

        var settleRatio = EaseOutSine(safeReleaseRatio);
        incomingGain = Lerp(incomingGain, 1f, (float)settleRatio);

        outgoingDeck.SetTransitionGain(outgoingGain);
        incomingDeck.SetTransitionGain(incomingGain);

        var entryEnhance = EaseInOutCubic(Math.Min(1.0, safeOverlapRatio / 0.36));
        var outgoingTone = profile.OutgoingToneDepth * (0.82 + entryEnhance * 0.18);
        var incomingTone = profile.IncomingToneDepth * (0.84 - incomingRatio * 0.72);
        outgoingDeck.SetTransitionTone(outgoingReleased ? 0f : (float)Math.Clamp(outgoingTone * entryEnhance, 0.0, 1.0));
        var incomingToneDepth = (float)Math.Clamp(incomingTone * (0.88 + entryEnhance * 0.12), 0.0, 1.0);
        incomingDeck.SetTransitionTone(Lerp(incomingToneDepth, 0f, (float)settleRatio));

        outgoingDeck.SetReverbAmount(outgoingReleased ? 0f : (float)Math.Clamp(profile.OutgoingReverbAmount * (0.55 + entryEnhance * 0.45), 0.0, 1.0));
        var incomingReverb = (float)Math.Clamp(profile.IncomingReverbAmount * (0.95 - incomingRatio * 0.45), 0.0, 1.0);
        incomingDeck.SetReverbAmount(Lerp(incomingReverb, _profile.ReverbAmount, (float)settleRatio));

        outgoingDeck.SetStereoWidth(outgoingReleased ? 0f : (float)Math.Clamp(profile.StereoWidth * (0.65 + entryEnhance * 0.35), 0.0, 1.0));
        var incomingStereoWidth = (float)Math.Clamp(profile.StereoWidth * (0.70 + incomingRatio * 0.20), 0.0, 1.0);
        incomingDeck.SetStereoWidth(Lerp(incomingStereoWidth, _profile.StereoWidth, (float)settleRatio));
    }

    private static double EaseOutSine(double value)
    {
        var safe = Math.Clamp(value, 0.0, 1.0);
        return Math.Sin(safe * Math.PI * 0.5);
    }

    private static double EaseInOutCubic(double value)
    {
        var safe = Math.Clamp(value, 0.0, 1.0);
        return safe < 0.5
            ? 4 * safe * safe * safe
            : 1 - Math.Pow(-2 * safe + 2, 3) / 2;
    }

    private static float Lerp(float from, float to, float amount)
    {
        var safe = Math.Clamp(amount, 0f, 1f);
        return from + (to - from) * safe;
    }
}
