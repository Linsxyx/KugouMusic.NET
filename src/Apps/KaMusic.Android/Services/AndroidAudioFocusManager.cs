using Android.App;
using Android.Content;
using Android.Media;
using ManagedBass;

namespace KaMusic.Android.Services;

internal sealed class AndroidAudioFocusManager(Action pause) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
{
    private static Context Context => Application.Context;
    private readonly AudioManager _audio = (AudioManager)Context.GetSystemService(Context.AudioService)!;
    private readonly NoisyReceiver _receiver = new(pause);
    private AudioFocusRequestClass? _request;
    private bool _held;
    private int? _originalVolume;

    internal bool Acquire()
    {
        if (_held)
            return true;

        AudioFocusRequest result;
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            _request ??= new AudioFocusRequestClass.Builder(AudioFocus.Gain)
                .SetAudioAttributes(new AudioAttributes.Builder()!
                    .SetUsage(AudioUsageKind.Media)!
                    .SetContentType(AudioContentType.Music)!.Build()!)!
                .SetOnAudioFocusChangeListener(this)!.Build()!;
            result = _audio.RequestAudioFocus(_request);
        }
        else
            result = _audio.RequestAudioFocus(this, global::Android.Media.Stream.Music, AudioFocus.Gain);

        if (result != AudioFocusRequest.Granted)
            return false;

        _held = true;
        using var filter = new IntentFilter(AudioManager.ActionAudioBecomingNoisy);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            Context.RegisterReceiver(_receiver, filter, ReceiverFlags.NotExported);
        else
            Context.RegisterReceiver(_receiver, filter);
        return true;
    }

    public void OnAudioFocusChange(AudioFocus change)
    {
        if (!_held)
            return;
        switch (change)
        {
            case AudioFocus.Loss:
            case AudioFocus.LossTransient:
                pause();
                break;
            case AudioFocus.LossTransientCanDuck:
                // Apply temporary gain to both BASS decks, without persisting a
                // volume change or modifying the device's music stream volume.
                _originalVolume ??= Bass.GlobalStreamVolume;
                Bass.GlobalStreamVolume = _originalVolume.Value / 5;
                break;
            case AudioFocus.Gain:
                RestoreVolume();
                break;
        }
    }

    private void RestoreVolume()
    {
        if (_originalVolume is not { } volume)
            return;
        Bass.GlobalStreamVolume = volume;
        _originalVolume = null;
    }

    internal void Release()
    {
        if (!_held)
            return;
        _held = false;
        RestoreVolume();
        Context.UnregisterReceiver(_receiver);
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            _audio.AbandonAudioFocusRequest(_request!);
        else
            _audio.AbandonAudioFocus(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Release();
            _request?.Dispose();
            _receiver.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class NoisyReceiver(Action onNoisy) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == AudioManager.ActionAudioBecomingNoisy)
                onNoisy();
        }
    }
}
