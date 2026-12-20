using Android.App;
using Android.Content;

namespace KaMusic.Android.Services;

/// <summary>
/// Manifest-declared ACTION_MEDIA_BUTTON receiver so Android MediaSession routing
/// and car head unit steering-wheel managers can discover and target KaMusic.
/// </summary>
[BroadcastReceiver(Name = "com.kamusic.android.AndroidMediaButtonReceiver", Exported = true)]
[IntentFilter([Intent.ActionMediaButton], Priority = 999)]
public sealed class AndroidMediaButtonReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action != Intent.ActionMediaButton)
            return;
        var session = AndroidSystemMediaSessionService.Current;
        if (session == null)
            return;
        var isExplicit = intent.Component != null || !string.IsNullOrEmpty(intent.Package);
        if (session.HandleMediaButtonIntent(intent, isExplicitTarget: isExplicit) && IsOrderedBroadcast)
            InvokeAbortBroadcast();
    }
}
