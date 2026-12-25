using System;
using System.Threading.Tasks;
using KaMusic.Core.Playback;

namespace KugouAvaloniaPlayer.ViewModels;

public readonly record struct AudioOutputBackendSwitchResult(bool Changed, string? Error)
{
    public static AudioOutputBackendSwitchResult Unchanged => new(false, null);
    public static AudioOutputBackendSwitchResult Succeeded => new(true, null);
    public static AudioOutputBackendSwitchResult Failed(string error) => new(false, error);
}

public partial class PlayerViewModel
{
    /// <summary>
    ///     在核心播放引擎锁内切换底层音频输出后端，并在存在活动音轨时重载并恢复当前进度与播放状态；失败时回滚到原后端。
    /// </summary>
    public Task<string?> SwitchAudioOutputBackendAsync(
        Func<AudioOutputBackendSwitchResult> applyBackend,
        Func<string?> rollbackBackend)
    {
        ArgumentNullException.ThrowIfNull(applyBackend);
        ArgumentNullException.ThrowIfNull(rollbackBackend);

        return _engine.SwitchAudioOutputBackendAsync(
            () =>
            {
                var result = applyBackend();
                return new PlaybackOutputBackendSwitchResult(result.Changed, result.Error);
            },
            rollbackBackend);
    }
}
