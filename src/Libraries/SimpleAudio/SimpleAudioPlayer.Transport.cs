using ManagedBass;
using ManagedBass.Fx;
using SimpleAudio.Codecs;

namespace SimpleAudio;

public partial class SimpleAudioPlayer : IDisposable
{
    /// <summary>Called for non-HTTP sources without a filesystem path. Return a fresh seekable stream
    /// owned by the player, or null for unsupported sources. Configure once before playback.</summary>
    public static Func<string, Stream?>? CustomSourceOpener { get; set; }

    public string? LastErrorDetail { get; private set; }

    public RemoteAudioFailureKind ActiveRemoteFailureKind =>
        _state.Playback?.RemoteStatus?.FailureKind ?? RemoteAudioFailureKind.None;

    public bool IsActiveRemoteUrlExpired => ActiveRemoteFailureKind == RemoteAudioFailureKind.UrlExpiredOrForbidden;

    public bool IsActiveRemoteSourceFailed => ActiveRemoteFailureKind != RemoteAudioFailureKind.None;

    public bool Load(string url)
    {
        var loaded = LoadCore(
            url,
            (sourceFlags, deviceSpeakers) => BassStreamOpener.OpenPathOrUrl(url, sourceFlags, deviceSpeakers, _state.ChannelMode),
            reloadableSourcePath: url);
        return loaded;
    }

    public bool Load(
        Stream inputStream,
        long contentLength,
        string sourceDescription,
        IDisposable? owner = null,
        bool useUnbuffered = false)
    {
        ArgumentNullException.ThrowIfNull(inputStream);

        var openerInvoked = false;
        var reloadablePath = RemoteAudioCache.TryGetCachedFilePath(sourceDescription, out var cached)
            ? cached
            : File.Exists(sourceDescription)
                ? sourceDescription
                : sourceDescription.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? sourceDescription
                    : null;

        var pendingAbortable = inputStream as IAbortableStreamSource ?? owner as IAbortableStreamSource;
        var loaded = LoadCore(
            sourceDescription,
            (sourceFlags, deviceSpeakers) =>
            {
                openerInvoked = true;
                return BassStreamOpener.OpenStream(
                    inputStream,
                    contentLength,
                    sourceFlags,
                    owner,
                    useUnbuffered,
                    deviceSpeakers,
                    _state.ChannelMode);
            },
            reloadableSourcePath: reloadablePath,
            pendingAbortable: pendingAbortable,
            remoteStatus: inputStream as IRemoteAudioStreamStatus ?? owner as IRemoteAudioStreamStatus);

        if (!openerInvoked)
        {
            try { inputStream.Dispose(); } catch { }
            if (!ReferenceEquals(owner, inputStream))
            {
                try { owner?.Dispose(); } catch { }
            }
        }

        return loaded;
    }

    public bool Load(RemoteAudioPlaybackSource playbackSource)
    {
        ArgumentNullException.ThrowIfNull(playbackSource);

        if (!string.IsNullOrWhiteSpace(playbackSource.LocalFilePath))
        {
            return Load(playbackSource.LocalFilePath);
        }

        if (playbackSource.Stream == null)
        {
            LastErrorDetail = $"远程播放源为空: {playbackSource.SourceDescription}";
            return false;
        }

        var loaded = Load(
            playbackSource.Stream,
            playbackSource.ContentLength,
            playbackSource.SourceDescription,
            playbackSource.Owner,
            playbackSource.UseUnbufferedStream);
        if (loaded)
        {
            playbackSource.MarkDetached();
        }

        return loaded;
    }

    public void SetChannelMode(AudioChannelMode mode)
    {
        if (_state.ChannelMode == mode)
            return;

        _state.ChannelMode = mode;
        TryReloadCurrentSourceForChannelAdaptation();
    }

    // 打开并挂载音频流：设备初始化与句柄提交在短锁内完成，耗时探测/网络 I/O 在锁外执行，避免阻塞其他播放器实例与主线程 Stop。
    private bool LoadCore(
        string sourceDescription,
        Func<BassFlags, int, OpenedBassStream> openSourceStream,
        string? reloadableSourcePath = null,
        IAbortableStreamSource? pendingAbortable = null,
        IRemoteAudioStreamStatus? remoteStatus = null)
    {
        Stop();
        LastErrorDetail = null;

        var flags = BassFlags.Default | BassFlags.Float;
        var sourceFlags = flags | BassFlags.Decode;
        int deviceSpeakers;
        int generation;
        lock (BassDeviceGate)
        {
            var selectedAsio = IsAsioSupported ? _selectedAsioOutput : null;
            if (selectedAsio != null)
                sourceFlags |= BassFlags.AsyncFile;

            if (!TryInitializeStreamDevice(selectedAsio))
            {
                LastErrorDetail = $"音频输出设备初始化失败，preferredDevice={_preferredOutputDeviceId}";
                return false;
            }

            deviceSpeakers = GetCurrentOutputDeviceSpeakerCount();
            generation = Interlocked.Increment(ref _state.LoadGeneration);
            _state.PendingAbortableSource = pendingAbortable;
        }

        string? openError = null;
        var createdStream = 0;
        var abortedByNewerOperation = false;
        try
        {
            using var opened = openSourceStream(sourceFlags, deviceSpeakers);
            openError = opened.Error;

            lock (BassDeviceGate)
            {
                if (ReferenceEquals(_state.PendingAbortableSource, pendingAbortable))
                {
                    _state.PendingAbortableSource = null;
                }

                if (Volatile.Read(ref _state.LoadGeneration) != generation)
                {
                    abortedByNewerOperation = true;
                }
                else if (opened.IsSuccess)
                {
                    var asioOutput = OperatingSystem.IsWindows() && IsAsioSupported ? _selectedAsioOutput : null;
                    var tempoFlags = flags | BassFlags.FxFreeSource;
                    if (asioOutput != null)
                        tempoFlags |= BassFlags.Decode;

                    var tempoStream = TryInitializeStreamDevice(asioOutput)
                        ? BassFx.TempoCreate(opened.Handle, tempoFlags)
                        : 0;
                    if (tempoStream == 0)
                    {
                        openError = $"BASS_FX TempoCreate 失败(ch={opened.OutputChannels}): {Bass.LastError}";
                    }
                    else
                    {
                        var (sourceStream, owner) = opened.Detach();
                        var playback = new StreamPlayback(tempoStream, generation, remoteStatus, asioOutput);
                        Stream = tempoStream;
                        _state.Playback = playback;
                        SourceStream = sourceStream;
                        StreamSourceOwner = owner;

                        var asioAttachFailed = false;
                        if (asioOutput != null && OperatingSystem.IsWindows())
                        {
                            SyncProcedure endSync = EndSync;
                            EndSyncProc = endSync;
                            if (!asioOutput.AddSource(tempoStream, endSync, generation))
                            {
                                openError = $"ASIO 混音流添加音轨失败: {Bass.LastError}";
                                Stream = 0;
                                _state.Playback = null;
                                SourceStream = 0;
                                StreamSourceOwner = null;
                                EndSyncProc = null;
                                Bass.StreamFree(tempoStream);
                                owner?.Dispose();
                                asioAttachFailed = true;
                            }
                        }

                        if (!asioAttachFailed)
                        {
                            _state.SourceChannelLayout = opened.SourceLayout;
                            _state.OutputChannelLayout = opened.TargetLayout;
                            _state.SourceChannelCount = opened.SourceChannels;
                            _state.OutputChannelCount = opened.OutputChannels;
                            _state.SourceChannelLayoutName = opened.SourceLayoutName;
                            _state.OutputChannelLayoutName = opened.OutputLayoutName;
                            _state.ReloadableSourcePath = reloadableSourcePath;
                            createdStream = tempoStream;
                        }
                    }
                }
            }
        }
        finally
        {
            if (pendingAbortable != null)
            {
                lock (BassDeviceGate)
                {
                    if (ReferenceEquals(_state.PendingAbortableSource, pendingAbortable))
                    {
                        _state.PendingAbortableSource = null;
                    }
                }
            }
        }

        if (abortedByNewerOperation)
        {
            return false;
        }

        if (createdStream == 0)
        {
            return FailStreamLoad(sourceDescription, openError);
        }

        lock (BassDeviceGate)
        {
            if (Volatile.Read(ref _state.LoadGeneration) != generation || Stream != createdStream)
            {
                return false;
            }

            if (_state.Playback?.AsioOutput == null)
            {
                SyncProcedure endSync = EndSync;
                EndSyncProc = endSync;
                EndSyncHandle = Bass.ChannelSetSync(createdStream, SyncFlags.End, 0, endSync, generation);

                // 监听输出设备失效（如蓝牙断开、系统休眠唤醒或 CoreAudio/WASAPI 重置），在独立线程自动恢复播放设备。
                SyncProcedure deviceFailSync = DeviceFailSync;
                DeviceFailSyncProc = deviceFailSync;
                DeviceFailSyncHandle = Bass.ChannelSetSync(createdStream, SyncFlags.Stop | SyncFlags.Thread, 0, deviceFailSync, generation);
            }
        }

        lock (_state.EffectsGate)
        {
            PeakEqHandle = 0;
            StereoDspHandle = 0;
            ReverbHandle = 0;
            ChorusHandle = 0;
            EchoHandle = 0;
            HighShelfHandle = 0;
            LowPassHandle = 0;
            LimiterDspHandle = 0;
            TransitionGain = 1.0f;
            TransitionToneDepth = 0f;
        }

        ApplyEQ();
        ApplySpatialEffects();
        ApplyTransitionTone();
        ApplyPlaybackSpeed();
        UpdateActualVolume();

        return true;
    }

    private bool FailStreamLoad(string sourceDescription, string? error)
    {
        var detailSuffix = string.IsNullOrWhiteSpace(error) ? string.Empty : $", detail={error}";
        LastErrorDetail =
            $"BASS CreateStream 失败: path={sourceDescription}, extension={Path.GetExtension(sourceDescription)}, error={Bass.LastError}{detailSuffix}";
        Console.WriteLine($"[BASS CreateStream Error] {LastErrorDetail}");
        return false;
    }

    private static bool TryInitializeStreamDevice(AsioOutput? asioOutput)
    {
        if (asioOutput != null)
            return TryInitializeOutputDevice(0, out _);

        if (TryInitializeOutputDevice(_preferredOutputDeviceId, out _))
            return true;

        _preferredOutputDeviceId = Bass.DefaultDevice;
        return TryInitializeOutputDevice(Bass.DefaultDevice, out _);
    }

    // 切换设备或声道策略后，仅当当前在播多声道曲目且目标布局变化时无缝重载并恢复进度。
    private bool TryReloadCurrentSourceForChannelAdaptation()
    {
        if (_state.Playback is not { Ended: 0 } || _state.SourceChannelCount <= 2)
            return false;

        var reloadSource = _state.ReloadableSourcePath;
        if (string.IsNullOrWhiteSpace(reloadSource))
            return false;

        if ((CustomSourceOpener == null || RemoteAudioCache.IsHttpUrl(reloadSource)) &&
            !RemoteAudioCache.TryGetCachedFilePath(reloadSource, out reloadSource))
            return false;

        var newSpeakers = GetCurrentOutputDeviceSpeakerCount();
        var sourceLayout = _state.SourceChannelLayout
                           ?? AudioChannelLayout.FromStandardChannelCount(_state.SourceChannelCount);
        var nextTarget = AudioChannelLayout.ResolveTargetLayout(sourceLayout, newSpeakers, _state.ChannelMode);
        if (_state.OutputChannelLayout != null && _state.OutputChannelLayout.HasSameRoleOrder(nextTarget))
            return false;

        var wasPlaying = IsPlaying;
        var savedPosition = GetPosition();
        if (!Load(reloadSource))
            return false;

        if (savedPosition > TimeSpan.Zero)
        {
            SetPosition(savedPosition);
        }

        if (wasPlaying)
        {
            Play();
        }

        return true;
    }

    public bool Play()
    {
        var playback = _state.Playback;
        if (playback == null)
        {
            return false;
        }

        // 显式播放允许重播，设备恢复不能隐式重播。
        Interlocked.Exchange(ref playback.Ended, 0);
        playback.PlaybackRequested = true;
        if (playback.AsioOutput != null)
        {
            return TryRecoverPlayback(playback, resumePlayback: true);
        }

        if (Bass.ChannelPlay(playback.Channel))
        {
            return true;
        }

        var error = Bass.LastError;
        if (error is Errors.Start or Errors.Device or Errors.Init or Errors.NotPlaying or Errors.Driver)
        {
            if (TryRecoverPlayback(playback, resumePlayback: true))
            {
                return true;
            }

            error = Bass.LastError;
        }

        LastErrorDetail = $"BASS ChannelPlay 失败: error={error}";
        Console.WriteLine($"[Play Error] {error}");
        return false;
    }

    // 输出设备失效或音频线程短暂停滞时，尝试重启/重新绑定输出设备并恢复播放。
    public bool TryRecoverPlayback(bool resumePlayback = true) =>
        TryRecoverPlayback(_state.Playback, resumePlayback);

    internal bool TryRecoverActivePlayback() =>
        TryRecoverPlayback(_state.Playback, resumePlayback: true, automatic: true);

    private bool TryRecoverPlayback(StreamPlayback? playback, bool resumePlayback, bool automatic = false)
    {
        lock (BassDeviceGate)
        {
            if (playback == null || playback != _state.Playback || !playback.CanRecover(automatic))
            {
                return false;
            }

            var stream = playback.Channel;
            if (playback.AsioOutput is { } asioOutput && OperatingSystem.IsWindows())
            {
                if (!resumePlayback)
                    return true;

                if (AsioOutput.GetState(stream) == PlaybackState.Stopped)
                {
                    var length = Bass.ChannelGetLength(stream);
                    if (length > 0 && AsioOutput.GetPosition(stream) >= length)
                        return false;
                }

                if (!playback.CanRecover(automatic))
                    return false;

                if (!asioOutput.Play(stream, out var asioError))
                {
                    LastErrorDetail = asioError;
                    return false;
                }

                LastErrorDetail = null;
                if (Volatile.Read(ref playback.Ended) != 0)
                {
                    AsioOutput.Pause(stream);
                    return false;
                }

                if (!automatic)
                    playback.PlaybackRequested = true;
                else if (!playback.PlaybackRequested)
                {
                    AsioOutput.Pause(stream);
                    return false;
                }

                return true;
            }

            bool Resume()
            {
                // 初始化设备期间也可能收到 EndSync。已停在结尾时，回调可能尚在排队。
                if (Bass.ChannelIsActive(stream) == PlaybackState.Stopped)
                {
                    var length = Bass.ChannelGetLength(stream);
                    if (length > 0 && Bass.ChannelGetPosition(stream) >= length)
                        return false;
                }

                if (!playback.CanRecover(automatic) || !Bass.ChannelPlay(stream))
                    return false;

                // 回调与 ChannelPlay 可并发，不能让这次调用覆盖刚刚发生的曲终或暂停。
                if (Volatile.Read(ref playback.Ended) != 0)
                {
                    Bass.ChannelStop(stream);
                    return false;
                }
                if (!automatic)
                    playback.PlaybackRequested = true;
                else if (!playback.PlaybackRequested)
                {
                    Bass.ChannelPause(stream);
                    return false;
                }
                return true;
            }

            var currentDevice = Bass.ChannelGetDevice(stream);
            if (currentDevice > 0)
            {
                Bass.CurrentDevice = currentDevice;
                Bass.Start();
            }

            if (resumePlayback && Resume())
            {
                return true;
            }

            if (!playback.CanRecover(automatic))
                return false;

            if (!TryInitializeOutputDevice(_preferredOutputDeviceId, out var actualDeviceId))
            {
                _preferredOutputDeviceId = Bass.DefaultDevice;
                if (!TryInitializeOutputDevice(Bass.DefaultDevice, out actualDeviceId))
                {
                    return false;
                }
            }

            if (Bass.ChannelGetDevice(stream) != actualDeviceId)
            {
                Bass.ChannelSetDevice(stream, actualDeviceId);
            }

            Bass.CurrentDevice = actualDeviceId;
            Bass.Start();
            UpdateActualVolume();

            return !resumePlayback || Resume();
        }
    }

    public void Pause()
    {
        if (_state.Playback is { } playback)
        {
            playback.PlaybackRequested = false;
            if (playback.AsioOutput != null && OperatingSystem.IsWindows())
                AsioOutput.Pause(playback.Channel);
            else
                Bass.ChannelPause(playback.Channel);
        }
    }

    public void Stop()
    {
        int stream;
        int sourceStream;
        int endSyncHandle;
        int deviceFailSyncHandle;
        int stereoDspHandle;
        int limiterDspHandle;
        AsioOutput? asioOutput;
        SyncProcedure? endSync;
        SyncProcedure? deviceFailSync;
        IDisposable? streamSourceOwner;
        IAbortableStreamSource? pendingAbortable;
        lock (BassDeviceGate)
        {
            Interlocked.Increment(ref _state.LoadGeneration);
            pendingAbortable = _state.PendingAbortableSource;
            _state.PendingAbortableSource = null;

            stream = Stream;
            sourceStream = SourceStream;
            asioOutput = _state.Playback?.AsioOutput;
            endSync = EndSyncProc;
            deviceFailSync = DeviceFailSyncProc;
            endSyncHandle = EndSyncHandle;
            deviceFailSyncHandle = DeviceFailSyncHandle;
            _state.Playback = null;
            Stream = 0;
            SourceStream = 0;
            streamSourceOwner = StreamSourceOwner;
            StreamSourceOwner = null;

            _state.SourceChannelLayout = null;
            _state.OutputChannelLayout = null;
            _state.SourceChannelCount = 0;
            _state.OutputChannelCount = 0;
            _state.SourceChannelLayoutName = string.Empty;
            _state.OutputChannelLayoutName = string.Empty;
            _state.ReloadableSourcePath = null;
            EndSyncProc = null;
            DeviceFailSyncProc = null;
            EndSyncHandle = 0;
            DeviceFailSyncHandle = 0;
            lock (_state.EffectsGate)
            {
                stereoDspHandle = StereoDspHandle;
                limiterDspHandle = LimiterDspHandle;
                PeakEqHandle = 0;
                StereoDspHandle = 0;
                ReverbHandle = 0;
                ChorusHandle = 0;
                EchoHandle = 0;
                HighShelfHandle = 0;
                LowPassHandle = 0;
                LimiterDspHandle = 0;
                TransitionGain = 1.0f;
                TransitionToneDepth = 0f;
            }
        }

        var hasTeardownWork = pendingAbortable != null || stream != 0 || asioOutput != null || streamSourceOwner != null;
        if (!hasTeardownWork)
            return;

        Interlocked.Increment(ref _activeStopCount);
        var abortable = streamSourceOwner as IAbortableStreamSource;
        try
        {
            // 先唤醒仍在锁外打开中的并发 Load 源，避免阻塞新流加载。
            if (pendingAbortable != null)
            {
                _activeStopStage = "PendingAbort";
                pendingAbortable.Abort();
            }

            if (stream != 0)
            {
                if (asioOutput == null)
                {
                    if (Bass.ChannelIsActive(stream) is PlaybackState.Playing or PlaybackState.Stalled)
                    {
                        // 1. 先暂停输出通道以静默 BASS 活跃播放/DSP 混音（实测 ChannelPause 不会因阻塞中的 Read 回调死锁），
                        //    对齐 Android 上已验证正常的「先暂停再切歌」路径。
                        _activeStopStage = "ChannelPause";
                        Bass.ChannelPause(stream);
                    }

                    // 2. 唤醒可能阻塞在自定义 Read 回调里的流，避免随后的 ChannelRemoveSync/DSP、ChannelStop 或 StreamFree 等待解码锁卡死。
                    if (abortable != null)
                    {
                        _activeStopStage = "AbortSource";
                        abortable.Abort();
                    }

                    // 3. 显式摘除托管 Sync/DSP 回调后再停止并释放原生流句柄。
                    _activeStopStage = "RemoveSyncDsp";
                    if (endSyncHandle != 0)
                        Bass.ChannelRemoveSync(stream, endSyncHandle);
                    if (deviceFailSyncHandle != 0)
                        Bass.ChannelRemoveSync(stream, deviceFailSyncHandle);
                    if (stereoDspHandle != 0)
                        Bass.ChannelRemoveDSP(stream, stereoDspHandle);
                    if (limiterDspHandle != 0)
                        Bass.ChannelRemoveDSP(stream, limiterDspHandle);

                    _activeStopStage = "ChannelStop";
                    Bass.ChannelStop(stream);
                }
                else if (abortable != null)
                {
                    _activeStopStage = "AbortSource";
                    abortable.Abort();
                }

                _activeStopStage = "StreamFree";
                if (!Bass.StreamFree(stream) && sourceStream != 0)
                    Bass.StreamFree(sourceStream);

                GC.KeepAlive(endSync);
                GC.KeepAlive(deviceFailSync);
                GC.KeepAlive(_stereoDspProc);
                GC.KeepAlive(_outputLimiterProc);
            }
            else if (abortable != null)
            {
                _activeStopStage = "AbortSource";
                abortable.Abort();
            }

            if (asioOutput != null && OperatingSystem.IsWindows())
            {
                _activeStopStage = "ReleaseAsio";
                lock (BassDeviceGate)
                {
                    asioOutput.ReleaseSource();
                    ReleaseUnusedAsioOutput(asioOutput);
                }
            }

            if (streamSourceOwner != null)
            {
                _activeStopStage = "DisposeOwner";
                streamSourceOwner.Dispose();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeStopCount) == 0)
                _activeStopStage = "Idle";
        }
    }

    public static void Free()
    {
        lock (BassDeviceGate)
        {
            if (UsesSystemAudioRoute)
            {
                Bass.Free();
                return;
            }

            ReleaseAllAsioOutputsLocked();

            for (var deviceId = 0; Bass.GetDeviceInfo(deviceId, out var info); deviceId++)
            {
                if (!info.IsInitialized)
                {
                    continue;
                }

                try
                {
                    Bass.CurrentDevice = deviceId;
                    Bass.Free();
                }
                catch
                {
                    // Best-effort shutdown; process exit will release any remaining native handles.
                }
            }
        }
    }

    public bool SetOutputDevice(int deviceId)
    {
        if (UsesSystemAudioRoute && deviceId != Bass.DefaultDevice)
            return false;

        var switched = false;
        lock (BassDeviceGate)
        {
            if (!TryInitializeOutputDevice(deviceId, out var actualDeviceId))
            {
                LastErrorDetail = $"音频输出设备切换失败，device={deviceId}";
                return false;
            }

            _preferredOutputDeviceId = deviceId;
            if (Stream == 0 || _state.Playback?.AsioOutput != null)
            {
                return true;
            }

            if (Bass.ChannelGetDevice(Stream) == actualDeviceId)
            {
                return true;
            }

            if (Bass.ChannelSetDevice(Stream, actualDeviceId))
            {
                UpdateActualVolume();
                switched = true;
            }
            else
            {
                Console.WriteLine($"[BASS ChannelSetDevice Error] device={deviceId}, actualDevice={actualDeviceId}, error={Bass.LastError}");
                LastErrorDetail =
                    $"BASS ChannelSetDevice 失败: device={deviceId}, actualDevice={actualDeviceId}, error={Bass.LastError}";
                return false;
            }
        }

        if (switched)
        {
            TryReloadCurrentSourceForChannelAdaptation();
        }

        return switched;
    }

    public void SetVolume(float volume)
    {
        lock (_state.EffectsGate)
        {
            UserVolume = Math.Clamp(volume, 0f, 1f);
            UpdateActualVolumeLocked();
        }
    }

    public float GetVolume()
    {
        if (Stream != 0 && Bass.ChannelGetAttribute(Stream, ChannelAttribute.Volume, out var vol))
        {
            return vol;
        }

        return 0f;
    }

    public void SetNormalizationGain(float gain)
    {
        lock (_state.EffectsGate)
        {
            VolumeNormalizationGain = Math.Clamp(
                gain,
                TrackVolumeNormalizer.MinNormalizationGain,
                TrackVolumeNormalizer.MaxNormalizationGain);
            UpdateActualVolumeLocked();
        }
    }

    public void SetFadeGain(float gain)
    {
        lock (_state.EffectsGate)
        {
            _state.FadeGain = Math.Clamp(float.IsFinite(gain) ? gain : 1f, 0f, 1f);
            UpdateActualVolumeLocked();
        }
    }

    public void SetPlaybackSpeed(float speed)
    {
        PlaybackSpeed = Math.Clamp(speed, 0.5f, 2.0f);
        ApplyPlaybackSpeed();
    }

    public float GetPlaybackSpeed()
    {
        return PlaybackSpeed;
    }

    public void SetPosition(TimeSpan time)
    {
        var playback = _state.Playback;
        if (playback == null)
        {
            return;
        }

        var positionBytes = Bass.ChannelSeconds2Bytes(playback.Channel, time.TotalSeconds);
        if (positionBytes >= 0)
        {
            Seek(playback, positionBytes);
        }
    }

    public void SetPosition(double percentage)
    {
        var playback = _state.Playback;
        if (playback == null)
        {
            return;
        }

        var len = Bass.ChannelGetLength(playback.Channel);
        if (len > 0)
        {
            var pos = (long)(len * Math.Clamp(percentage, 0.0, 1.0));
            Seek(playback, pos);
        }
    }

    private static void Seek(StreamPlayback playback, long position)
    {
        if (SetStreamPosition(playback, position) &&
            Volatile.Read(ref playback.Ended) != 0 &&
            position < Bass.ChannelGetLength(playback.Channel))
            Volatile.Write(ref playback.Ended, 0);
    }

    public TimeSpan GetDuration()
    {
        var playback = _state.Playback;
        if (playback == null)
        {
            return TimeSpan.Zero;
        }

        var len = Bass.ChannelGetLength(playback.Channel);
        return len < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Bass.ChannelBytes2Seconds(playback.Channel, len));
    }

    public TimeSpan GetPosition()
    {
        var playback = _state.Playback;
        if (playback == null)
        {
            return TimeSpan.Zero;
        }

        var pos = GetStreamPosition(playback);
        return pos < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Bass.ChannelBytes2Seconds(playback.Channel, pos));
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    private void UpdateActualVolume()
    {
        lock (_state.EffectsGate)
        {
            UpdateActualVolumeLocked();
        }
    }

    private void UpdateActualVolumeLocked()
    {
        var stream = Stream;
        if (stream != 0)
        {
            var hasSpatialFx = StereoWidth > 0.001f || ReverbAmount > 0.001f || ChorusMix > 0.001f || EchoMix > 0.001f;
            var toneHeadroom = TransitionToneDepth > 0.001f ? 0.9f : 1.0f;
            var headroom = hasSpatialFx || HasBoostedEqBand(CurrentEq) ? 0.8f : 1.0f;
            var actualVolume = (float)Math.Pow(UserVolume, 2) * VolumeNormalizationGain * headroom * toneHeadroom *
                               Math.Clamp(TransitionGain, 0f, 1.25f) * Math.Clamp(_state.FadeGain, 0f, 1f);
            // The composite gain can exceed 1.0 (normalization x transition x user volume). Digital
            // amplification past full scale clips at the DAC, and the volume attribute applies after
            // the output limiter, so clamp it to 1.0 to keep the limiter effective.
            Bass.ChannelSetAttribute(stream, ChannelAttribute.Volume, Math.Clamp(actualVolume, 0f, 1f));
        }
    }

    private static bool HasBoostedEqBand(float[] eq)
    {
        for (var i = 0; i < eq.Length; i++)
        {
            if (eq[i] > 3f)
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyPlaybackSpeed()
    {
        lock (_state.EffectsGate)
        {
            var stream = Stream;
            if (stream == 0)
            {
                return;
            }

            var tempoPercent = (PlaybackSpeed - 1.0f) * 100.0f;
            Bass.ChannelSetAttribute(stream, ChannelAttribute.Tempo, tempoPercent);
        }
    }

    private void EndSync(int handle, int channel, int data, IntPtr user)
    {
        var playback = _state.Playback;
        if (playback == null || playback.Channel != channel || playback.Generation != user ||
            Interlocked.Exchange(ref playback.Ended, 1) != 0)
            return;

        PlaybackEnded?.Invoke();
    }

    private void DeviceFailSync(int handle, int channel, int data, IntPtr user)
    {
        var playback = _state.Playback;
        if (playback == null || playback.Channel != channel || playback.Generation != user ||
            !playback.CanRecover(automatic: true) ||
            Interlocked.CompareExchange(ref playback.IsRecoveringDevice, 1, 0) != 0)
        {
            return;
        }

        var shouldPause = _state.PauseOnOutputDeviceDisconnect;
        if (shouldPause)
        {
            playback.PlaybackRequested = false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150).ConfigureAwait(false);
                if (shouldPause)
                {
                    TryRecoverPlayback(playback, resumePlayback: false, automatic: false);
                    OutputDeviceDisconnectedPaused?.Invoke();
                }
                else
                {
                    TryRecoverPlayback(playback, resumePlayback: true, automatic: true);
                }
            }
            catch
            {
                // Best-effort device recovery.
            }
            finally
            {
                Interlocked.Exchange(ref playback.IsRecoveringDevice, 0);
            }
        });
    }

    private static string GetBassPluginName(string baseName)
    {
        if (OperatingSystem.IsIOS())
            return IosFrameworkPath(baseName);

        if (OperatingSystem.IsWindows())
        {
            return $"{baseName}.dll";
        }

        if (OperatingSystem.IsMacOS())
        {
            return $"lib{baseName}.dylib";
        }

        return $"lib{baseName}.so";
    }
}
