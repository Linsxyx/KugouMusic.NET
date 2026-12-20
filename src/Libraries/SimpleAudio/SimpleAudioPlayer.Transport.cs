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
            if (!TryInitializeOutputDevice(_preferredOutputDeviceId, out _))
            {
                _preferredOutputDeviceId = Bass.DefaultDevice;
                if (!TryInitializeOutputDevice(Bass.DefaultDevice, out _))
                {
                    LastErrorDetail = $"音频输出设备初始化失败，preferredDevice={_preferredOutputDeviceId}";
                    return false;
                }
            }

            deviceSpeakers = Bass.GetInfo(out var bassInfo) && bassInfo.SpeakerCount > 0
                ? bassInfo.SpeakerCount
                : 2;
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
                    if (!TryInitializeOutputDevice(_preferredOutputDeviceId, out _))
                    {
                        _preferredOutputDeviceId = Bass.DefaultDevice;
                        TryInitializeOutputDevice(Bass.DefaultDevice, out _);
                    }

                    var tempoStream = BassFx.TempoCreate(opened.Handle, flags | BassFlags.FxFreeSource);
                    if (tempoStream == 0)
                    {
                        openError = $"BASS_FX TempoCreate 失败(ch={opened.OutputChannels}): {Bass.LastError}";
                    }
                    else
                    {
                        var (sourceStream, owner) = opened.Detach();
                        Stream = tempoStream;
                        _state.Playback = new StreamPlayback(tempoStream, generation, remoteStatus);
                        SourceStream = sourceStream;
                        StreamSourceOwner = owner;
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
            var detailSuffix = string.IsNullOrWhiteSpace(openError) ? string.Empty : $", detail={openError}";
            LastErrorDetail =
                $"BASS CreateStream 失败: path={sourceDescription}, extension={Path.GetExtension(sourceDescription)}, error={Bass.LastError}{detailSuffix}";
            Console.WriteLine($"[BASS CreateStream Error] {LastErrorDetail}");
            return false;
        }

        if (Volatile.Read(ref _state.LoadGeneration) != generation || Stream != createdStream)
        {
            return false;
        }

        SyncProcedure endSync = EndSync;
        EndSyncProc = endSync;
        Bass.ChannelSetSync(createdStream, SyncFlags.End, 0, endSync, generation);

        // 监听输出设备失效（如蓝牙断开、系统休眠唤醒或 CoreAudio/WASAPI 重置），在独立线程自动恢复播放设备。
        SyncProcedure deviceFailSync = DeviceFailSync;
        DeviceFailSyncProc = deviceFailSync;
        Bass.ChannelSetSync(createdStream, SyncFlags.Stop | SyncFlags.Thread, 0, deviceFailSync, generation);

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
            Bass.ChannelPause(playback.Channel);
        }
    }

    public void Stop()
    {
        int stream;
        int sourceStream;
        IDisposable? streamSourceOwner;
        IAbortableStreamSource? pendingAbortable;
        lock (BassDeviceGate)
        {
            Interlocked.Increment(ref _state.LoadGeneration);
            pendingAbortable = _state.PendingAbortableSource;
            _state.PendingAbortableSource = null;

            stream = Stream;
            sourceStream = SourceStream;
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
        }

        // 先唤醒可能阻塞在 Read 回调里的自定义流（含正在锁外打开中的流），避免 Bass.StreamFree 或并发 Load 卡住。
        pendingAbortable?.Abort();
        if (streamSourceOwner is IAbortableStreamSource abortable)
        {
            abortable.Abort();
        }

        if (stream != 0)
        {
            Bass.ChannelStop(stream);
            if (!Bass.StreamFree(stream) && sourceStream != 0)
                Bass.StreamFree(sourceStream);
        }

        streamSourceOwner?.Dispose();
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

            for (var deviceId = 1; Bass.GetDeviceInfo(deviceId, out var info); deviceId++)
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
            if (Stream == 0)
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
        if (Stream != 0)
        {
            UserVolume = volume;
        }

        UpdateActualVolume();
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
        VolumeNormalizationGain = Math.Clamp(
            gain,
            TrackVolumeNormalizer.MinNormalizationGain,
            TrackVolumeNormalizer.MaxNormalizationGain);
        UpdateActualVolume();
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

    public bool HasSegmentLoop => _state.Playback is { } playback &&
        Volatile.Read(ref playback.LoopSync) != 0 && Volatile.Read(ref playback.LoopStartBytes) >= 0;

    public bool SetSegmentLoop(TimeSpan start, TimeSpan end)
    {
        var playback = _state.Playback;
        if (playback == null || start < TimeSpan.Zero || end <= start)
            return false;

        var channel = playback.Channel;
        var length = Bass.ChannelGetLength(channel);
        var a = Bass.ChannelSeconds2Bytes(channel, start.TotalSeconds);
        var b = Bass.ChannelSeconds2Bytes(channel, end.TotalSeconds);
        if (length <= 0 || a < 0 || b <= a || a >= length)
            return false;

        ClearSegmentLoop();
        var atEnd = b >= length;
        var sync = Bass.ChannelSetSync(channel, SyncFlags.Mixtime | (atEnd ? SyncFlags.End : SyncFlags.Position),
            atEnd ? 0 : b, _loopSyncProc, playback.Generation);
        if (sync == 0)
            return false;

        Volatile.Write(ref playback.LoopStartBytes, a);
        Volatile.Write(ref playback.LoopSync, sync);
        return true;
    }

    public void ClearSegmentLoop()
    {
        var playback = _state.Playback;
        if (playback == null)
            return;
        var sync = Interlocked.Exchange(ref playback.LoopSync, 0);
        if (sync != 0)
            Bass.ChannelRemoveSync(playback.Channel, sync);
    }

    // Runs on the mixer thread. No UI work, allocations or playback restarts here.
    private void OnLoopBoundary(int handle, int channel, int data, IntPtr user)
    {
        var playback = _state.Playback;
        if (playback == null || playback.Channel != channel || playback.Generation != user ||
            Volatile.Read(ref playback.LoopSync) != handle)
            return;

        var start = Volatile.Read(ref playback.LoopStartBytes);
        if (start >= 0 && !Bass.ChannelSetPosition(channel, start))
            Volatile.Write(ref playback.LoopStartBytes, -1);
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
        if (Bass.ChannelSetPosition(playback.Channel, position) &&
            Volatile.Read(ref playback.Ended) != 0 &&
            position < Bass.ChannelGetLength(playback.Channel))
            Volatile.Write(ref playback.Ended, 0);
    }

    public TimeSpan GetDuration()
    {
        if (Stream == 0)
        {
            return TimeSpan.Zero;
        }

        var len = Bass.ChannelGetLength(Stream);
        return len < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Bass.ChannelBytes2Seconds(Stream, len));
    }

    public TimeSpan GetPosition()
    {
        if (Stream == 0)
        {
            return TimeSpan.Zero;
        }

        var pos = Bass.ChannelGetPosition(Stream);
        return pos < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Bass.ChannelBytes2Seconds(Stream, pos));
    }

    public void Dispose()
    {
        Stop();
    }

    private void UpdateActualVolume()
    {
        lock (_state.EffectsGate)
        {
            var stream = Stream;
            if (stream != 0)
            {
                var hasSpatialFx = StereoWidth > 0.001f || ReverbAmount > 0.001f || ChorusMix > 0.001f || EchoMix > 0.001f;
                var toneHeadroom = TransitionToneDepth > 0.001f ? 0.9f : 1.0f;
                var headroom = hasSpatialFx || CurrentEq.Any(g => g > 3f) ? 0.8f : 1.0f;
                var actualVolume = (float)Math.Pow(UserVolume, 2) * VolumeNormalizationGain * headroom * toneHeadroom *
                                   Math.Clamp(TransitionGain, 0f, 1.25f);
                // The composite gain can exceed 1.0 (normalization x transition x user volume). Digital
                // amplification past full scale clips at the DAC, and the volume attribute applies after
                // the output limiter, so clamp it to 1.0 to keep the limiter effective.
                Bass.ChannelSetAttribute(stream, ChannelAttribute.Volume, Math.Clamp(actualVolume, 0f, 1f));
            }
        }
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
            // A mix-time loop at EOF also triggers the ordinary end notification.
            (HasSegmentLoop && Bass.ChannelIsActive(channel) != PlaybackState.Stopped) ||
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

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150).ConfigureAwait(false);
                TryRecoverPlayback(playback, resumePlayback: true, automatic: true);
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
