using System.ComponentModel;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Android.Widget;
using Avalonia.Threading;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;
using AndroidColor = Android.Graphics.Color;
using AndroidUri = Android.Net.Uri;
using AndroidView = Android.Views.View;
using Log = Serilog.Log;

namespace KaMusic.Android.Services;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Process-lifetime Android singleton; overlay views and runnables are released in DetachOverlay().")]
internal sealed class AndroidFloatingLyricService
{
    private const string PrefsName = "kamusic_floating_lyrics";
    private const string KeyEnabled = "enabled";
    private const string KeyLocked = "locked";
    private const string KeyShowTranslation = "show_translation";
    private const string KeyFontSizeSp = "font_size_sp";
    private const string KeyYOffsetPx = "y_offset_px";
    internal const float MinFontSizeSp = 14f;
    internal const float MaxFontSizeSp = 30f;
    internal const float DefaultFontSizeSp = 20f;
    private const int ToolbarAutoHideMs = 3500;

    internal static AndroidFloatingLyricService Instance { get; } = new();

    private readonly Handler _mainHandler = new(Looper.MainLooper!);
    private readonly ISharedPreferences? _prefs;
    private PlayerViewModel? _player;
    private IWindowManager? _windowManager;
    private WindowManagerLayoutParams? _layoutParams;
    private LinearLayout? _rootView;
    private FloatingLyricCanvasView? _lyricView;
    private LinearLayout? _toolbarView;
    private TextView? _translationToggleButton;
    private Java.Lang.Runnable? _hideToolbarRunnable;

    private bool _enabled;
    private bool _locked;
    private bool _showTranslation;
    private float _fontSizeSp;
    private int _yOffsetPx;
    private bool _pendingEnableAfterPermission;
    private bool _sessionStopped;
    private bool _isAttached;
    private bool _toolbarVisible;
    private bool _screenInteractive = true;

    public event Action? StateChanged;

    internal bool IsEnabled => _enabled && HasOverlayPermission();
    internal bool IsOverlayActive => _isAttached && _screenInteractive;
    internal bool IsLocked => _locked;
    internal bool ShowTranslation => _showTranslation;
    internal float FontSizeSp => _fontSizeSp;

    private AndroidFloatingLyricService()
    {
        _prefs = Application.Context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        _enabled = _prefs?.GetBoolean(KeyEnabled, false) ?? false;
        _locked = _prefs?.GetBoolean(KeyLocked, false) ?? false;
        _showTranslation = _prefs?.GetBoolean(KeyShowTranslation, true) ?? true;
        _fontSizeSp = Math.Clamp(_prefs?.GetFloat(KeyFontSizeSp, DefaultFontSizeSp) ?? DefaultFontSizeSp, MinFontSizeSp, MaxFontSizeSp);
        _yOffsetPx = _prefs?.GetInt(KeyYOffsetPx, -1) ?? -1;
    }

    internal static bool HasOverlayPermission()
    {
        try
        {
            return Settings.CanDrawOverlays(Application.Context);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot check Android overlay permission");
            return false;
        }
    }

    internal void AttachSession(PlayerViewModel player)
    {
        RunOnMain(() =>
        {
            if (ReferenceEquals(_player, player))
            {
                _sessionStopped = false;
                SyncFromPlayer();
                UpdateOverlayAttachment();
                return;
            }

            if (_player != null)
                _player.PropertyChanged -= OnPlayerPropertyChanged;

            _player = player;
            _player.PropertyChanged += OnPlayerPropertyChanged;
            _sessionStopped = false;

            if (_enabled && !HasOverlayPermission())
            {
                _enabled = false;
                SaveBool(KeyEnabled, false);
            }

            SyncFromPlayer();
            UpdateOverlayAttachment();
            NotifyStateChanged();
        });
    }

    internal void DetachSession()
    {
        RunOnMain(() =>
        {
            if (_player != null)
            {
                _player.PropertyChanged -= OnPlayerPropertyChanged;
                _player = null;
            }
            _pendingEnableAfterPermission = false;
            DetachOverlay();
        });
    }

    internal void OnSessionActive()
    {
        RunOnMain(() =>
        {
            if (!_sessionStopped && _isAttached)
                return;
            _sessionStopped = false;
            SyncFromPlayer();
            UpdateOverlayAttachment();
        });
    }

    internal void OnSessionStopped()
    {
        RunOnMain(() =>
        {
            _sessionStopped = true;
            DetachOverlay();
        });
    }

    internal void OnHostResumed()
    {
        RunOnMain(() =>
        {
            if (_pendingEnableAfterPermission)
            {
                _pendingEnableAfterPermission = false;
                if (HasOverlayPermission())
                {
                    _enabled = true;
                    _sessionStopped = false;
                    SaveBool(KeyEnabled, true);
                    SyncFromPlayer();
                    UpdateOverlayAttachment();
                    NotifyStateChanged();
                    return;
                }
                NotifyStateChanged();
            }
            else if (_enabled && !HasOverlayPermission())
            {
                _enabled = false;
                SaveBool(KeyEnabled, false);
                DetachOverlay();
                NotifyStateChanged();
            }
        });
    }

    internal void ToggleFromSystemMedia()
    {
        RunOnMain(() =>
        {
            if (IsEnabled)
                SetEnabledInternal(false, fromBackground: true);
            else
                SetEnabledInternal(true, fromBackground: true);
        });
    }

    internal bool SetEnabled(bool enabled)
    {
        if (Looper.MyLooper() == Looper.MainLooper)
            return SetEnabledInternal(enabled, fromBackground: false);

        return Dispatcher.UIThread.Invoke(() => SetEnabledInternal(enabled, fromBackground: false));
    }

    private bool SetEnabledInternal(bool enabled, bool fromBackground)
    {
        if (!enabled)
        {
            _pendingEnableAfterPermission = false;
            var changed = _enabled;
            _enabled = false;
            SaveBool(KeyEnabled, false);
            DetachOverlay();
            if (changed)
                NotifyStateChanged();
            return false;
        }

        if (!HasOverlayPermission())
        {
            _pendingEnableAfterPermission = true;
            _enabled = false;
            SaveBool(KeyEnabled, false);
            RequestOverlayPermission(fromBackground);
            NotifyStateChanged();
            return false;
        }

        _pendingEnableAfterPermission = false;
        _sessionStopped = false;
        _enabled = true;
        SaveBool(KeyEnabled, true);
        SyncFromPlayer();
        UpdateOverlayAttachment();
        NotifyStateChanged();
        return _isAttached || _enabled;
    }

    internal void SetLocked(bool locked, bool showHintToast = false)
    {
        RunOnMain(() =>
        {
            if (_locked == locked)
                return;
            _locked = locked;
            SaveBool(KeyLocked, locked);
            if (_locked)
                SetToolbarVisible(false);
            ApplyWindowFlags();
            if (showHintToast && _locked)
                ShowToast("悬浮歌词已锁定，可在设置中解锁");
            NotifyStateChanged();
        });
    }

    internal void SetShowTranslation(bool visible)
    {
        RunOnMain(() =>
        {
            if (_showTranslation == visible)
                return;
            _showTranslation = visible;
            SaveBool(KeyShowTranslation, visible);
            _lyricView?.SetStyle(_fontSizeSp, _showTranslation);
            UpdateToolbarToggleVisual();
            NotifyStateChanged();
        });
    }

    internal void SetFontSizeSp(float fontSizeSp)
    {
        var clamped = Math.Clamp(MathF.Round(fontSizeSp), MinFontSizeSp, MaxFontSizeSp);
        RunOnMain(() =>
        {
            if (Math.Abs(_fontSizeSp - clamped) < 0.01f)
                return;
            _fontSizeSp = clamped;
            SaveFloat(KeyFontSizeSp, clamped);
            _lyricView?.SetStyle(_fontSizeSp, _showTranslation);
            NotifyStateChanged();
        });
    }

    internal void SetScreenInteractive(bool interactive)
    {
        RunOnMain(() =>
        {
            if (_screenInteractive == interactive)
                return;

            _screenInteractive = interactive;
            if (!interactive)
            {
                SetToolbarVisible(false);
            }
            else if (_isAttached)
            {
                SyncFromPlayer();
            }

            NotifyStateChanged();
        });
    }

    internal void UpdatePosition(double positionSeconds)
    {
        if (!_isAttached || !_screenInteractive || _lyricView == null)
            return;

        var posMs = double.IsFinite(positionSeconds) && positionSeconds > 0 ? positionSeconds * 1000.0 : 0.0;
        if (Looper.MyLooper() == Looper.MainLooper)
            _lyricView.UpdatePositionMs(posMs);
        else
            _mainHandler.Post(() =>
            {
                if (_screenInteractive)
                    _lyricView?.UpdatePositionMs(posMs);
            });
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(PlayerViewModel.CurrentLyricLine) or
            nameof(PlayerViewModel.DisplayedPlayingSong) or
            nameof(PlayerViewModel.IsPlayingAudio)))
            return;

        RunOnMain(SyncFromPlayer);
    }

    private void SyncFromPlayer()
    {
        if (!_screenInteractive || _lyricView == null)
            return;
        var player = _player;
        var song = player?.DisplayedPlayingSong;
        var line = player?.CurrentLyricLine;
        var playing = player?.IsPlayingAudio == true;
        var posSeconds = player?.CurrentPlaybackPositionSeconds ?? 0;
        var posMs = posSeconds > 0 && double.IsFinite(posSeconds)
            ? posSeconds * 1000.0
            : 0.0;
        _lyricView.UpdateContent(line, song, playing, posMs);
    }

    private void UpdateOverlayAttachment()
    {
        if (_enabled && !_sessionStopped && _player != null && HasOverlayPermission())
            AttachOverlay();
        else
            DetachOverlay();
    }

    private void AttachOverlay()
    {
        if (_isAttached)
        {
            SyncFromPlayer();
            return;
        }

        var context = Application.Context;
        try
        {
            _windowManager ??= context.GetSystemService(Context.WindowService)?.JavaCast<IWindowManager>();
            if (_windowManager == null)
                return;

            EnsureViews(context);
            var screenHeight = GetScreenHeightPx(context);
            var initialY = _yOffsetPx >= 0
                ? ClampY(_yOffsetPx, screenHeight)
                : Math.Max(Dp(context, 44), (int)(screenHeight * 0.12f));

            var windowType = OperatingSystem.IsAndroidVersionAtLeast(26)
                ? WindowManagerTypes.ApplicationOverlay
                : GetLegacyOverlayType();

            _layoutParams = new WindowManagerLayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent,
                windowType,
                BuildWindowFlags(),
                Format.Translucent)
            {
                Gravity = GravityFlags.Top | GravityFlags.CenterHorizontal,
                X = 0,
                Y = initialY
            };

            SyncFromPlayer();
            _windowManager.AddView(_rootView!, _layoutParams);
            _isAttached = true;
            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Cannot attach Android floating lyric overlay");
            _isAttached = false;
            _enabled = false;
            SaveBool(KeyEnabled, false);
            NotifyStateChanged();
        }
    }

    private void DetachOverlay()
    {
        CancelToolbarAutoHide();
        _toolbarVisible = false;
        if (_toolbarView != null)
            _toolbarView.Visibility = ViewStates.Gone;

        if (!_isAttached || _windowManager == null || _rootView == null)
        {
            _isAttached = false;
            return;
        }

        try
        {
            _windowManager.RemoveViewImmediate(_rootView);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot remove Android floating lyric overlay");
        }
        finally
        {
            var wasAttached = _isAttached;
            _isAttached = false;
            if (wasAttached)
                NotifyStateChanged();
        }
    }

    private void EnsureViews(Context context)
    {
        if (_rootView != null)
            return;

        var root = new LinearLayout(context)
        {
            Orientation = Orientation.Vertical
        };
        root.SetGravity(GravityFlags.CenterHorizontal);
        root.SetClipChildren(false);
        root.SetClipToPadding(false);

        var lyricView = new FloatingLyricCanvasView(context, OnDragDeltaY, OnDragStateChanged, OnLyricTapped, OnOverlaySizeChanged);
        lyricView.SetStyle(_fontSizeSp, _showTranslation);
        root.AddView(lyricView, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));

        var toolbar = BuildToolbar(context);
        var toolbarParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(context, 4)
        };
        toolbar.Visibility = ViewStates.Gone;
        root.AddView(toolbar, toolbarParams);

        _rootView = root;
        _lyricView = lyricView;
        _toolbarView = toolbar;
        UpdateToolbarToggleVisual();
    }

    private LinearLayout BuildToolbar(Context context)
    {
        var bar = new LinearLayout(context)
        {
            Orientation = Orientation.Horizontal
        };
        bar.SetGravity(GravityFlags.CenterVertical);
        var hPad = Dp(context, 8);
        var vPad = Dp(context, 4);
        bar.SetPadding(hPad, vPad, hPad, vPad);

        var bg = new GradientDrawable();
        bg.SetShape(ShapeType.Rectangle);
        bg.SetCornerRadius(Dp(context, 18));
        bg.SetColor(AndroidColor.Argb(215, 22, 24, 32));
        bg.SetStroke(Math.Max(1, Dp(context, 1)), AndroidColor.Argb(64, 255, 255, 255));
        bar.Background = bg;

        bar.AddView(CreateToolbarButton(context, "A-", () =>
        {
            SetFontSizeSp(_fontSizeSp - 2f);
            ScheduleToolbarAutoHide();
        }));
        bar.AddView(CreateToolbarButton(context, "A+", () =>
        {
            SetFontSizeSp(_fontSizeSp + 2f);
            ScheduleToolbarAutoHide();
        }));
        _translationToggleButton = CreateToolbarButton(context, "译", () =>
        {
            SetShowTranslation(!_showTranslation);
            ScheduleToolbarAutoHide();
        });
        bar.AddView(_translationToggleButton);
        bar.AddView(CreateToolbarButton(context, "锁定", () => SetLocked(true, showHintToast: true)));
        bar.AddView(CreateToolbarButton(context, "关闭", () => SetEnabledInternal(false, fromBackground: false)));

        return bar;
    }

    private static TextView CreateToolbarButton(Context context, string text, Action onClick)
    {
        var btn = new TextView(context)
        {
            Text = text,
            Clickable = true,
            Focusable = false,
            Gravity = GravityFlags.Center
        };
        btn.SetTextSize(ComplexUnitType.Sp, 12.5f);
        btn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        btn.SetTextColor(AndroidColor.Argb(245, 255, 255, 255));
        var hPad = Dp(context, 10);
        var vPad = Dp(context, 5);
        btn.SetPadding(hPad, vPad, hPad, vPad);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void UpdateToolbarToggleVisual()
    {
        if (_translationToggleButton == null)
            return;
        _translationToggleButton.SetTextColor(_showTranslation
            ? AndroidColor.Rgb(77, 216, 255)
            : AndroidColor.Argb(150, 255, 255, 255));
    }

    private void OnDragDeltaY(int deltaY)
    {
        if (!_isAttached || _locked || _windowManager == null || _rootView == null || _layoutParams == null)
            return;

        var screenHeight = GetScreenHeightPx(Application.Context);
        var nextY = ClampY(_layoutParams.Y + deltaY, screenHeight);
        if (nextY == _layoutParams.Y)
            return;

        _layoutParams.Y = nextY;
        try
        {
            _windowManager.UpdateViewLayout(_rootView, _layoutParams);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot move Android floating lyric overlay");
        }
    }

    private void OnDragStateChanged(bool dragging)
    {
        if (dragging)
        {
            SetToolbarVisible(false);
        }
        else if (_layoutParams != null)
        {
            _yOffsetPx = _layoutParams.Y;
            SaveInt(KeyYOffsetPx, _yOffsetPx);
        }
    }

    private void OnOverlaySizeChanged()
    {
        if (!_isAttached || _windowManager == null || _rootView == null || _layoutParams == null)
            return;

        var screenHeight = GetScreenHeightPx(Application.Context);
        var clampedY = ClampY(_layoutParams.Y, screenHeight);
        if (clampedY == _layoutParams.Y)
            return;

        _layoutParams.Y = clampedY;
        try
        {
            _windowManager.UpdateViewLayout(_rootView, _layoutParams);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot clamp Android floating lyric overlay position");
        }
    }

    private void OnLyricTapped()
    {
        if (_locked)
            return;
        SetToolbarVisible(!_toolbarVisible);
    }

    private void SetToolbarVisible(bool visible)
    {
        _toolbarVisible = visible;
        CancelToolbarAutoHide();
        if (_toolbarView != null)
            _toolbarView.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
        _lyricView?.SetHighlightBackdrop(visible);
        if (visible)
            ScheduleToolbarAutoHide();
    }

    private void ScheduleToolbarAutoHide()
    {
        CancelToolbarAutoHide();
        _hideToolbarRunnable = new Java.Lang.Runnable(() => SetToolbarVisible(false));
        _mainHandler.PostDelayed(_hideToolbarRunnable, ToolbarAutoHideMs);
    }

    private void CancelToolbarAutoHide()
    {
        if (_hideToolbarRunnable == null)
            return;
        _mainHandler.RemoveCallbacks(_hideToolbarRunnable);
        _hideToolbarRunnable.Dispose();
        _hideToolbarRunnable = null;
    }

    private WindowManagerFlags BuildWindowFlags()
    {
        var flags = WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen;
        if (_locked)
            flags |= WindowManagerFlags.NotTouchable;
        return flags;
    }

    private void ApplyWindowFlags()
    {
        if (!_isAttached || _windowManager == null || _rootView == null || _layoutParams == null)
            return;

        _layoutParams.Flags = BuildWindowFlags();
        try
        {
            _windowManager.UpdateViewLayout(_rootView, _layoutParams);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot update Android floating lyric flags");
        }
    }

    private void RequestOverlayPermission(bool fromBackground)
    {
        var context = Application.Context;
        var activity = AndroidPlatformServices.Instance.CurrentActivity;
        ShowToast(fromBackground
            ? "请先开启「显示在其他应用上层」悬浮窗权限"
            : "请开启「显示在其他应用上层」权限后返回");

        try
        {
            using var intent = new Intent(Settings.ActionManageOverlayPermission,
                AndroidUri.Parse($"package:{context.PackageName}"));
            if (activity is { IsFinishing: false, IsDestroyed: false })
            {
                activity.StartActivity(intent);
            }
            else
            {
                intent.AddFlags(ActivityFlags.NewTask);
                context.StartActivity(intent);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Cannot open Android overlay permission settings");
        }
    }

    private static void ShowToast(string message)
    {
        try
        {
            Toast.MakeText(Application.Context, message, ToastLength.Short)?.Show();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot show floating lyric toast");
        }
    }

    private int ClampY(int y, int screenHeight)
    {
        var context = Application.Context;
        var minY = Dp(context, 28);
        var estimatedHeight = _rootView is { Height: > 0 } view ? view.Height : Dp(context, 72);
        var maxY = Math.Max(minY, screenHeight - estimatedHeight - Dp(context, 24));
        return Math.Clamp(y, minY, maxY);
    }

    private int GetScreenHeightPx(Context context)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && _windowManager != null)
                return _windowManager.CurrentWindowMetrics.Bounds.Height();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot query CurrentWindowMetrics height");
        }
        return context.Resources?.DisplayMetrics?.HeightPixels ?? 2400;
    }

    private void NotifyStateChanged() => StateChanged?.Invoke();

    private void RunOnMain(Action action)
    {
        if (Looper.MyLooper() == Looper.MainLooper)
            action();
        else
            _mainHandler.Post(action);
    }

    private void SaveBool(string key, bool value) => _prefs?.Edit()?.PutBoolean(key, value)?.Apply();
    private void SaveFloat(string key, float value) => _prefs?.Edit()?.PutFloat(key, value)?.Apply();
    private void SaveInt(string key, int value) => _prefs?.Edit()?.PutInt(key, value)?.Apply();

    private static int Dp(Context context, float dp)
    {
        var density = context.Resources?.DisplayMetrics?.Density ?? 3f;
        return (int)MathF.Round(dp * density);
    }

#pragma warning disable CA1422
    private static WindowManagerTypes GetLegacyOverlayType() => WindowManagerTypes.Phone;
#pragma warning restore CA1422

    private sealed class FloatingLyricCanvasView : AndroidView
    {
        private readonly Action<int> _onDragDeltaY;
        private readonly Action<bool> _onDragStateChanged;
        private readonly Action _onTap;
        private readonly Action _onSizeChanged;
        private readonly float _density;
        private readonly int _touchSlop;

        private readonly Paint _mainStrokePaint;
        private readonly Paint _mainUnsungPaint;
        private readonly Paint _mainSungPaint;
        private readonly Paint _subStrokePaint;
        private readonly Paint _subFillPaint;
        private readonly Paint _backdropPaint;
        private readonly RectF _backdropRect = new();

        private LyricLineViewModel? _line;
        private string _mainText = "KaMusic 悬浮歌词";
        private string _subText = string.Empty;
        private bool _isPlaying;
        private bool _isKrcWordLevel;
        private double _positionMs;
        private float _mainTotalWidth;
        private float _subTotalWidth;
        private float[] _wordEndOffsets = [];
        private float _lastSweepPx = -1f;
        private float _fontSizeSp = DefaultFontSizeSp;
        private bool _showTranslation = true;
        private bool _dragging;
        private bool _highlightBackdrop;
        private float _downRawY;
        private float _lastRawY;
        private bool _hasTwoLines;

        public FloatingLyricCanvasView(Context context, Action<int> onDragDeltaY, Action<bool> onDragStateChanged, Action onTap, Action onSizeChanged)
            : base(context)
        {
            _onDragDeltaY = onDragDeltaY;
            _onDragStateChanged = onDragStateChanged;
            _onTap = onTap;
            _onSizeChanged = onSizeChanged;
            var metrics = context.Resources?.DisplayMetrics;
            _density = metrics?.Density ?? 3f;
            _touchSlop = ViewConfiguration.Get(context)?.ScaledTouchSlop ?? (int)(8 * _density);

            _mainStrokePaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = AndroidColor.Argb(218, 0, 0, 0),
                StrokeJoin = Paint.Join.Round,
                StrokeCap = Paint.Cap.Round
            };
            _mainStrokePaint.SetStyle(Paint.Style.Stroke);
            _mainStrokePaint.SetTypeface(Typeface.DefaultBold);

            _mainUnsungPaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = AndroidColor.White
            };
            _mainUnsungPaint.SetStyle(Paint.Style.Fill);
            _mainUnsungPaint.SetTypeface(Typeface.DefaultBold);

            _mainSungPaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = AndroidColor.Rgb(77, 216, 255)
            };
            _mainSungPaint.SetStyle(Paint.Style.Fill);
            _mainSungPaint.SetTypeface(Typeface.DefaultBold);

            _subStrokePaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = AndroidColor.Argb(205, 0, 0, 0),
                StrokeJoin = Paint.Join.Round,
                StrokeCap = Paint.Cap.Round
            };
            _subStrokePaint.SetStyle(Paint.Style.Stroke);
            _subStrokePaint.SetTypeface(Typeface.Default);

            _subFillPaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = AndroidColor.Argb(238, 240, 247, 255)
            };
            _subFillPaint.SetStyle(Paint.Style.Fill);
            _subFillPaint.SetTypeface(Typeface.Default);

            _backdropPaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = AndroidColor.Argb(135, 18, 20, 28)
            };
            _backdropPaint.SetStyle(Paint.Style.Fill);

            ApplyPaintSizes();
        }

        internal void SetStyle(float fontSizeSp, bool showTranslation)
        {
            _fontSizeSp = fontSizeSp;
            _showTranslation = showTranslation;
            _subText = _showTranslation && _line != null && !string.IsNullOrWhiteSpace(_line.Translation)
                ? _line.Translation.Trim()
                : string.Empty;
            _hasTwoLines = !string.IsNullOrEmpty(_subText);
            ApplyPaintSizes();
            RebuildTextMetrics();
            RequestLayout();
            Invalidate();
        }

        internal void SetHighlightBackdrop(bool active)
        {
            if (_highlightBackdrop == active)
                return;
            _highlightBackdrop = active;
            Invalidate();
        }

        internal void UpdateContent(LyricLineViewModel? line, SongItem? song, bool isPlaying, double positionMs)
        {
            var lineChanged = !ReferenceEquals(_line, line);
            var nextMain = ResolveMainText(line, song);
            var nextSub = _showTranslation && line != null && !string.IsNullOrWhiteSpace(line.Translation)
                ? line.Translation.Trim()
                : string.Empty;
            var textChanged = lineChanged || _mainText != nextMain || _subText != nextSub;
            var playingChanged = _isPlaying != isPlaying;

            _line = line;
            _mainText = nextMain;
            _subText = nextSub;
            _isPlaying = isPlaying;
            _positionMs = positionMs;
            _isKrcWordLevel = line is { IsKrcWordLevel: true, Words.Count: > 0 };

            if (textChanged)
            {
                RebuildTextMetrics();
                var twoLines = !string.IsNullOrEmpty(_subText);
                if (twoLines != _hasTwoLines)
                {
                    _hasTwoLines = twoLines;
                    RequestLayout();
                }
            }

            if (textChanged || playingChanged)
            {
                _lastSweepPx = ComputeSweepPx(positionMs);
                Invalidate();
            }
            else
            {
                UpdatePositionMs(positionMs);
            }
        }

        internal void UpdatePositionMs(double positionMs)
        {
            _positionMs = positionMs;
            if (!_isKrcWordLevel && _mainTotalWidth <= Math.Max(1f, Width - 32f * _density))
                return;

            var sweep = ComputeSweepPx(positionMs);
            if (MathF.Abs(sweep - _lastSweepPx) >= 0.6f)
            {
                _lastSweepPx = sweep;
                Invalidate();
            }
        }

        private static string ResolveMainText(LyricLineViewModel? line, SongItem? song)
        {
            if (line != null && !string.IsNullOrWhiteSpace(line.Content))
                return line.IsKrcWordLevel && line.Words.Count > 0 ? line.Content : line.Content.Trim();
            if (song != null)
            {
                return string.IsNullOrWhiteSpace(song.Singer)
                    ? song.DisplayTitle
                    : $"{song.DisplayTitle} - {song.Singer}";
            }
            return "KaMusic 悬浮歌词";
        }

        private float SpToPx(float sp)
        {
            var metrics = Resources?.DisplayMetrics;
            return metrics != null
                ? TypedValue.ApplyDimension(ComplexUnitType.Sp, sp, metrics)
                : sp * _density;
        }

        private void ApplyPaintSizes()
        {
            var mainPx = SpToPx(_fontSizeSp);
            var subPx = MathF.Max(SpToPx(11f), mainPx * 0.72f);

            _mainStrokePaint.TextSize = mainPx;
            _mainUnsungPaint.TextSize = mainPx;
            _mainSungPaint.TextSize = mainPx;
            _mainStrokePaint.StrokeWidth = MathF.Max(3.2f * _density, mainPx * 0.16f);

            _subStrokePaint.TextSize = subPx;
            _subFillPaint.TextSize = subPx;
            _subStrokePaint.StrokeWidth = MathF.Max(2.4f * _density, subPx * 0.15f);
        }

        private void RebuildTextMetrics()
        {
            _mainTotalWidth = string.IsNullOrEmpty(_mainText) ? 0f : _mainUnsungPaint.MeasureText(_mainText);
            _subTotalWidth = string.IsNullOrEmpty(_subText) ? 0f : _subFillPaint.MeasureText(_subText);

            if (_line is { IsKrcWordLevel: true, Words.Count: > 0 } line && !string.IsNullOrEmpty(_mainText))
            {
                var count = line.Words.Count;
                _wordEndOffsets = new float[count];
                var charIndex = 0;
                for (var i = 0; i < count; i++)
                {
                    charIndex += line.Words[i].Text.Length;
                    var clamped = Math.Min(charIndex, _mainText.Length);
                    _wordEndOffsets[i] = clamped > 0 ? _mainUnsungPaint.MeasureText(_mainText, 0, clamped) : 0f;
                }
            }
            else
            {
                _wordEndOffsets = [];
            }

            _lastSweepPx = ComputeSweepPx(_positionMs);
        }

        private float ComputeSweepPx(double positionMs)
        {
            if (_mainTotalWidth <= 0f)
                return 0f;

            if (_line is { IsKrcWordLevel: true, Words.Count: > 0 } line && _wordEndOffsets.Length == line.Words.Count)
            {
                var prevOffset = 0f;
                for (var i = 0; i < line.Words.Count; i++)
                {
                    var word = line.Words[i];
                    var endOffset = _wordEndOffsets[i];
                    if (positionMs < word.StartTime)
                        return prevOffset;

                    var endTime = word.StartTime + word.Duration;
                    if (word.Duration <= 0 || positionMs >= endTime)
                    {
                        prevOffset = endOffset;
                        continue;
                    }

                    var ratio = (float)Math.Clamp((positionMs - word.StartTime) / word.Duration, 0.0, 1.0);
                    return prevOffset + (endOffset - prevOffset) * ratio;
                }
                return _mainTotalWidth;
            }

            if (_line is { Duration: > 0 } lrc)
            {
                var ratio = (float)Math.Clamp((positionMs - lrc.StartTime) / lrc.Duration, 0.0, 1.0);
                return _mainTotalWidth * ratio;
            }

            return 0f;
        }

        protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
        {
            base.OnSizeChanged(w, h, oldw, oldh);
            if (w != oldw || h != oldh)
                Post(_onSizeChanged);
        }

        protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
        {
            var width = MeasureSpec.GetMode(widthMeasureSpec) == MeasureSpecMode.Unspecified
                ? Resources?.DisplayMetrics?.WidthPixels ?? 1080
                : MeasureSpec.GetSize(widthMeasureSpec);
            var mainFm = _mainUnsungPaint.GetFontMetrics()!;
            var mainHeight = mainFm.Bottom - mainFm.Top;
            var vPad = 8f * _density;
            var totalHeight = vPad * 2f + mainHeight;

            if (!string.IsNullOrEmpty(_subText))
            {
                var subFm = _subFillPaint.GetFontMetrics()!;
                totalHeight += 3f * _density + (subFm.Bottom - subFm.Top);
            }

            SetMeasuredDimension(width, (int)MathF.Ceiling(totalHeight));
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            if (Width <= 0 || Height <= 0)
                return;

            var hPad = 14f * _density;
            var vPad = 8f * _density;

            if (_dragging || _highlightBackdrop)
            {
                _backdropRect.Set(hPad * 0.5f, 2f * _density, Width - hPad * 0.5f, Height - 2f * _density);
                canvas.DrawRoundRect(_backdropRect, 14f * _density, 14f * _density, _backdropPaint);
            }

            var availW = MathF.Max(1f, Width - hPad * 2f);
            var alpha = _isPlaying || _line == null ? 255 : 185;
            _mainStrokePaint.Alpha = _isPlaying || _line == null ? 218 : 165;
            _mainUnsungPaint.Alpha = alpha;
            _mainSungPaint.Alpha = alpha;
            _subStrokePaint.Alpha = _isPlaying ? 205 : 155;
            _subFillPaint.Alpha = _isPlaying ? 238 : 175;

            var mainFm = _mainUnsungPaint.GetFontMetrics()!;
            var mainBaseline = vPad - mainFm.Top;
            var sweepPx = _lastSweepPx >= 0f ? _lastSweepPx : ComputeSweepPx(_positionMs);

            var mainX = _mainTotalWidth <= availW
                ? (Width - _mainTotalWidth) * 0.5f
                : hPad - Math.Clamp(sweepPx - availW * 0.45f, 0f, _mainTotalWidth - availW);

            canvas.Save();
            canvas.ClipRect(hPad * 0.5f, 0f, Width - hPad * 0.5f, Height);

            if (!string.IsNullOrEmpty(_mainText))
            {
                canvas.DrawText(_mainText, mainX, mainBaseline, _mainStrokePaint);
                canvas.DrawText(_mainText, mainX, mainBaseline, _mainUnsungPaint);

                if (_isKrcWordLevel && sweepPx > 0.5f)
                {
                    canvas.Save();
                    canvas.ClipRect(mainX - 2f * _density, 0f, mainX + sweepPx, mainBaseline + mainFm.Bottom + 4f * _density);
                    canvas.DrawText(_mainText, mainX, mainBaseline, _mainSungPaint);
                    canvas.Restore();
                }
            }

            if (!string.IsNullOrEmpty(_subText))
            {
                var subFm = _subFillPaint.GetFontMetrics()!;
                var subBaseline = vPad + (mainFm.Bottom - mainFm.Top) + 3f * _density - subFm.Top;
                float subX;
                if (_subTotalWidth <= availW)
                {
                    subX = (Width - _subTotalWidth) * 0.5f;
                }
                else
                {
                    var progress = _mainTotalWidth > 0f ? Math.Clamp(sweepPx / _mainTotalWidth, 0f, 1f) : 0f;
                    var scroll = Math.Clamp(_subTotalWidth * progress - availW * 0.45f, 0f, _subTotalWidth - availW);
                    subX = hPad - scroll;
                }

                canvas.DrawText(_subText, subX, subBaseline, _subStrokePaint);
                canvas.DrawText(_subText, subX, subBaseline, _subFillPaint);
            }

            canvas.Restore();
        }

        public override bool OnTouchEvent(MotionEvent? e)
        {
            if (e == null)
                return false;

            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    _downRawY = e.RawY;
                    _lastRawY = e.RawY;
                    _dragging = false;
                    return true;

                case MotionEventActions.Move:
                    var dy = e.RawY - _lastRawY;
                    if (!_dragging && MathF.Abs(e.RawY - _downRawY) > _touchSlop)
                    {
                        _dragging = true;
                        _onDragStateChanged(true);
                        Invalidate();
                    }
                    if (_dragging)
                    {
                        var deltaInt = (int)MathF.Round(dy);
                        if (deltaInt != 0)
                        {
                            _lastRawY += deltaInt;
                            _onDragDeltaY(deltaInt);
                        }
                    }
                    return true;

                case MotionEventActions.Up:
                    if (_dragging)
                    {
                        _dragging = false;
                        _onDragStateChanged(false);
                        Invalidate();
                    }
                    else
                    {
                        _onTap();
                    }
                    return true;

                case MotionEventActions.Cancel:
                    if (_dragging)
                    {
                        _dragging = false;
                        _onDragStateChanged(false);
                        Invalidate();
                    }
                    return true;

                default:
                    return base.OnTouchEvent(e);
            }
        }
    }
}
