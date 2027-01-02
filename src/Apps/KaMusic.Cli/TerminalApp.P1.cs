using KaMusic.Cli.Models;
using KaMusic.Cli.Services;
using KaMusic.Cli.Tui;
using KaMusic.Core.Library;
using KaMusic.Core.Lyrics;
using KaMusic.Core.Playback;

namespace KaMusic.Cli;

internal sealed record CommandPaletteEntry(
    string Title,
    string Category,
    string Hint,
    string Keywords,
    Func<Task> Execute);

// P1 终端交互扩展：本机 IPC 宿主、统一动作/命令面板、页内模糊与拼音过滤/排序、主题预设、沉浸页手动歌词浏览跳进度。
internal sealed partial class TerminalApp
{
    private const long ImmersiveLyricBrowseAutoRelockMs = 5_000;

    private static readonly TerminalThemePreset[] ThemePresets =
    [
        TerminalThemePreset.Default,
        TerminalThemePreset.Transparent,
        TerminalThemePreset.Nord,
        TerminalThemePreset.Dracula,
        TerminalThemePreset.Gruvbox
    ];

    private TerminalPlaybackIpcHost? _ipcHost;
    private bool _commandPaletteOpen;
    private readonly TextField _commandPaletteInput = new("输入命令、拼音首字母或英文关键词（如 sm / sleep / nord / sort）", 64);
    private int _commandPaletteIndex;
    private IReadOnlyList<CommandPaletteEntry> _commandPaletteFiltered = [];

    private readonly TextField _listFilterInput = new("输入歌名 / 歌手 / 专辑或拼音首字母", 64);
    private bool _listFilterEditing;
    private TrackSortField _listSortField = TrackSortField.Default;
    private bool _listSortDescending;

    private int _immersiveLyricBrowseIndex = -1;
    private long _immersiveLyricBrowseUntilTick;

    private bool HasActiveListFilter => !string.IsNullOrWhiteSpace(_listFilterInput.Text);
    private bool HasActiveListSort => _listSortField != TrackSortField.Default || _listSortDescending;

    private void InitializeP1()
    {
        _playback.StateNotice += message => _dispatcher.Post(() =>
        {
            _status = message;
            RequestRender();
        });

        _ipcHost = new TerminalPlaybackIpcHost(
            _playback,
            _lyrics,
            _data,
            _dispatcher,
            _updater.CurrentVersion);
    }

    private void StartP1Services()
    {
        _ipcHost?.SetEnabled(_settings.EnableLocalIpcControl);
    }

    private void DisposeP1()
    {
        _ipcHost?.Dispose();
        _ipcHost = null;
    }

    private void SyncIpcSnapshot(PlaybackStateSnapshot snapshot)
    {
        _ipcHost?.SyncSnapshot(snapshot);
    }

    private void CycleThemePreset(int direction = 1)
    {
        var idx = Array.IndexOf(ThemePresets, _settings.ThemePreset);
        if (idx < 0)
            idx = 0;

        idx = (idx + direction + ThemePresets.Length) % ThemePresets.Length;
        SetThemePreset(ThemePresets[idx]);
    }

    private void SetThemePreset(TerminalThemePreset preset)
    {
        _settings.ThemePreset = preset;
        _settingsStore.Save(_settings);
        ApplyTheme();
        _renderer.Invalidate();
        _status = $"主题预设：{Theme.DisplayName(preset)}";
    }

    private void ToggleLocalIpcControl()
    {
        _settings.EnableLocalIpcControl = !_settings.EnableLocalIpcControl;
        _settingsStore.Save(_settings);
        _ipcHost?.SetEnabled(_settings.EnableLocalIpcControl);
        _status = _settings.EnableLocalIpcControl
            ? "本机 IPC 联动控制已开启"
            : "本机 IPC 联动控制已关闭";
    }

    private bool IsListFilterApplicable()
    {
        if (_isImmersive || _page is TerminalPage.Settings or TerminalPage.Account or TerminalPage.PersonalFm)
            return false;

        if (IsExploreCardViewActive() || IsHistoryViewActive())
            return false;

        if (_openedSinger != null && _openedPlaylist == null)
            return false;

        if (IsSearchViewActive())
            return _searchTab is TerminalSearchTab.Songs or TerminalSearchTab.Playlists or TerminalSearchTab.Albums;

        return true;
    }

    private IReadOnlyList<TerminalSongItem> GetVisibleSongs(IReadOnlyList<TerminalSongItem> source)
    {
        if (!HasActiveListFilter && !HasActiveListSort)
            return source;

        return TrackListQuery.FilterAndSort(
            source,
            _listFilterInput.Text,
            _listSortField,
            _listSortDescending,
            static s => s.Name,
            static s => s.Singer,
            static s => s.AlbumName,
            static s => s.DurationSeconds);
    }

    private IReadOnlyList<TerminalPlaylistItem> GetVisiblePlaylists(IReadOnlyList<TerminalPlaylistItem> source)
    {
        if (!HasActiveListFilter)
            return source;

        var query = _listFilterInput.Text;
        var filtered = new List<TerminalPlaylistItem>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            if (TrackListQuery.Matches(query, source[i].Name, source[i].Subtitle))
                filtered.Add(source[i]);
        }

        return filtered;
    }

    private string FormatSortLabel()
    {
        if (!HasActiveListSort)
            return "";

        var fieldName = _listSortField switch
        {
            TrackSortField.Title => "歌名",
            TrackSortField.Artist => "歌手",
            TrackSortField.Album => "专辑",
            TrackSortField.Duration => "时长",
            _ => "默认"
        };
        return _listSortDescending ? $"{fieldName}↓" : $"{fieldName}↑";
    }

    private void ClearListFilterAndSort(bool resetSort = true)
    {
        _listFilterInput.Text = "";
        _listFilterEditing = false;
        if (resetSort)
        {
            _listSortField = TrackSortField.Default;
            _listSortDescending = false;
        }
    }

    private void OpenInlineFilter()
    {
        if (!IsListFilterApplicable())
        {
            _status = "当前页面不支持页内列表筛选";
            return;
        }

        _focus = FocusZone.Content;
        _listFilterEditing = true;
        _selectedIndex = 0;
        _status = "页内筛选模式：输入关键词或拼音首字母（Enter 确认，Esc 清除）";
    }

    private bool HandleInlineFilterKey(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _listFilterInput.Text = "";
            _listFilterEditing = false;
            _selectedIndex = 0;
            _status = "已清除页内筛选";
            return true;
        }

        if (key.Key == ConsoleKey.Enter)
        {
            _listFilterEditing = false;
            _selectedIndex = 0;
            _status = HasActiveListFilter
                ? $"筛选「{_listFilterInput.Text}」：匹配 {CurrentListCount()} 项（Esc 清除）"
                : "已退出页内筛选";
            return true;
        }

        if (_listFilterInput.HandleKey(key))
        {
            _selectedIndex = 0;
            return true;
        }

        return false;
    }

    private void SetListSort(TrackSortField field, bool? descending = null)
    {
        _listSortField = field;
        if (descending.HasValue)
            _listSortDescending = descending.Value;
        else if (field == TrackSortField.Default)
            _listSortDescending = false;

        _selectedIndex = 0;
        _status = HasActiveListSort ? $"列表排序：{FormatSortLabel()}" : "已恢复默认排序";
    }

    private void OpenCommandPalette()
    {
        _commandPaletteOpen = true;
        _commandPaletteInput.Text = "";
        _commandPaletteIndex = 0;
        RefreshCommandPaletteItems();
    }

    private void RefreshCommandPaletteItems()
    {
        var all = BuildCommandPaletteActions();
        var query = _commandPaletteInput.Text;
        if (string.IsNullOrWhiteSpace(query))
        {
            _commandPaletteFiltered = all;
        }
        else
        {
            var matched = new List<CommandPaletteEntry>(all.Count);
            foreach (var item in all)
            {
                if (TrackListQuery.Matches(query, item.Title, item.Category, item.Keywords))
                    matched.Add(item);
            }

            _commandPaletteFiltered = matched;
        }

        _commandPaletteIndex = Math.Clamp(_commandPaletteIndex, 0, Math.Max(0, _commandPaletteFiltered.Count - 1));
    }

    private async Task HandleCommandPaletteKeyAsync(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.Escape:
                _commandPaletteOpen = false;
                _renderer.Invalidate();
                return;
            case ConsoleKey.UpArrow:
                if (_commandPaletteFiltered.Count > 0)
                    _commandPaletteIndex = (_commandPaletteIndex - 1 + _commandPaletteFiltered.Count) % _commandPaletteFiltered.Count;
                return;
            case ConsoleKey.DownArrow:
                if (_commandPaletteFiltered.Count > 0)
                    _commandPaletteIndex = (_commandPaletteIndex + 1) % _commandPaletteFiltered.Count;
                return;
            case ConsoleKey.PageUp:
                _commandPaletteIndex = Math.Max(0, _commandPaletteIndex - 8);
                return;
            case ConsoleKey.PageDown:
                _commandPaletteIndex = Math.Min(Math.Max(0, _commandPaletteFiltered.Count - 1), _commandPaletteIndex + 8);
                return;
            case ConsoleKey.Enter:
                if (_commandPaletteIndex >= 0 && _commandPaletteIndex < _commandPaletteFiltered.Count)
                {
                    var selected = _commandPaletteFiltered[_commandPaletteIndex];
                    _commandPaletteOpen = false;
                    _renderer.Invalidate();
                    await selected.Execute();
                }
                else
                {
                    _commandPaletteOpen = false;
                    _renderer.Invalidate();
                }

                return;
        }

        if (_commandPaletteInput.HandleKey(key))
        {
            _commandPaletteIndex = 0;
            RefreshCommandPaletteItems();
        }
    }

    private IReadOnlyList<CommandPaletteEntry> BuildCommandPaletteActions()
    {
        var sleep = _playback.SleepTimerSnapshot;
        var list = new List<CommandPaletteEntry>(36)
        {
            // 睡眠定时
            new("睡眠定时：15 分钟后暂停", "定时", sleep.IsActive ? sleep.FormatBadge() : "15m", "sleep timer 15m 睡眠 定时", () =>
            {
                _playback.SetSleepTimerMinutes(15);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("睡眠定时：30 分钟后暂停", "定时", "30m", "sleep timer 30m 睡眠 定时", () =>
            {
                _playback.SetSleepTimerMinutes(30);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("睡眠定时：45 分钟后暂停", "定时", "45m", "sleep timer 45m 睡眠 定时", () =>
            {
                _playback.SetSleepTimerMinutes(45);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("睡眠定时：60 分钟后暂停", "定时", "60m", "sleep timer 60m 睡眠 定时", () =>
            {
                _playback.SetSleepTimerMinutes(60);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("睡眠定时：播完当前曲停止", "定时", sleep.Mode == SleepTimerMode.AfterCurrentTrack ? "已启用" : "track", "sleep track current 播完 当前曲", () =>
            {
                _playback.SetSleepTimerAfterCurrentTrack();
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new($"睡眠定时：切换尾声渐弱淡出（当前{(sleep.FadeOutEnabled ? "开" : "关")}）", "定时", "15s 淡出", "sleep fade 淡出 渐弱", () =>
            {
                _playback.ToggleSleepTimerFadeOut();
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            })
        };

        if (sleep.IsActive)
        {
            list.Add(new("睡眠定时：取消当前定时", "定时", sleep.FormatBadge(), "sleep off cancel 取消 定时", () =>
            {
                _playback.CancelSleepTimer();
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }));
        }

        // 歌词时间轴偏移
        var trackOffsetDisplay = LyricOffsetStore.FormatOffsetSeconds(_playback.CurrentTrackLyricOffsetMs);
        var globalOffsetDisplay = LyricOffsetStore.FormatOffsetSeconds(_playback.GlobalLyricOffsetMs);
        list.AddRange(
        [
            new("单曲歌词提前 +0.2 秒", "歌词", $"当前 {trackOffsetDisplay}", "lyric offset +200 提前 歌词 偏移", () =>
            {
                _playback.AdjustCurrentTrackLyricOffsetMs(200);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("单曲歌词延后 -0.2 秒", "歌词", $"当前 {trackOffsetDisplay}", "lyric offset -200 延后 歌词 偏移", () =>
            {
                _playback.AdjustCurrentTrackLyricOffsetMs(-200);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("重置当前歌曲歌词偏移", "歌词", "0.0s", "lyric offset reset 重置 归零", () =>
            {
                _playback.ResetCurrentTrackLyricOffset();
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("全局歌词偏移 +0.2 秒（蓝牙补偿）", "歌词", $"全局 {globalOffsetDisplay}", "global lyric offset +200 蓝牙", () =>
            {
                _playback.AdjustGlobalLyricOffsetMs(200);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("全局歌词偏移 -0.2 秒（蓝牙补偿）", "歌词", $"全局 {globalOffsetDisplay}", "global lyric offset -200 蓝牙", () =>
            {
                _playback.AdjustGlobalLyricOffsetMs(-200);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("重置全局歌词偏移", "歌词", "0.0s", "global lyric offset reset 重置", () =>
            {
                _playback.SetGlobalLyricOffsetMs(0);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),

            // 列表筛选与排序
            new("页内模糊与拼音筛选", "列表", "\\ 或 Ctrl+F", "filter search pinyin 筛选 过滤 拼音", () =>
            {
                OpenInlineFilter();
                return Task.CompletedTask;
            }),
            new("清除页内筛选与排序", "列表", FormatSortLabel(), "clear filter reset sort 清除", () =>
            {
                ClearListFilterAndSort(resetSort: true);
                _selectedIndex = 0;
                _status = "已清除页内筛选与排序";
                return Task.CompletedTask;
            }),
            new("排序：恢复默认顺序", "排序", _listSortField == TrackSortField.Default ? "当前" : "", "sort default 默认 排序", () =>
            {
                SetListSort(TrackSortField.Default, false);
                return Task.CompletedTask;
            }),
            new("排序：按歌名 (A-Z / 拼音)", "排序", _listSortField == TrackSortField.Title ? FormatSortLabel() : "", "sort title name 歌名 排序", () =>
            {
                SetListSort(TrackSortField.Title, false);
                return Task.CompletedTask;
            }),
            new("排序：按歌手 (A-Z / 拼音)", "排序", _listSortField == TrackSortField.Artist ? FormatSortLabel() : "", "sort artist singer 歌手 排序", () =>
            {
                SetListSort(TrackSortField.Artist, false);
                return Task.CompletedTask;
            }),
            new("排序：按专辑", "排序", _listSortField == TrackSortField.Album ? FormatSortLabel() : "", "sort album 专辑 排序", () =>
            {
                SetListSort(TrackSortField.Album, false);
                return Task.CompletedTask;
            }),
            new("排序：按歌曲时长", "排序", _listSortField == TrackSortField.Duration ? FormatSortLabel() : "", "sort duration time 时长 排序", () =>
            {
                SetListSort(TrackSortField.Duration, false);
                return Task.CompletedTask;
            }),
            new("排序：反转升序 / 降序", "排序", _listSortDescending ? "当前降序" : "当前升序", "sort reverse desc asc 倒序 反转", () =>
            {
                SetListSort(_listSortField, !_listSortDescending);
                return Task.CompletedTask;
            }),

            // 音频、队列与交互
            new("切换音频输出设备", "音频", _playback.GetCurrentOutputDeviceName(), "device output speaker headphone 设备 耳机", () =>
            {
                _playback.CycleOutputDevice(1);
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new($"切换设备断开自动暂停（当前{(_playback.PauseOnOutputDeviceDisconnect ? "开" : "关")}）", "音频", "防外放", "disconnect pause headphone 防社死 断开", () =>
            {
                _playback.TogglePauseOnOutputDeviceDisconnect();
                _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new($"切换本机 IPC 联动控制（当前{(_settings.EnableLocalIpcControl ? "开" : "关")}）", "联动", "CLI/桌面互斥", "ipc remote control 联动 互斥", () =>
            {
                ToggleLocalIpcControl();
                return Task.CompletedTask;
            }),
            new("查看当前/选中歌曲热评", "互动", "w", "comment 热评 评论", OpenCommentsModalAsync),
            new("清空播放队列", "队列", $"当前 {_playback.Queue.Count} 首", "clear queue 清空 队列", () =>
            {
                if (_playback.ClearQueue())
                    _status = _playback.StatusMessage;
                return Task.CompletedTask;
            }),
            new("撤回清空播放队列", "队列", _playback.CanUndoClearQueue ? "可撤回" : "无快照", "undo queue 撤回", async () =>
            {
                await _playback.UndoClearQueueAsync();
                _status = _playback.StatusMessage;
            }),

            // 主题预设
            new("主题预设：默认 (Default)", "主题", _settings.ThemePreset == TerminalThemePreset.Default ? "当前" : "", "theme default 默认 主题", () =>
            {
                SetThemePreset(TerminalThemePreset.Default);
                return Task.CompletedTask;
            }),
            new("主题预设：透明 (Transparent)", "主题", _settings.ThemePreset == TerminalThemePreset.Transparent ? "当前" : "透出终端壁纸", "theme transparent 透明 主题", () =>
            {
                SetThemePreset(TerminalThemePreset.Transparent);
                return Task.CompletedTask;
            }),
            new("主题预设：Nord", "主题", _settings.ThemePreset == TerminalThemePreset.Nord ? "当前" : "北欧冷蓝", "theme nord 主题", () =>
            {
                SetThemePreset(TerminalThemePreset.Nord);
                return Task.CompletedTask;
            }),
            new("主题预设：Dracula", "主题", _settings.ThemePreset == TerminalThemePreset.Dracula ? "当前" : "德古拉暗紫", "theme dracula 主题", () =>
            {
                SetThemePreset(TerminalThemePreset.Dracula);
                return Task.CompletedTask;
            }),
            new("主题预设：Gruvbox", "主题", _settings.ThemePreset == TerminalThemePreset.Gruvbox ? "当前" : "复古暖棕", "theme gruvbox 主题", () =>
            {
                SetThemePreset(TerminalThemePreset.Gruvbox);
                return Task.CompletedTask;
            })
        ]);

        return list;
    }

    private bool IsImmersiveLyricBrowsing()
    {
        if (_immersiveLyricBrowseIndex < 0)
            return false;

        if (_lyrics.LineCount == 0 || Environment.TickCount64 >= _immersiveLyricBrowseUntilTick)
        {
            _immersiveLyricBrowseIndex = -1;
            return false;
        }

        return true;
    }

    private void StepImmersiveLyricBrowse(int delta, PlaybackStateSnapshot snapshot)
    {
        var count = _lyrics.LineCount;
        if (count == 0)
            return;

        if (!IsImmersiveLyricBrowsing())
        {
            var active = _lyrics.FindActiveLineIndex(snapshot.Position, snapshot.EffectiveLyricOffsetMs);
            _immersiveLyricBrowseIndex = active >= 0 ? active : 0;
        }

        _immersiveLyricBrowseIndex = Math.Clamp(_immersiveLyricBrowseIndex + delta, 0, count - 1);
        _immersiveLyricBrowseUntilTick = Environment.TickCount64 + ImmersiveLyricBrowseAutoRelockMs;
    }

    private bool CommitImmersiveLyricBrowse()
    {
        if (!IsImmersiveLyricBrowsing())
            return false;

        var line = _lyrics.GetLineAt(_immersiveLyricBrowseIndex);
        _immersiveLyricBrowseIndex = -1;
        if (line == null)
            return false;

        _playback.SeekToLyricLine(line.StartTime);
        _status = _playback.StatusMessage;
        return true;
    }

    private void CancelImmersiveLyricBrowse()
    {
        _immersiveLyricBrowseIndex = -1;
        _immersiveLyricBrowseUntilTick = 0;
    }

    private IReadOnlyList<TerminalLyricLineView>? GetImmersiveLyricOverride(PlaybackStateSnapshot snapshot)
    {
        if (!IsImmersiveLyricBrowsing())
            return null;

        return _lyrics.GetRichWindowCenteredAt(
            _immersiveLyricBrowseIndex,
            snapshot.Position,
            snapshot.LyricMode,
            radius: 5,
            offsetMs: snapshot.EffectiveLyricOffsetMs);
    }
}
