using KaMusic.Android.Services;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class AndroidMediaButtonTests
{
    [Fact]
    public void MapsSteeringWheelAndMediaKeyCodes()
    {
        (int KeyCode, MediaButtonCommand Expected)[] cases =
        [
            (AndroidMediaButtonLogic.KeycodeMediaNext, MediaButtonCommand.Next),
            (AndroidMediaButtonLogic.KeycodeMediaPrevious, MediaButtonCommand.Previous),
            (AndroidMediaButtonLogic.KeycodeMediaSkipForward, MediaButtonCommand.Next),
            (AndroidMediaButtonLogic.KeycodeMediaSkipBackward, MediaButtonCommand.Previous),
            (AndroidMediaButtonLogic.KeycodeMediaPlayPause, MediaButtonCommand.PlayPause),
            (AndroidMediaButtonLogic.KeycodeHeadsethook, MediaButtonCommand.PlayPause),
            (AndroidMediaButtonLogic.KeycodeMediaPlay, MediaButtonCommand.Play),
            (AndroidMediaButtonLogic.KeycodeMediaPause, MediaButtonCommand.Pause),
            (AndroidMediaButtonLogic.KeycodeMediaStop, MediaButtonCommand.Stop),
            (AndroidMediaButtonLogic.KeycodeMediaFastForward, MediaButtonCommand.FastForward),
            (AndroidMediaButtonLogic.KeycodeMediaRewind, MediaButtonCommand.Rewind),
            (AndroidMediaButtonLogic.KeycodeMediaStepForward, MediaButtonCommand.FastForward),
            (AndroidMediaButtonLogic.KeycodeMediaStepBackward, MediaButtonCommand.Rewind),
            (4, MediaButtonCommand.None), // Keycode.Back
            (24, MediaButtonCommand.None) // Keycode.VolumeUp
        ];

        foreach (var (keyCode, expected) in cases)
        {
            Assert.Equal(expected, AndroidMediaButtonLogic.MapKeyCode(keyCode));
            Assert.Equal(expected != MediaButtonCommand.None, AndroidMediaButtonLogic.IsMediaKeyCode(keyCode));
        }
    }

    [Fact]
    public void StandardDownUpPairDispatchesOnceAndIgnoresRepeats()
    {
        var dispatcher = new MediaButtonDispatcher();

        var down = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionDown, 0, 1000, 1000),
            nowMs: 1000);
        var repeat = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionDown, 1, 1000, 1400),
            nowMs: 1400);
        var up = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionUp, 0, 1000, 3500),
            nowMs: 3500);

        Assert.Equal(new MediaButtonDecision(true, MediaButtonCommand.Next), down);
        Assert.Equal(new MediaButtonDecision(true, MediaButtonCommand.None), repeat);
        Assert.Equal(new MediaButtonDecision(true, MediaButtonCommand.None), up);
    }

    [Fact]
    public void DuplicateDeliveryAcrossReceiversDoesNotDoubleSkip()
    {
        var dispatcher = new MediaButtonDispatcher();

        var firstDown = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionDown, 0, 2000, 2000),
            nowMs: 2000);
        var duplicateDown = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionDown, 0, 2000, 2000),
            nowMs: 2005);
        var firstUp = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionUp, 0, 2000, 2120),
            nowMs: 2120);
        var duplicateUp = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionUp, 0, 2000, 2120),
            nowMs: 2124);

        Assert.Equal(MediaButtonCommand.Next, firstDown.Command);
        Assert.Equal(MediaButtonCommand.None, duplicateDown.Command);
        Assert.Equal(MediaButtonCommand.None, firstUp.Command);
        Assert.Equal(MediaButtonCommand.None, duplicateUp.Command);
    }

    [Fact]
    public void SyntheticDownUpZeroTimestampsDeliveredTwiceDispatchesOnce()
    {
        var dispatcher = new MediaButtonDispatcher();

        var firstDown = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPrevious, AndroidMediaButtonLogic.ActionDown, 0, 0, 0),
            nowMs: 5000);
        var duplicateDown = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPrevious, AndroidMediaButtonLogic.ActionDown, 0, 0, 0),
            nowMs: 5010);
        var firstUp = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPrevious, AndroidMediaButtonLogic.ActionUp, 0, 0, 0),
            nowMs: 5250);
        var duplicateUp = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPrevious, AndroidMediaButtonLogic.ActionUp, 0, 0, 0),
            nowMs: 5255);

        Assert.Equal(MediaButtonCommand.Previous, firstDown.Command);
        Assert.Equal(MediaButtonCommand.None, duplicateDown.Command);
        Assert.Equal(MediaButtonCommand.None, firstUp.Command);
        Assert.Equal(MediaButtonCommand.None, duplicateUp.Command);
    }

    [Fact]
    public void UpOnlyHeadUnitBroadcastStillDispatchesAndDeduplicates()
    {
        var dispatcher = new MediaButtonDispatcher();

        var firstUp = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionUp, 0, 0, 0),
            nowMs: 1000);
        var duplicateUp = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionUp, 0, 0, 0),
            nowMs: 1030);
        var secondPressUp = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionUp, 0, 0, 0),
            nowMs: 1300);

        Assert.Equal(MediaButtonCommand.Next, firstUp.Command);
        Assert.Equal(MediaButtonCommand.None, duplicateUp.Command);
        Assert.Equal(MediaButtonCommand.Next, secondPressUp.Command);
    }

    [Fact]
    public void DistinctPressesAndDifferentButtonsDispatchCleanly()
    {
        var dispatcher = new MediaButtonDispatcher();

        var next1 = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionDown, 0, 1000, 1000),
            nowMs: 1000);
        dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionUp, 0, 1000, 1080),
            nowMs: 1080);

        // Switching to a different key immediately after works without waiting for dedupe window.
        var pause = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPlayPause, AndroidMediaButtonLogic.ActionDown, 0, 1100, 1100),
            nowMs: 1100);
        dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPlayPause, AndroidMediaButtonLogic.ActionUp, 0, 1100, 1150),
            nowMs: 1150);

        var next2 = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaNext, AndroidMediaButtonLogic.ActionDown, 0, 1250, 1250),
            nowMs: 1250);

        Assert.Equal(MediaButtonCommand.Next, next1.Command);
        Assert.Equal(MediaButtonCommand.PlayPause, pause.Command);
        Assert.Equal(MediaButtonCommand.Next, next2.Command);
    }

    [Fact]
    public void CanceledEventsNeverDispatchAndClearPendingDown()
    {
        var dispatcher = new MediaButtonDispatcher();

        var canceledDown = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPlay, AndroidMediaButtonLogic.ActionDown, 0, 100, 100, IsCanceled: true),
            nowMs: 100);
        Assert.Equal(new MediaButtonDecision(true, MediaButtonCommand.None), canceledDown);

        var validDown = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPlay, AndroidMediaButtonLogic.ActionDown, 0, 300, 300),
            nowMs: 300);
        var canceledUp = dispatcher.Evaluate(
            new MediaKeyInput(AndroidMediaButtonLogic.KeycodeMediaPlay, AndroidMediaButtonLogic.ActionUp, 0, 300, 350, IsCanceled: true),
            nowMs: 350);

        Assert.Equal(MediaButtonCommand.Play, validDown.Command);
        Assert.Equal(MediaButtonCommand.None, canceledUp.Command);
    }

    [Fact]
    public void ImplicitBroadcastEligibilityAvoidsHijackingOtherPlayers()
    {
        // Backgrounded after another player took permanent audio focus: do not steal implicit broadcasts.
        Assert.False(AndroidMediaButtonLogic.ShouldAcceptImplicitMediaButton(
            isPlaying: false, isPreparingPlayback: false, isInTrackTransition: false,
            isActivityResumed: false, isSessionActive: true, hasSong: true,
            lostPermanentAudioFocus: true, isStoppedOrDisconnected: false));

        // Backgrounded after user pause (no other app took focus): accept Play/Next resume.
        Assert.True(AndroidMediaButtonLogic.ShouldAcceptImplicitMediaButton(
            isPlaying: false, isPreparingPlayback: false, isInTrackTransition: false,
            isActivityResumed: false, isSessionActive: true, hasSong: true,
            lostPermanentAudioFocus: false, isStoppedOrDisconnected: false));

        // Visibly resumed in foreground with a song: accept even if focus was lost earlier.
        Assert.True(AndroidMediaButtonLogic.ShouldAcceptImplicitMediaButton(
            isPlaying: false, isPreparingPlayback: false, isInTrackTransition: false,
            isActivityResumed: true, isSessionActive: true, hasSong: true,
            lostPermanentAudioFocus: true, isStoppedOrDisconnected: false));

        // Actively switching tracks: always accept.
        Assert.True(AndroidMediaButtonLogic.ShouldAcceptImplicitMediaButton(
            isPlaying: false, isPreparingPlayback: false, isInTrackTransition: true,
            isActivityResumed: false, isSessionActive: true, hasSong: true,
            lostPermanentAudioFocus: false, isStoppedOrDisconnected: false));

        // Stopped / route disconnected in background: do not claim implicit broadcasts.
        Assert.False(AndroidMediaButtonLogic.ShouldAcceptImplicitMediaButton(
            isPlaying: false, isPreparingPlayback: false, isInTrackTransition: false,
            isActivityResumed: false, isSessionActive: false, hasSong: true,
            lostPermanentAudioFocus: false, isStoppedOrDisconnected: true));
    }

    [Fact]
    public void AudioFocusPreservedDuringTrackSwitchButReleasedOnExplicitPause()
    {
        Assert.True(AndroidMediaButtonLogic.ShouldKeepAudioFocusOnPause(
            isTransientAudioFocusLoss: false, isTrackTransitionHandoff: true, isExplicitPauseOrStop: false));
        Assert.True(AndroidMediaButtonLogic.ShouldKeepAudioFocusOnPause(
            isTransientAudioFocusLoss: true, isTrackTransitionHandoff: false, isExplicitPauseOrStop: true));
        Assert.False(AndroidMediaButtonLogic.ShouldKeepAudioFocusOnPause(
            isTransientAudioFocusLoss: false, isTrackTransitionHandoff: true, isExplicitPauseOrStop: true));
        Assert.False(AndroidMediaButtonLogic.ShouldKeepAudioFocusOnPause(
            isTransientAudioFocusLoss: false, isTrackTransitionHandoff: false, isExplicitPauseOrStop: false));
    }
}
