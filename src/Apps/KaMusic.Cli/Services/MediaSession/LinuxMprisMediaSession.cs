#if KUGOU_LINUX
using System.Security.Cryptography;
using System.Text;
using ATL;
using KaMusic.Cli.Models;
using KaMusic.Cli.Tui;
using Tmds.DBus.Protocol;

namespace KaMusic.Cli.Services.MediaSession;

// Linux MPRIS2 D-Bus 媒体控制集成：支持系统媒体键/playerctl 双向控制，并通过 xesam:asText 暴露标准 LRC 歌词。
internal sealed class LinuxMprisMediaSession(
    TerminalPlaybackService playback,
    UiDispatcher dispatcher) : ITerminalMediaSession, IPathMethodHandler
{
    private const string BusName = "org.mpris.MediaPlayer2.KaMusicCli";
    private const string MediaObjectPath = "/org/mpris/MediaPlayer2";
    private const string RootInterface = "org.mpris.MediaPlayer2";
    private const string PlayerInterface = "org.mpris.MediaPlayer2.Player";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string IntrospectableInterface = "org.freedesktop.DBus.Introspectable";
    private const string ErrorPrefix = "org.freedesktop.DBus.Error.";

    private readonly string _artworkCacheDirectory = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "kugou",
        "cli-media-session-artwork");

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Lock _stateLock = new();

    private DBusConnection? _connection;
    private Task? _initTask;
    private TerminalSongItem? _currentSong;
    private string _currentTrackIdentity = "";
    private ObjectPath _currentTrackPath;
    private string? _artUrl;
    private string? _lyricsLrc;
    private int _artworkVersion;
    private int _disposeState;
    private bool _isInitialized;
    private bool _isPlaying;
    private bool _isStopped = true;
    private bool _isShuffle;
    private bool _isRepeatOne;
    private double _volume = 0.8;
    private double _playbackSpeed = 1.0;
    private double _positionSeconds;
    private double _durationSeconds;

    public bool IsSupported => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"));
    public string Path => MediaObjectPath;
    public bool HandlesChildPaths => false;

    public void Start()
    {
        if (Volatile.Read(ref _disposeState) != 0 || _initTask != null || !IsSupported)
            return;

        _initTask = InitializeAsync(_lifetimeCts.Token);
    }

    public void SyncSnapshot(PlaybackStateSnapshot snapshot, string? formattedLrcLyrics = null)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        var song = snapshot.CurrentSong;
        var identity = song?.PlaybackIdentity ?? "";
        var changed = new List<string>(8);
        string? coverToResolve = null;

        lock (_stateLock)
        {
            var trackChanged = !string.Equals(_currentTrackIdentity, identity, StringComparison.Ordinal);
            if (trackChanged)
            {
                _currentSong = song;
                _currentTrackIdentity = identity;
                _currentTrackPath = CreateTrackPath(song);
                _artUrl = null;
                _lyricsLrc = formattedLrcLyrics;
                coverToResolve = song?.Cover;
                changed.Add("Metadata");
                changed.Add("CanGoNext");
                changed.Add("CanGoPrevious");
                changed.Add("CanPlay");
                changed.Add("CanPause");
            }
            else if (!string.Equals(_lyricsLrc, formattedLrcLyrics, StringComparison.Ordinal))
            {
                _lyricsLrc = formattedLrcLyrics;
                changed.Add("Metadata");
            }

            var prevStatus = GetPlaybackStatusLocked();
            _isPlaying = snapshot.IsPlaying;
            _isStopped = song == null || (!snapshot.IsPlaying && !snapshot.IsPaused);
            if (prevStatus != GetPlaybackStatusLocked())
                changed.Add("PlaybackStatus");

            var nextDuration = NormalizeSeconds(snapshot.Duration.TotalSeconds);
            var prevCanSeek = CanSeekLocked();
            if (Math.Abs(_durationSeconds - nextDuration) >= 0.5)
            {
                _durationSeconds = nextDuration;
                if (!changed.Contains("Metadata"))
                    changed.Add("Metadata");
            }

            _positionSeconds = NormalizeSeconds(snapshot.Position.TotalSeconds);
            if (prevCanSeek != CanSeekLocked())
                changed.Add("CanSeek");

            if (Math.Abs(_volume - snapshot.Volume) >= 0.005)
            {
                _volume = Math.Clamp(snapshot.Volume, 0.0, 1.0);
                changed.Add("Volume");
            }

            if (_isShuffle != snapshot.IsShuffle)
            {
                _isShuffle = snapshot.IsShuffle;
                changed.Add("Shuffle");
            }

            if (_isRepeatOne != snapshot.IsRepeatOne)
            {
                _isRepeatOne = snapshot.IsRepeatOne;
                changed.Add("LoopStatus");
            }

            if (Math.Abs(_playbackSpeed - snapshot.PlaybackSpeed) >= 0.01)
            {
                _playbackSpeed = Math.Clamp(snapshot.PlaybackSpeed, 0.5, 2.0);
                changed.Add("Rate");
            }
        }

        if (coverToResolve != null)
            _ = ResolveArtworkInBackgroundAsync(coverToResolve, Interlocked.Increment(ref _artworkVersion));

        if (changed.Count > 0)
            EmitPlayerPropertiesChanged(changed);
    }

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        var request = context.Request;
        try
        {
            switch (request.InterfaceAsString)
            {
                case RootInterface:
                    HandleRootMethod(context);
                    break;
                case PlayerInterface:
                    HandlePlayerMethod(context);
                    break;
                case PropertiesInterface:
                    HandlePropertiesMethod(context);
                    break;
                case IntrospectableInterface when request.MemberAsString == "Introspect":
                    ReplyString(context, IntrospectionXml);
                    break;
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
        }
        catch (Exception ex)
        {
            CliLog.Warn("Mpris", "处理 Linux MPRIS 调用失败", ex);
            if (!context.ReplySent)
                context.ReplyError($"{ErrorPrefix}Failed", "The media player could not process the request.");
        }

        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        try
        {
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        DBusConnection? conn;
        lock (_stateLock)
        {
            _isInitialized = false;
            conn = _connection;
            _connection = null;
        }

        DisposeConnection(conn);
        _ = CleanupAsync(_initTask ?? Task.CompletedTask);
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        DBusConnection? connection = null;
        var lockTaken = false;
        try
        {
            await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockTaken = true;
            if (_isInitialized || cancellationToken.IsCancellationRequested)
                return;

            var address = DBusAddress.Session;
            if (address == null)
                return;

            connection = new DBusConnection(address);
            await connection.ConnectAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            connection.AddMethodHandler(this);
            var acquired = await connection.TryRequestNameAsync(BusName, RequestNameOptions.None).ConfigureAwait(false);
            if (!acquired)
            {
                var fallbackName = $"{BusName}.instance{Environment.ProcessId}";
                acquired = await connection.TryRequestNameAsync(fallbackName, RequestNameOptions.None).ConfigureAwait(false);
                if (!acquired)
                {
                    CliLog.Warn("Mpris", $"无法申请 D-Bus 名称 {BusName}，Linux MPRIS 未启用");
                    return;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposeState) != 0)
                    return;

                _connection = connection;
                connection = null;
                _isInitialized = true;
            }

            EmitPlayerPropertiesChanged(
                ["PlaybackStatus", "Metadata", "CanPlay", "CanPause", "CanSeek", "Volume", "LoopStatus", "Shuffle", "Rate"]);
            CliLog.Info("Mpris", "Linux MPRIS 媒体控制已启用");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CliLog.Warn("Mpris", "Linux MPRIS 初始化失败", ex);
        }
        finally
        {
            DisposeConnection(connection);
            if (lockTaken)
                _initLock.Release();
        }
    }

    private async Task ResolveArtworkInBackgroundAsync(string cover, int version)
    {
        try
        {
            var resolved = await ResolveArtworkUrlAsync(cover).ConfigureAwait(false);
            if (Volatile.Read(ref _disposeState) != 0 || version != Volatile.Read(ref _artworkVersion))
                return;

            lock (_stateLock)
                _artUrl = resolved;

            EmitPlayerPropertiesChanged(["Metadata"]);
        }
        catch (Exception ex)
        {
            CliLog.Warn("Mpris", "解析 MPRIS 专辑封面失败", ex);
        }
    }

    private async Task<string?> ResolveArtworkUrlAsync(string cover)
    {
        if (string.IsNullOrWhiteSpace(cover))
            return null;

        if (TerminalLocalMusicService.TryParseEmbeddedCoverSource(cover, out var audioPath) && File.Exists(audioPath))
        {
            return await Task.Run(() =>
            {
                var track = new Track(audioPath);
                if (track.EmbeddedPictures.Count == 0)
                    return null;

                var pic = track.EmbeddedPictures[0];
                if (pic.PictureData is not { Length: > 0 })
                    return null;

                Directory.CreateDirectory(_artworkCacheDirectory);
                var ext = pic.MimeType?.Contains("png", StringComparison.OrdinalIgnoreCase) == true ? ".png" : ".jpg";
                var cachePath = System.IO.Path.Combine(_artworkCacheDirectory, $"{GetStableHash(audioPath)}{ext}");
                File.WriteAllBytes(cachePath, pic.PictureData);
                return new Uri(cachePath).AbsoluteUri;
            }).ConfigureAwait(false);
        }

        if (Uri.TryCreate(cover, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "file")
            return uri.AbsoluteUri;

        return File.Exists(cover) ? new Uri(System.IO.Path.GetFullPath(cover)).AbsoluteUri : null;
    }

    private void HandleRootMethod(MethodContext context)
    {
        switch (context.Request.MemberAsString)
        {
            case "Raise":
            case "Quit":
                ReplyEmpty(context);
                break;
            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }

    private void HandlePlayerMethod(MethodContext context)
    {
        switch (context.Request.MemberAsString)
        {
            case "Next":
                dispatcher.Post(() => _ = playback.PlayNextAsync());
                ReplyEmpty(context);
                break;
            case "Previous":
                dispatcher.Post(() => _ = playback.PlayPreviousAsync());
                ReplyEmpty(context);
                break;
            case "Pause":
                dispatcher.Post(playback.Pause);
                ReplyEmpty(context);
                break;
            case "Play":
                dispatcher.Post(playback.Play);
                ReplyEmpty(context);
                break;
            case "PlayPause":
                dispatcher.Post(playback.TogglePlayPause);
                ReplyEmpty(context);
                break;
            case "Stop":
                dispatcher.Post(playback.Stop);
                ReplyEmpty(context);
                break;
            case "Seek":
                var offsetUs = context.Request.GetBodyReader().ReadInt64();
                dispatcher.Post(() => playback.SeekRelative(TimeSpan.FromMilliseconds(offsetUs / 1000.0)));
                ReplyEmpty(context);
                break;
            case "SetPosition":
                var reader = context.Request.GetBodyReader();
                var trackId = reader.ReadObjectPath();
                var posUs = reader.ReadInt64();
                bool matches;
                lock (_stateLock)
                    matches = CanSeekLocked() && trackId.Equals(_currentTrackPath) && posUs >= 0;
                if (matches)
                {
                    var seconds = posUs / 1_000_000d;
                    dispatcher.Post(() => playback.SeekTo(TimeSpan.FromSeconds(seconds)));
                    EmitSeeked(seconds);
                }

                ReplyEmpty(context);
                break;
            case "OpenUri":
                ReplyEmpty(context);
                break;
            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }

    private void HandlePropertiesMethod(MethodContext context)
    {
        var reader = context.Request.GetBodyReader();
        switch (context.Request.MemberAsString)
        {
            case "Get":
                GetProperty(context, reader.ReadString(), reader.ReadString());
                break;
            case "GetAll":
                GetAllProperties(context, reader.ReadString());
                break;
            case "Set":
                SetProperty(context, reader.ReadString(), reader.ReadString(), reader.ReadVariantValue());
                break;
            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }

    private void SetProperty(MethodContext context, string interfaceName, string propertyName, VariantValue value)
    {
        if (!IsKnownInterface(interfaceName))
        {
            context.ReplyError($"{ErrorPrefix}UnknownInterface", $"Interface '{interfaceName}' is not available.");
            return;
        }

        if (!IsKnownProperty(interfaceName, propertyName))
        {
            context.ReplyError($"{ErrorPrefix}UnknownProperty", $"Property '{propertyName}' is not available.");
            return;
        }

        if (interfaceName == PlayerInterface)
        {
            switch (propertyName)
            {
                case "Volume":
                    var volume = (float)Math.Clamp(value.GetDouble(), 0, 1);
                    dispatcher.Post(() => playback.SetVolume(volume));
                    ReplyEmpty(context);
                    return;
                case "Shuffle":
                    var shuffle = value.GetBool();
                    dispatcher.Post(() => playback.SetShuffle(shuffle));
                    ReplyEmpty(context);
                    return;
                case "LoopStatus":
                    var loopStatus = value.GetString();
                    if (loopStatus is not ("None" or "Track" or "Playlist"))
                    {
                        context.ReplyError($"{ErrorPrefix}InvalidArgs", $"Unsupported LoopStatus '{loopStatus}'.");
                        return;
                    }

                    dispatcher.Post(() => playback.SetRepeatOne(loopStatus == "Track"));
                    ReplyEmpty(context);
                    return;
                case "Rate":
                    var rate = value.GetDouble();
                    if (!double.IsFinite(rate) || rate < 0)
                    {
                        context.ReplyError($"{ErrorPrefix}InvalidArgs", "Rate must be non-negative.");
                        return;
                    }

                    if (rate == 0)
                        dispatcher.Post(playback.Pause);
                    else
                        dispatcher.Post(() => playback.SetPlaybackSpeed((float)rate));
                    ReplyEmpty(context);
                    return;
            }
        }

        context.ReplyError($"{ErrorPrefix}PropertyReadOnly", $"Property '{propertyName}' is read-only.");
    }

    private void GetProperty(MethodContext context, string interfaceName, string propertyName)
    {
        if (!IsKnownInterface(interfaceName))
        {
            context.ReplyError($"{ErrorPrefix}UnknownInterface", $"Interface '{interfaceName}' is not available.");
            return;
        }

        if (!IsKnownProperty(interfaceName, propertyName))
        {
            context.ReplyError($"{ErrorPrefix}UnknownProperty", $"Property '{propertyName}' is not available.");
            return;
        }

        VariantValue value;
        lock (_stateLock)
            value = ReadPropertyLocked(interfaceName, propertyName);
        ReplyVariant(context, value);
    }

    private void GetAllProperties(MethodContext context, string interfaceName)
    {
        if (!IsKnownInterface(interfaceName))
        {
            context.ReplyError($"{ErrorPrefix}UnknownInterface", $"Interface '{interfaceName}' is not available.");
            return;
        }

        var properties = new Dictionary<string, VariantValue>();
        lock (_stateLock)
        {
            foreach (var name in GetPropertyNames(interfaceName))
                properties[name] = ReadPropertyLocked(interfaceName, name);
        }

        ReplyDictionary(context, properties);
    }

    private VariantValue ReadPropertyLocked(string interfaceName, string propertyName) => interfaceName switch
    {
        RootInterface => propertyName switch
        {
            "CanQuit" or "Fullscreen" or "CanSetFullscreen" or "CanRaise" or "HasTrackList" => VariantValue.Bool(false),
            "Identity" => VariantValue.String("KA Music CLI"),
            "DesktopEntry" => VariantValue.String("kamusic"),
            "SupportedUriSchemes" or "SupportedMimeTypes" => VariantValue.Array(Array.Empty<string>()),
            _ => throw new ArgumentOutOfRangeException(nameof(propertyName), propertyName, null)
        },
        PlayerInterface => propertyName switch
        {
            "PlaybackStatus" => VariantValue.String(GetPlaybackStatusLocked()),
            "LoopStatus" => VariantValue.String(_isRepeatOne ? "Track" : "None"),
            "Rate" => VariantValue.Double(_playbackSpeed),
            "Shuffle" => VariantValue.Bool(_isShuffle),
            "Metadata" => BuildMetadataLocked(),
            "Volume" => VariantValue.Double(_volume),
            "Position" => VariantValue.Int64(ToMicroseconds(_positionSeconds)),
            "MinimumRate" => VariantValue.Double(0.5),
            "MaximumRate" => VariantValue.Double(2.0),
            "CanGoNext" or "CanGoPrevious" or "CanPlay" or "CanPause" => VariantValue.Bool(_currentSong != null),
            "CanSeek" => VariantValue.Bool(CanSeekLocked()),
            "CanControl" => VariantValue.Bool(true),
            _ => throw new ArgumentOutOfRangeException(nameof(propertyName), propertyName, null)
        },
        _ => throw new ArgumentOutOfRangeException(nameof(interfaceName), interfaceName, null)
    };

    private VariantValue BuildMetadataLocked()
    {
        var song = _currentSong;
        if (song == null)
            return new Dict<string, VariantValue>(new Dictionary<string, VariantValue>());

        var metadata = new Dictionary<string, VariantValue>
        {
            ["mpris:trackid"] = VariantValue.ObjectPath(_currentTrackPath),
            ["xesam:title"] = VariantValue.String(string.IsNullOrWhiteSpace(song.Name) ? "KA Music CLI" : song.Name),
            ["xesam:artist"] = VariantValue.Array(string.IsNullOrWhiteSpace(song.Singer) ? Array.Empty<string>() : [song.Singer]),
            ["mpris:length"] = VariantValue.Int64(ToMicroseconds(song.DurationSeconds > 0 ? song.DurationSeconds : _durationSeconds))
        };

        if (!string.IsNullOrWhiteSpace(song.AlbumName))
            metadata["xesam:album"] = VariantValue.String(song.AlbumName);

        if (!string.IsNullOrWhiteSpace(_artUrl))
            metadata["mpris:artUrl"] = VariantValue.String(_artUrl);

        if (!string.IsNullOrWhiteSpace(_lyricsLrc))
            metadata["xesam:asText"] = VariantValue.String(_lyricsLrc);

        return new Dict<string, VariantValue>(metadata);
    }

    private void EmitPlayerPropertiesChanged(IReadOnlyList<string> propertyNames)
    {
        DBusConnection? connection;
        Dictionary<string, VariantValue> changed;
        lock (_stateLock)
        {
            if (!_isInitialized || _connection == null)
                return;

            connection = _connection;
            changed = new Dictionary<string, VariantValue>(propertyNames.Count);
            foreach (var name in propertyNames)
                changed[name] = ReadPropertyLocked(PlayerInterface, name);
        }

        try
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(null, MediaObjectPath, PropertiesInterface, "PropertiesChanged", "sa{sv}as");
            writer.WriteString(PlayerInterface);
            writer.WriteDictionary(changed);
            writer.WriteArray(Array.Empty<string>());
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception ex)
        {
            CliLog.Warn("Mpris", "发送 Linux MPRIS 属性变更信号失败", ex);
        }
    }

    private void EmitSeeked(double positionSeconds)
    {
        DBusConnection? connection;
        lock (_stateLock)
            connection = _isInitialized ? _connection : null;

        if (connection == null)
            return;

        try
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(null, MediaObjectPath, PlayerInterface, "Seeked", "x");
            writer.WriteInt64(ToMicroseconds(positionSeconds));
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch
        {
        }
    }

    private string GetPlaybackStatusLocked() =>
        _currentSong == null || _isStopped ? "Stopped" : _isPlaying ? "Playing" : "Paused";

    private bool CanSeekLocked() => _currentSong != null && _durationSeconds > 0;

    private static string[] GetPropertyNames(string interfaceName) => interfaceName switch
    {
        RootInterface =>
        [
            "CanQuit", "Fullscreen", "CanSetFullscreen", "CanRaise", "HasTrackList",
            "Identity", "DesktopEntry", "SupportedUriSchemes", "SupportedMimeTypes"
        ],
        PlayerInterface =>
        [
            "PlaybackStatus", "LoopStatus", "Rate", "Shuffle", "Metadata", "Volume", "Position",
            "MinimumRate", "MaximumRate", "CanGoNext", "CanGoPrevious", "CanPlay", "CanPause",
            "CanSeek", "CanControl"
        ],
        _ => []
    };

    private static bool IsKnownInterface(string interfaceName) =>
        interfaceName is RootInterface or PlayerInterface;

    private static bool IsKnownProperty(string interfaceName, string propertyName) =>
        Array.IndexOf(GetPropertyNames(interfaceName), propertyName) >= 0;

    private static ObjectPath CreateTrackPath(TerminalSongItem? song) =>
        song == null ? default : new ObjectPath($"/com/kugou/KaMusicCli/Track/{GetStableHash(song.PlaybackIdentity)}");

    private static double NormalizeSeconds(double seconds) =>
        double.IsFinite(seconds) ? Math.Max(0, seconds) : 0;

    private static long ToMicroseconds(double seconds) =>
        (long)Math.Round(Math.Min(NormalizeSeconds(seconds), long.MaxValue / 1_000_000d) * 1_000_000d);

    private static string GetStableHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void ReplyEmpty(MethodContext context)
    {
        using var writer = context.CreateReplyWriter(null);
        context.Reply(writer.CreateMessage());
    }

    private static void ReplyString(MethodContext context, string value)
    {
        using var writer = context.CreateReplyWriter("s");
        writer.WriteString(value);
        context.Reply(writer.CreateMessage());
    }

    private static void ReplyVariant(MethodContext context, VariantValue value)
    {
        using var writer = context.CreateReplyWriter("v");
        writer.WriteVariant(value);
        context.Reply(writer.CreateMessage());
    }

    private static void ReplyDictionary(MethodContext context, Dictionary<string, VariantValue> value)
    {
        using var writer = context.CreateReplyWriter("a{sv}");
        writer.WriteDictionary(value);
        context.Reply(writer.CreateMessage());
    }

    private void DisposeConnection(DBusConnection? connection)
    {
        if (connection == null)
            return;

        try
        {
            connection.RemoveMethodHandler(MediaObjectPath);
        }
        catch
        {
        }

        try
        {
            connection.Dispose();
        }
        catch
        {
        }
    }

    private async Task CleanupAsync(Task initTask)
    {
        try
        {
            await initTask.ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            _lifetimeCts.Dispose();
            _initLock.Dispose();
        }
    }

    private const string IntrospectionXml = """
                                            <!DOCTYPE node PUBLIC "-//freedesktop//DTD D-BUS Object Introspection 1.0//EN"
                                             "http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd">
                                            <node>
                                              <interface name="org.freedesktop.DBus.Introspectable">
                                                <method name="Introspect">
                                                  <arg name="xml_data" type="s" direction="out"/>
                                                </method>
                                              </interface>
                                              <interface name="org.freedesktop.DBus.Properties">
                                                <method name="Get">
                                                  <arg name="interface_name" type="s" direction="in"/>
                                                  <arg name="property_name" type="s" direction="in"/>
                                                  <arg name="value" type="v" direction="out"/>
                                                </method>
                                                <method name="GetAll">
                                                  <arg name="interface_name" type="s" direction="in"/>
                                                  <arg name="properties" type="a{sv}" direction="out"/>
                                                </method>
                                                <method name="Set">
                                                  <arg name="interface_name" type="s" direction="in"/>
                                                  <arg name="property_name" type="s" direction="in"/>
                                                  <arg name="value" type="v" direction="in"/>
                                                </method>
                                                <signal name="PropertiesChanged">
                                                  <arg name="interface_name" type="s"/>
                                                  <arg name="changed_properties" type="a{sv}"/>
                                                  <arg name="invalidated_properties" type="as"/>
                                                </signal>
                                              </interface>
                                              <interface name="org.mpris.MediaPlayer2">
                                                <method name="Raise"/>
                                                <method name="Quit"/>
                                                <property name="CanQuit" type="b" access="read"/>
                                                <property name="Fullscreen" type="b" access="readwrite"/>
                                                <property name="CanSetFullscreen" type="b" access="read"/>
                                                <property name="CanRaise" type="b" access="read"/>
                                                <property name="HasTrackList" type="b" access="read"/>
                                                <property name="Identity" type="s" access="read"/>
                                                <property name="DesktopEntry" type="s" access="read"/>
                                                <property name="SupportedUriSchemes" type="as" access="read"/>
                                                <property name="SupportedMimeTypes" type="as" access="read"/>
                                              </interface>
                                              <interface name="org.mpris.MediaPlayer2.Player">
                                                <method name="Next"/>
                                                <method name="Previous"/>
                                                <method name="Pause"/>
                                                <method name="PlayPause"/>
                                                <method name="Stop"/>
                                                <method name="Play"/>
                                                <method name="Seek">
                                                  <arg name="Offset" type="x" direction="in"/>
                                                </method>
                                                <method name="SetPosition">
                                                  <arg name="TrackId" type="o" direction="in"/>
                                                  <arg name="Position" type="x" direction="in"/>
                                                </method>
                                                <method name="OpenUri">
                                                  <arg name="Uri" type="s" direction="in"/>
                                                </method>
                                                <signal name="Seeked">
                                                  <arg name="Position" type="x"/>
                                                </signal>
                                                <property name="PlaybackStatus" type="s" access="read"/>
                                                <property name="LoopStatus" type="s" access="readwrite"/>
                                                <property name="Rate" type="d" access="readwrite"/>
                                                <property name="Shuffle" type="b" access="readwrite"/>
                                                <property name="Metadata" type="a{sv}" access="read"/>
                                                <property name="Volume" type="d" access="readwrite"/>
                                                <property name="Position" type="x" access="read">
                                                  <annotation name="org.freedesktop.DBus.Property.EmitsChangedSignal" value="false"/>
                                                </property>
                                                <property name="MinimumRate" type="d" access="read"/>
                                                <property name="MaximumRate" type="d" access="read"/>
                                                <property name="CanGoNext" type="b" access="read"/>
                                                <property name="CanGoPrevious" type="b" access="read"/>
                                                <property name="CanPlay" type="b" access="read"/>
                                                <property name="CanPause" type="b" access="read"/>
                                                <property name="CanSeek" type="b" access="read"/>
                                                <property name="CanControl" type="b" access="read"/>
                                              </interface>
                                            </node>
                                            """;
}
#endif
