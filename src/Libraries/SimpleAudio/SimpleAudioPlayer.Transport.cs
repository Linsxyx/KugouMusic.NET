using ManagedBass;
using ManagedBass.Fx;
using SimpleAudio.Codecs;

namespace SimpleAudio;

public partial class SimpleAudioPlayer : IDisposable
{
    public string? LastErrorDetail { get; private set; }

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
            pendingAbortable: pendingAbortable);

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
        IAbortableStreamSource? pendingAbortable = null)
    {
        Stop();
        LastErrorDetail = null;

        var flags = BassFlags.Default | BassFlags.Float;
        var sourceFlags = flags | BassFlags.Decode;
        int deviceSpeakers;
        int generation;
        lock (BassDeviceGate)
        {
            if (_selectedAsioOutput != null)
                sourceFlags |= BassFlags.AsyncFile;

            if (!TryInitializeStreamDevice(_selectedAsioOutput))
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
                    var asioOutput = _selectedAsioOutput;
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
                        if (asioOutput != null && !asioOutput.AddSource(tempoStream, EndSyncProc = EndSync))
                        {
                            openError = $"ASIO 混音流添加音轨失败: {Bass.LastError}";
                            EndSyncProc = null;
                            Bass.StreamFree(tempoStream);
                            owner?.Dispose();
                            return FailStreamLoad(sourceDescription, openError);
                        }

                        _state.AsioOutput = asioOutput;
                        Stream = tempoStream;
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
            return FailStreamLoad(sourceDescription, openError);
        }

        if (Volatile.Read(ref _state.LoadGeneration) != generation || Stream != createdStream)
        {
            return false;
        }

        if (_state.AsioOutput == null)
        {
            SyncProcedure endSync = EndSync;
            EndSyncProc = endSync;
            Bass.ChannelSetSync(createdStream, SyncFlags.End, 0, endSync, IntPtr.Zero);

            // 监听系统音频设备失效（如蓝牙断开、休眠唤醒或 CoreAudio/WASAPI 重置）。
            SyncProcedure deviceFailSync = DeviceFailSync;
            DeviceFailSyncProc = deviceFailSync;
            Bass.ChannelSetSync(createdStream, SyncFlags.Stop | SyncFlags.Thread, 0, deviceFailSync, IntPtr.Zero);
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
        var detail = string.IsNullOrWhiteSpace(error) ? string.Empty : $", detail={error}";
        LastErrorDetail =
            $"BASS CreateStream 失败: path={sourceDescription}, extension={Path.GetExtension(sourceDescription)}, error={Bass.LastError}{detail}";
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
        if (Stream == 0 || _state.SourceChannelCount <= 2)
            return false;

        var reloadSource = _state.ReloadableSourcePath;
        if (string.IsNullOrWhiteSpace(reloadSource))
            return false;

        if (!File.Exists(reloadSource) && !RemoteAudioCache.TryGetCachedFilePath(reloadSource, out reloadSource))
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
        if (_state.AsioOutput != null)
            return TryRecoverPlayback(resumePlayback: true);

        var stream = Stream;
        if (stream == 0)
        {
            return false;
        }

        if (Bass.ChannelPlay(stream))
        {
            return true;
        }

        var error = Bass.LastError;
        if (error is Errors.Start or Errors.Device or Errors.Init or Errors.NotPlaying or Errors.Driver)
        {
            if (TryRecoverPlayback(resumePlayback: true))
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
    public bool TryRecoverPlayback(bool resumePlayback = true)
    {
        lock (BassDeviceGate)
        {
            var stream = Stream;
            if (stream == 0)
            {
                return false;
            }

            if (_state.AsioOutput is { } asioOutput)
            {
                if (!resumePlayback)
                    return true;

                var played = asioOutput.Play(stream, out var asioError);
                LastErrorDetail = asioError;
                return played;
            }

            var currentDevice = Bass.ChannelGetDevice(stream);
            if (currentDevice > 0)
            {
                Bass.CurrentDevice = currentDevice;
                Bass.Start();
            }

            if (resumePlayback && Bass.ChannelPlay(stream))
            {
                return true;
            }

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

            return !resumePlayback || Bass.ChannelPlay(stream);
        }
    }

    public void Pause()
    {
        var stream = Stream;
        if (stream == 0)
            return;

        if (_state.AsioOutput != null)
            AsioOutput.Pause(stream);
        else if (IsPlaying)
            Bass.ChannelPause(stream);
    }

    public void Stop()
    {
        int stream;
        int sourceStream;
        AsioOutput? asioOutput;
        SyncProcedure? endSync;
        IDisposable? streamSourceOwner;
        IAbortableStreamSource? pendingAbortable;
        lock (BassDeviceGate)
        {
            Interlocked.Increment(ref _state.LoadGeneration);
            pendingAbortable = _state.PendingAbortableSource;
            _state.PendingAbortableSource = null;

            stream = Stream;
            sourceStream = SourceStream;
            asioOutput = _state.AsioOutput;
            endSync = EndSyncProc;
            Stream = 0;
            SourceStream = 0;
            _state.AsioOutput = null;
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
            if (asioOutput == null)
                Bass.ChannelStop(stream);
            if (!Bass.StreamFree(stream) && sourceStream != 0)
                Bass.StreamFree(sourceStream);
            GC.KeepAlive(endSync);
        }

        if (asioOutput != null)
        {
            lock (BassDeviceGate)
            {
                asioOutput.ReleaseSource();
                ReleaseUnusedAsioOutput(asioOutput);
            }
        }

        streamSourceOwner?.Dispose();
    }

    public static void Free()
    {
        lock (BassDeviceGate)
        {
            var asioOutput = _selectedAsioOutput;
            _selectedAsioOutput = null;
            if (asioOutput != null)
                ReleaseUnusedAsioOutput(asioOutput);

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
        var switched = false;
        lock (BassDeviceGate)
        {
            if (!TryInitializeOutputDevice(deviceId, out var actualDeviceId))
            {
                LastErrorDetail = $"音频输出设备切换失败，device={deviceId}";
                return false;
            }

            _preferredOutputDeviceId = deviceId;
            if (Stream == 0 || _state.AsioOutput != null)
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

    public void SetPosition(TimeSpan time)
    {
        var stream = Stream;
        if (stream == 0)
        {
            return;
        }

        var positionBytes = Bass.ChannelSeconds2Bytes(stream, time.TotalSeconds);
        if (positionBytes >= 0)
        {
            SetStreamPosition(stream, positionBytes);
        }
    }

    public void SetPosition(double percentage)
    {
        var stream = Stream;
        if (stream == 0)
        {
            return;
        }

        var len = Bass.ChannelGetLength(stream);
        if (len > 0)
        {
            var pos = (long)(len * Math.Clamp(percentage, 0.0, 1.0));
            SetStreamPosition(stream, pos);
        }
    }

    public TimeSpan GetDuration()
    {
        var stream = Stream;
        if (stream == 0)
        {
            return TimeSpan.Zero;
        }

        var len = Bass.ChannelGetLength(stream);
        return len < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Bass.ChannelBytes2Seconds(stream, len));
    }

    public TimeSpan GetPosition()
    {
        var stream = Stream;
        if (stream == 0)
        {
            return TimeSpan.Zero;
        }

        var pos = _state.AsioOutput != null ? AsioOutput.GetPosition(stream) : Bass.ChannelGetPosition(stream);
        return pos < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Bass.ChannelBytes2Seconds(stream, pos));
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
        if (Stream == channel)
            PlaybackEnded?.Invoke();
    }

    private void DeviceFailSync(int handle, int channel, int data, IntPtr user)
    {
        if (channel == 0 || Interlocked.CompareExchange(ref _state.IsRecoveringDevice, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150).ConfigureAwait(false);
                if (Stream != channel)
                {
                    return;
                }

                TryRecoverPlayback(resumePlayback: true);
            }
            catch
            {
                // Best-effort device recovery.
            }
            finally
            {
                Interlocked.Exchange(ref _state.IsRecoveringDevice, 0);
            }
        });
    }

    private static string GetBassPluginName(string baseName)
    {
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
