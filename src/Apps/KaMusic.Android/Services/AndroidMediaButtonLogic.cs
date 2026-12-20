namespace KaMusic.Android.Services;

internal enum MediaButtonCommand
{
    None,
    Play,
    Pause,
    PlayPause,
    Previous,
    Next,
    Stop,
    FastForward,
    Rewind
}

internal readonly record struct MediaKeyInput(
    int KeyCode,
    int Action,
    int RepeatCount,
    long DownTimeMs,
    long EventTimeMs,
    bool IsCanceled = false);

internal readonly record struct MediaButtonDecision(bool Recognized, MediaButtonCommand Command);

internal static class AndroidMediaButtonLogic
{
    // Matches Android KeyEvent constants so this logic stays platform-independent and unit-testable.
    internal const int ActionDown = 0;
    internal const int ActionUp = 1;

    internal const int KeycodeHeadsethook = 79;
    internal const int KeycodeMediaPlayPause = 85;
    internal const int KeycodeMediaStop = 86;
    internal const int KeycodeMediaNext = 87;
    internal const int KeycodeMediaPrevious = 88;
    internal const int KeycodeMediaRewind = 89;
    internal const int KeycodeMediaFastForward = 90;
    internal const int KeycodeMediaPlay = 126;
    internal const int KeycodeMediaPause = 127;
    internal const int KeycodeMediaSkipForward = 272;
    internal const int KeycodeMediaSkipBackward = 273;
    internal const int KeycodeMediaStepForward = 274;
    internal const int KeycodeMediaStepBackward = 275;

    internal static bool IsMediaKeyCode(int keyCode) => MapKeyCode(keyCode) != MediaButtonCommand.None;

    internal static MediaButtonCommand MapKeyCode(int keyCode) => keyCode switch
    {
        KeycodeMediaPlayPause or KeycodeHeadsethook => MediaButtonCommand.PlayPause,
        KeycodeMediaPlay => MediaButtonCommand.Play,
        KeycodeMediaPause => MediaButtonCommand.Pause,
        KeycodeMediaNext or KeycodeMediaSkipForward => MediaButtonCommand.Next,
        KeycodeMediaPrevious or KeycodeMediaSkipBackward => MediaButtonCommand.Previous,
        KeycodeMediaStop => MediaButtonCommand.Stop,
        KeycodeMediaFastForward or KeycodeMediaStepForward => MediaButtonCommand.FastForward,
        KeycodeMediaRewind or KeycodeMediaStepBackward => MediaButtonCommand.Rewind,
        _ => MediaButtonCommand.None
    };

    /// <summary>
    /// Implicit ACTION_MEDIA_BUTTON broadcasts from car head units can reach every app.
    /// Only claim them when KaMusic owns playback, is visibly resumed with a song, or
    /// holds an active user-paused session that has not yielded focus to another player.
    /// </summary>
    internal static bool ShouldAcceptImplicitMediaButton(
        bool isPlaying,
        bool isPreparingPlayback,
        bool isInTrackTransition,
        bool isActivityResumed,
        bool isSessionActive,
        bool hasSong,
        bool lostPermanentAudioFocus,
        bool isStoppedOrDisconnected)
    {
        if (isPlaying || isPreparingPlayback || isInTrackTransition)
            return true;
        if (isActivityResumed && hasSong)
            return true;
        return isSessionActive && hasSong && !lostPermanentAudioFocus && !isStoppedOrDisconnected;
    }

    internal static bool ShouldKeepAudioFocusOnPause(
        bool isTransientAudioFocusLoss,
        bool isTrackTransitionHandoff,
        bool isExplicitPauseOrStop)
    {
        if (isTransientAudioFocusLoss)
            return true;
        return isTrackTransitionHandoff && !isExplicitPauseOrStop;
    }
}

/// <summary>
/// Normalizes Android media KeyEvents across MediaSession, manifest/dynamic
/// ACTION_MEDIA_BUTTON receivers, and foreground Activity dispatch:
/// - Dispatches on ACTION_DOWN (repeatCount == 0) and suppresses its matching ACTION_UP.
/// - Still accepts UP-only synthetic KeyEvents emitted by some aftermarket car head units.
/// - Deduplicates duplicate deliveries of the same physical press across entry points.
/// </summary>
internal sealed class MediaButtonDispatcher(long duplicateWindowMs = 120, long downMatchWindowMs = 1000)
{
    private readonly Dictionary<int, PendingDown> _pendingDowns = new();
    private readonly Dictionary<int, ConsumedUp> _consumedUps = new();
    private DispatchedEvent? _lastDispatched;

    public MediaButtonDecision Evaluate(MediaKeyInput input, long nowMs)
    {
        var command = AndroidMediaButtonLogic.MapKeyCode(input.KeyCode);
        if (command == MediaButtonCommand.None)
            return new(false, MediaButtonCommand.None);

        if (input.IsCanceled)
        {
            if (input.Action == AndroidMediaButtonLogic.ActionUp)
                _pendingDowns.Remove(input.KeyCode);
            return new(true, MediaButtonCommand.None);
        }

        if (input.Action == AndroidMediaButtonLogic.ActionDown)
        {
            if (input.RepeatCount > 0)
                return new(true, MediaButtonCommand.None);
            if (IsDuplicateDispatch(input, nowMs))
                return new(true, MediaButtonCommand.None);

            _consumedUps.Remove(input.KeyCode);
            _pendingDowns[input.KeyCode] = new PendingDown(input.DownTimeMs, nowMs);
            _lastDispatched = new DispatchedEvent(input.KeyCode, input.DownTimeMs, input.EventTimeMs, nowMs);
            return new(true, command);
        }

        if (input.Action == AndroidMediaButtonLogic.ActionUp)
        {
            if (_pendingDowns.TryGetValue(input.KeyCode, out var pending))
            {
                if (MatchesPendingDown(pending, input, nowMs))
                {
                    _pendingDowns.Remove(input.KeyCode);
                    _consumedUps[input.KeyCode] = new ConsumedUp(input.DownTimeMs, input.EventTimeMs, nowMs);
                    return new(true, MediaButtonCommand.None);
                }
                if (nowMs - pending.ReceivedAtMs > downMatchWindowMs)
                    _pendingDowns.Remove(input.KeyCode);
            }

            if (_consumedUps.TryGetValue(input.KeyCode, out var consumed))
            {
                if (MatchesConsumedUp(consumed, input, nowMs))
                    return new(true, MediaButtonCommand.None);
                if (nowMs - consumed.ReceivedAtMs > duplicateWindowMs)
                    _consumedUps.Remove(input.KeyCode);
            }

            if (IsDuplicateDispatch(input, nowMs))
                return new(true, MediaButtonCommand.None);

            _lastDispatched = new DispatchedEvent(input.KeyCode, input.DownTimeMs, input.EventTimeMs, nowMs);
            return new(true, command);
        }

        return new(true, MediaButtonCommand.None);
    }

    public void Reset()
    {
        _pendingDowns.Clear();
        _consumedUps.Clear();
        _lastDispatched = null;
    }

    private bool MatchesPendingDown(PendingDown pending, MediaKeyInput up, long nowMs)
    {
        if (pending.DownTimeMs > 0 && up.DownTimeMs > 0)
            return pending.DownTimeMs == up.DownTimeMs;
        return nowMs - pending.ReceivedAtMs <= downMatchWindowMs;
    }

    private bool MatchesConsumedUp(ConsumedUp consumed, MediaKeyInput up, long nowMs)
    {
        if (consumed.DownTimeMs > 0 && up.DownTimeMs > 0 && consumed.DownTimeMs == up.DownTimeMs)
            return true;
        if (consumed.EventTimeMs > 0 && up.EventTimeMs > 0 && consumed.EventTimeMs == up.EventTimeMs)
            return true;
        return nowMs - consumed.ReceivedAtMs <= duplicateWindowMs;
    }

    private bool IsDuplicateDispatch(MediaKeyInput input, long nowMs)
    {
        if (_lastDispatched is not { } last || last.KeyCode != input.KeyCode)
            return false;
        if (last.DownTimeMs > 0 && input.DownTimeMs > 0 && last.DownTimeMs == input.DownTimeMs)
            return true;
        if (last.EventTimeMs > 0 && input.EventTimeMs > 0 && last.EventTimeMs == input.EventTimeMs)
            return true;
        return nowMs - last.DispatchedAtMs < duplicateWindowMs;
    }

    private readonly record struct PendingDown(long DownTimeMs, long ReceivedAtMs);
    private readonly record struct ConsumedUp(long DownTimeMs, long EventTimeMs, long ReceivedAtMs);
    private readonly record struct DispatchedEvent(int KeyCode, long DownTimeMs, long EventTimeMs, long DispatchedAtMs);
}
