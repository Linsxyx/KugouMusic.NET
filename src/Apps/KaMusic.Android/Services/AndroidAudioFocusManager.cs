using Android.App;
using Android.Content;
using Android.Media;
using Android.OS;
using KugouAvaloniaPlayer.Services.SystemMediaSession;
using ManagedBass;

namespace KaMusic.Android.Services;

internal sealed class AndroidAudioFocusManager : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
{
    private static Context Context => Application.Context;
    private readonly AudioManager _audio = (AudioManager)Context.GetSystemService(Context.AudioService)!;
    private readonly Action<SystemAudioEvent> _onAudioEvent;
    private readonly NoisyReceiver _receiver;
    private readonly DeviceCallback _devices;
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly Action _checkRoute;
    private bool _noisyRegistered;
    private bool _mediaOutputRemoved;
    private long? _lastDisconnect;
    private AudioFocusRequestClass? _request;
    private bool _held;
    private bool _transientLoss;
    private int? _originalVolume;

    internal AndroidAudioFocusManager(Action<SystemAudioEvent> onAudioEvent)
    {
        _onAudioEvent = onAudioEvent;
        _checkRoute = CheckRoute;
        _receiver = new NoisyReceiver(NotifyDisconnect);
        _devices = new DeviceCallback(this);

        // The route can disappear during a pause, including while waiting for focus gain.
        using var filter = new IntentFilter(AudioManager.ActionAudioBecomingNoisy);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            Context.RegisterReceiver(_receiver, filter, ReceiverFlags.NotExported);
        else
            Context.RegisterReceiver(_receiver, filter);
        _noisyRegistered = true;
        _audio.RegisterAudioDeviceCallback(_devices, _handler);
    }

    private static bool IsMediaOutput(AudioDeviceInfo device)
    {
        if (!device.IsSink)
            return false;
        var type = device.Type;
        return type is AudioDeviceType.BluetoothA2dp or AudioDeviceType.WiredHeadset or
                   AudioDeviceType.WiredHeadphones or AudioDeviceType.UsbDevice ||
               (OperatingSystem.IsAndroidVersionAtLeast(26) && type == AudioDeviceType.UsbHeadset) ||
               (OperatingSystem.IsAndroidVersionAtLeast(28) && type == AudioDeviceType.HearingAid) ||
               (OperatingSystem.IsAndroidVersionAtLeast(31) && type is AudioDeviceType.BleHeadset or AudioDeviceType.BleSpeaker);
    }

    private static bool IsScoOutput(AudioDeviceInfo device) =>
        device.IsSink && device.Type == AudioDeviceType.BluetoothSco;

    private void CheckRoute()
    {
        if (!_noisyRegistered)
            return;

        // A lingering HFP profile cannot carry A2DP music. For an SCO-only
        // removal, however, another SCO output can still replace it.
        var outputs = _audio.GetDevices(GetDevicesTargets.Outputs);
        var mediaRemoved = _mediaOutputRemoved;
        _mediaOutputRemoved = false;
        if (outputs?.Any(IsMediaOutput) != true && (mediaRemoved || outputs?.Any(IsScoOutput) != true))
            NotifyDisconnect();
    }

    private void NotifyDisconnect()
    {
        var now = System.Environment.TickCount64;
        if (!_noisyRegistered || (_lastDisconnect is { } last && now - last < 500))
            return;
        _lastDisconnect = now;
        _onAudioEvent(SystemAudioEvent.RouteDisconnected);
    }

    private sealed class DeviceCallback(AndroidAudioFocusManager owner) : AudioDeviceCallback
    {
        public override void OnAudioDevicesRemoved(AudioDeviceInfo[]? removedDevices)
        {
            if (!owner._noisyRegistered || removedDevices == null)
                return;
            var mediaRemoved = removedDevices.Any(IsMediaOutput);
            if (!mediaRemoved && !removedDevices.Any(IsScoOutput))
                return;
            owner._mediaOutputRemoved |= mediaRemoved;
            owner._handler.RemoveCallbacks(owner._checkRoute);
            owner._handler.PostDelayed(owner._checkRoute, 120);
        }

        public override void OnAudioDevicesAdded(AudioDeviceInfo[]? addedDevices)
        {
            if (!owner._noisyRegistered || addedDevices == null)
                return;
            if (addedDevices.Any(IsMediaOutput) || (!owner._mediaOutputRemoved && addedDevices.Any(IsScoOutput)))
            {
                owner._handler.RemoveCallbacks(owner._checkRoute);
                owner._mediaOutputRemoved = false;
            }
        }
    }

    internal bool IsHeld => _held;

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
                .SetOnAudioFocusChangeListener(this, _handler)!.Build()!;
            result = _audio.RequestAudioFocus(_request);
        }
        else
            result = _audio.RequestAudioFocus(this, global::Android.Media.Stream.Music, AudioFocus.Gain);

        if (result != AudioFocusRequest.Granted)
            return false;

        _held = true;
        _transientLoss = false;
        return true;
    }

    public void OnAudioFocusChange(AudioFocus change)
    {
        if (!_held && !_transientLoss)
            return;
        switch (change)
        {
            case AudioFocus.Loss:
                _held = _transientLoss = false;
                RestoreVolume();
                _onAudioEvent(SystemAudioEvent.AudioFocusLost);
                break;
            case AudioFocus.LossTransient:
                if (_transientLoss)
                    return;
                _held = false;
                _transientLoss = true;
                RestoreVolume();
                _onAudioEvent(SystemAudioEvent.AudioFocusLostTransient);
                break;
            case AudioFocus.LossTransientCanDuck:
                // Apply temporary gain to both BASS decks, without persisting a
                // volume change or modifying the device's music stream volume.
                _originalVolume ??= Bass.GlobalStreamVolume;
                Bass.GlobalStreamVolume = _originalVolume.Value / 5;
                break;
            case AudioFocus.Gain:
                _held = true;
                _transientLoss = false;
                RestoreVolume();
                _onAudioEvent(SystemAudioEvent.AudioFocusGained);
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

    internal void Release(bool keepForTransientFocus = false)
    {
        if (keepForTransientFocus || (!_held && !_transientLoss))
            return;
        _held = _transientLoss = false;
        RestoreVolume();
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            _audio.AbandonAudioFocusRequest(_request!);
        else
            _audio.AbandonAudioFocus(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _noisyRegistered)
        {
            _noisyRegistered = false;
            Release();
            _handler.RemoveCallbacks(_checkRoute);
            _audio.UnregisterAudioDeviceCallback(_devices);
            Context.UnregisterReceiver(_receiver);
            _request?.Dispose();
            _devices.Dispose();
            _receiver.Dispose();
            _handler.Dispose();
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
