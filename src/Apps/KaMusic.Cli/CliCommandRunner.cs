using System.Globalization;
using System.Text.Json;
using KaMusic.Core.Ipc;
using KaMusic.Core.Lyrics;

namespace KaMusic.Cli;

/// <summary>
///     非交互 CLI 子命令分发器：在音频引擎初始化前拦截并处理 status / 播放控制 / lyrics --follow / Shell 补全，
///     保持毫秒级冷启动，不初始化 BASS，且完全兼容 NativeAOT（零反射）。
/// </summary>
internal static class CliCommandRunner
{
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitNotRunning = 2;

    private static readonly HashSet<string> KnownCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status",
        "play",
        "pause",
        "toggle",
        "next",
        "prev",
        "previous",
        "like",
        "seek",
        "vol",
        "volume",
        "sleep",
        "lyric-offset",
        "lyrics",
        "completions",
        "help",
        "-h",
        "--help"
    };

    public static bool IsSubcommand(string[] args) =>
        args.Length > 0 && KnownCommands.Contains(args[0]);

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        string? ipcBaseDir = null,
        CancellationToken ct = default)
    {
        var outWriter = stdout ?? Console.Out;
        var errWriter = stderr ?? Console.Error;

        if (args.Length == 0)
            return ExitOk;

        var cmd = args[0].Trim().ToLowerInvariant();
        string? targetRole = null;
        var asJson = false;
        var follow = false;
        var unlike = false;
        var positional = new List<string>();

        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (string.Equals(token, "--json", StringComparison.OrdinalIgnoreCase))
            {
                asJson = true;
            }
            else if (string.Equals(token, "--follow", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "-f", StringComparison.OrdinalIgnoreCase))
            {
                follow = true;
            }
            else if (string.Equals(token, "--unlike", StringComparison.OrdinalIgnoreCase))
            {
                unlike = true;
            }
            else if (string.Equals(token, "--target", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                targetRole = args[++i];
            }
            else if (token.StartsWith("--target=", StringComparison.OrdinalIgnoreCase))
            {
                targetRole = token["--target=".Length..];
            }
            else if (string.Equals(token, "--ipc-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                ipcBaseDir = args[++i];
            }
            else if (token.StartsWith("--ipc-dir=", StringComparison.OrdinalIgnoreCase))
            {
                ipcBaseDir = token["--ipc-dir=".Length..];
            }
            else
            {
                positional.Add(token);
            }
        }

        switch (cmd)
        {
            case "help":
            case "-h":
            case "--help":
                WriteHelp(outWriter);
                return ExitOk;

            case "completions":
                return HandleCompletions(positional, outWriter, errWriter);

            case "status":
                return await HandleStatusAsync(asJson, targetRole, ipcBaseDir, outWriter, ct).ConfigureAwait(false);

            case "lyrics":
                return await HandleLyricsAsync(follow, asJson, targetRole, ipcBaseDir, outWriter, errWriter, ct).ConfigureAwait(false);

            case "play":
                return await SendControlAsync(new IpcRequest { Cmd = IpcCommands.Play }, asJson, targetRole, ipcBaseDir, outWriter, errWriter, ct).ConfigureAwait(false);

            case "pause":
                return await SendControlAsync(new IpcRequest { Cmd = IpcCommands.Pause }, asJson, targetRole, ipcBaseDir, outWriter, errWriter, ct).ConfigureAwait(false);

            case "toggle":
                return await SendControlAsync(new IpcRequest { Cmd = IpcCommands.Toggle }, asJson, targetRole, ipcBaseDir, outWriter, errWriter, ct).ConfigureAwait(false);

            case "next":
                return await SendControlAsync(new IpcRequest { Cmd = IpcCommands.Next }, asJson, targetRole, ipcBaseDir, outWriter, errWriter, ct).ConfigureAwait(false);

            case "prev":
            case "previous":
                return await SendControlAsync(new IpcRequest { Cmd = IpcCommands.Prev }, asJson, targetRole, ipcBaseDir, outWriter, errWriter, ct).ConfigureAwait(false);

            case "like":
                return await SendControlAsync(
                    new IpcRequest { Cmd = IpcCommands.Like, Arg = unlike ? "unlike" : "toggle" },
                    asJson,
                    targetRole,
                    ipcBaseDir,
                    outWriter,
                    errWriter,
                    ct).ConfigureAwait(false);

            case "seek":
                if (positional.Count == 0)
                {
                    await errWriter.WriteLineAsync("用法: kamusic seek <+10|-10|01:20|90>").ConfigureAwait(false);
                    return ExitError;
                }

                return await SendControlAsync(
                    new IpcRequest { Cmd = IpcCommands.Seek, Arg = positional[0] },
                    asJson,
                    targetRole,
                    ipcBaseDir,
                    outWriter,
                    errWriter,
                    ct).ConfigureAwait(false);

            case "vol":
            case "volume":
                if (positional.Count == 0)
                {
                    await errWriter.WriteLineAsync("用法: kamusic vol <0..100|+5|-5>").ConfigureAwait(false);
                    return ExitError;
                }

                return await SendControlAsync(
                    new IpcRequest { Cmd = IpcCommands.Volume, Arg = positional[0] },
                    asJson,
                    targetRole,
                    ipcBaseDir,
                    outWriter,
                    errWriter,
                    ct).ConfigureAwait(false);

            case "sleep":
                if (positional.Count == 0)
                {
                    await errWriter.WriteLineAsync("用法: kamusic sleep <off|track|15m|30>").ConfigureAwait(false);
                    return ExitError;
                }

                return await SendControlAsync(
                    new IpcRequest { Cmd = IpcCommands.Sleep, Arg = positional[0] },
                    asJson,
                    targetRole,
                    ipcBaseDir,
                    outWriter,
                    errWriter,
                    ct).ConfigureAwait(false);

            case "lyric-offset":
                if (positional.Count == 0)
                {
                    await errWriter.WriteLineAsync("用法: kamusic lyric-offset <+200|-200|reset>").ConfigureAwait(false);
                    return ExitError;
                }

                return await SendControlAsync(
                    new IpcRequest { Cmd = IpcCommands.LyricOffset, Arg = positional[0] },
                    asJson,
                    targetRole,
                    ipcBaseDir,
                    outWriter,
                    errWriter,
                    ct).ConfigureAwait(false);

            default:
                await errWriter.WriteLineAsync($"未知子命令：{args[0]}，运行 `kamusic --help` 查看用法。").ConfigureAwait(false);
                return ExitError;
        }
    }

    private static async Task<int> HandleStatusAsync(
        bool asJson,
        string? targetRole,
        string? ipcBaseDir,
        TextWriter outWriter,
        CancellationToken ct)
    {
        var (connected, response) = await LocalPlaybackIpcClient
            .SendAsync(new IpcRequest { Cmd = IpcCommands.Status }, targetRole, ipcBaseDir, ct: ct)
            .ConfigureAwait(false);

        if (!connected || response?.Status == null)
        {
            if (asJson)
            {
                await outWriter.WriteLineAsync("{\"running\":false,\"state\":\"stopped\"}").ConfigureAwait(false);
            }
            else
            {
                await outWriter.WriteLineAsync("未检测到运行中的 KaMusic 实例（stopped）").ConfigureAwait(false);
            }

            return ExitOk;
        }

        var status = response.Status;
        if (asJson)
        {
            var json = JsonSerializer.Serialize(status, IpcJsonContext.Default.IpcStatusSnapshot);
            await outWriter.WriteLineAsync(json).ConfigureAwait(false);
            return ExitOk;
        }

        var title = string.IsNullOrWhiteSpace(status.Title) ? "未选择曲目" : $"{status.Title} - {status.Artist}";
        var pos = FormatDuration(status.PositionSeconds);
        var dur = FormatDuration(status.DurationSeconds);
        var volPct = (int)Math.Round(status.Volume * 100);
        await outWriter.WriteLineAsync($"[{status.Role}:{status.Pid}] {status.State}  {title}").ConfigureAwait(false);
        await outWriter.WriteLineAsync($"进度: {pos} / {dur}   音量: {volPct}%   倍速: {status.PlaybackSpeed:0.##}x   队列: {status.QueueCount}").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(status.SleepTimerRemaining))
            await outWriter.WriteLineAsync($"睡眠定时: {status.SleepTimerRemaining}").ConfigureAwait(false);
        if (status.LyricOffsetMs != 0)
            await outWriter.WriteLineAsync($"歌词偏移: {LyricOffsetStore.FormatOffsetSeconds(status.LyricOffsetMs)}").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(status.CurrentLyricLine))
        {
            var lyricLine = string.IsNullOrWhiteSpace(status.CurrentLyricTranslation)
                ? status.CurrentLyricLine
                : $"{status.CurrentLyricLine} / {status.CurrentLyricTranslation}";
            await outWriter.WriteLineAsync($"歌词: {lyricLine}").ConfigureAwait(false);
        }

        return ExitOk;
    }

    private static async Task<int> HandleLyricsAsync(
        bool follow,
        bool asJson,
        string? targetRole,
        string? ipcBaseDir,
        TextWriter outWriter,
        TextWriter errWriter,
        CancellationToken ct)
    {
        if (follow)
        {
            var connected = await LocalPlaybackIpcClient.SubscribeAsync(
                IpcTopics.Lyrics,
                async msg =>
                {
                    if (msg.LyricEvent == null)
                        return;

                    if (asJson)
                    {
                        var json = JsonSerializer.Serialize(msg.LyricEvent, IpcJsonContext.Default.IpcLyricEvent);
                        await outWriter.WriteLineAsync(json).ConfigureAwait(false);
                    }
                    else
                    {
                        var line = string.IsNullOrWhiteSpace(msg.LyricEvent.Translation)
                            ? msg.LyricEvent.Line
                            : $"{msg.LyricEvent.Line} / {msg.LyricEvent.Translation}";
                        await outWriter.WriteLineAsync(line).ConfigureAwait(false);
                    }

                    await outWriter.FlushAsync(ct).ConfigureAwait(false);
                },
                targetRole,
                ipcBaseDir,
                ct).ConfigureAwait(false);

            if (!connected)
            {
                await WriteNotRunningAsync(asJson, outWriter, errWriter).ConfigureAwait(false);
                return ExitNotRunning;
            }

            return ExitOk;
        }

        var (ok, response) = await LocalPlaybackIpcClient
            .SendAsync(new IpcRequest { Cmd = IpcCommands.Lyrics }, targetRole, ipcBaseDir, ct: ct)
            .ConfigureAwait(false);

        if (!ok || response == null)
        {
            await WriteNotRunningAsync(asJson, outWriter, errWriter).ConfigureAwait(false);
            return ExitNotRunning;
        }

        if (asJson)
        {
            var json = JsonSerializer.Serialize(response, IpcJsonContext.Default.IpcResponse);
            await outWriter.WriteLineAsync(json).ConfigureAwait(false);
            return ExitOk;
        }

        if (!string.IsNullOrWhiteSpace(response.LyricsLrc))
            await outWriter.WriteLineAsync(response.LyricsLrc).ConfigureAwait(false);
        else if (!string.IsNullOrWhiteSpace(response.Status?.CurrentLyricLine))
            await outWriter.WriteLineAsync(response.Status.CurrentLyricLine).ConfigureAwait(false);
        else
            await outWriter.WriteLineAsync("暂无歌词").ConfigureAwait(false);

        return ExitOk;
    }

    private static async Task<int> SendControlAsync(
        IpcRequest request,
        bool asJson,
        string? targetRole,
        string? ipcBaseDir,
        TextWriter outWriter,
        TextWriter errWriter,
        CancellationToken ct)
    {
        var (connected, response) = await LocalPlaybackIpcClient
            .SendAsync(request, targetRole, ipcBaseDir, ct: ct)
            .ConfigureAwait(false);

        if (!connected || response == null)
        {
            await WriteNotRunningAsync(asJson, outWriter, errWriter).ConfigureAwait(false);
            return ExitNotRunning;
        }

        if (asJson)
        {
            var json = JsonSerializer.Serialize(response, IpcJsonContext.Default.IpcResponse);
            await outWriter.WriteLineAsync(json).ConfigureAwait(false);
            return response.Ok ? ExitOk : ExitError;
        }

        if (!response.Ok)
        {
            await errWriter.WriteLineAsync(response.Message ?? "命令执行失败").ConfigureAwait(false);
            return ExitError;
        }

        if (!string.IsNullOrWhiteSpace(response.Message))
            await outWriter.WriteLineAsync(response.Message).ConfigureAwait(false);

        return ExitOk;
    }

    private static async Task WriteNotRunningAsync(bool asJson, TextWriter outWriter, TextWriter errWriter)
    {
        if (asJson)
        {
            await outWriter.WriteLineAsync("{\"ok\":false,\"message\":\"未检测到运行中的 KaMusic 实例\"}").ConfigureAwait(false);
        }
        else
        {
            await errWriter.WriteLineAsync("未检测到运行中的 KaMusic 实例（请先启动 kamusic 或桌面客户端）。").ConfigureAwait(false);
        }
    }

    private static int HandleCompletions(List<string> positional, TextWriter outWriter, TextWriter errWriter)
    {
        if (positional.Count == 0)
        {
            errWriter.WriteLine("用法: kamusic completions <zsh|bash|fish|pwsh>");
            return ExitError;
        }

        var shell = positional[0].Trim().ToLowerInvariant();
        switch (shell)
        {
            case "zsh":
                outWriter.Write(ZshCompletion);
                return ExitOk;
            case "bash":
                outWriter.Write(BashCompletion);
                return ExitOk;
            case "fish":
                outWriter.Write(FishCompletion);
                return ExitOk;
            case "pwsh":
            case "powershell":
                outWriter.Write(PwshCompletion);
                return ExitOk;
            default:
                errWriter.WriteLine($"不支持的 Shell：{positional[0]}（支持 zsh / bash / fish / pwsh）");
                return ExitError;
        }
    }

    private static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("KaMusic CLI — 终端音乐播放器与本机控制工具");
        writer.WriteLine();
        writer.WriteLine("用法:");
        writer.WriteLine("  kamusic                          启动交互式 TUI 播放器");
        writer.WriteLine("  kamusic status [--json]          查看当前播放状态（无实例退出码 0）");
        writer.WriteLine("  kamusic play | pause | toggle    播放 / 暂停 / 切换");
        writer.WriteLine("  kamusic next | prev              下一首 / 上一首");
        writer.WriteLine("  kamusic like [--unlike]          红心收藏 / 取消收藏");
        writer.WriteLine("  kamusic seek <+10|-10|01:20|90>  相对或绝对进度跳转");
        writer.WriteLine("  kamusic vol <0..100|+5|-5>       设置或调整音量");
        writer.WriteLine("  kamusic sleep <off|track|15m>    睡眠定时（倒计时 / 播完当前曲 / 关闭）");
        writer.WriteLine("  kamusic lyric-offset <+200|reset> 调整当前曲目歌词偏移（ms）");
        writer.WriteLine("  kamusic lyrics [--follow] [--json] 输出 LRC 或流式订阅实时歌词");
        writer.WriteLine("  kamusic completions <zsh|bash|fish|pwsh> 生成 Shell 补全脚本");
        writer.WriteLine();
        writer.WriteLine("通用选项:");
        writer.WriteLine("  --target <cli|desktop>           显式指定控制目标实例（默认：正在播放 > 最近活跃）");
        writer.WriteLine("  --json                           以 JSON 格式输出");
        writer.WriteLine("  --self-test                      运行终端渲染自检");
    }

    private static string FormatDuration(double seconds)
    {
        if (seconds <= 0 || !double.IsFinite(seconds))
            return "00:00";

        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : ts.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    private const string ZshCompletion = """
#compdef kamusic
_kamusic() {
  local -a commands
  commands=(
    'status:查看播放状态'
    'play:恢复播放'
    'pause:暂停播放'
    'toggle:切换播放与暂停'
    'next:下一首'
    'prev:上一首'
    'like:喜欢或取消喜欢当前曲目'
    'seek:跳转到指定进度'
    'vol:设置或调整音量'
    'sleep:设置睡眠定时'
    'lyric-offset:微调当前歌词偏移(ms)'
    'lyrics:输出或流式订阅歌词'
    'completions:生成 Shell 补全脚本'
    'help:显示帮助'
  )
  if (( CURRENT == 2 )); then
    _describe 'command' commands
    return
  fi
  case "$words[2]" in
    completions) _values 'shell' zsh bash fish pwsh ;;
    sleep) _values 'sleep' off track 15m 30m 45m 60m ;;
    lyric-offset) _values 'offset' +200 -200 +500 -500 reset ;;
    lyrics) _arguments '--follow[实时订阅逐行歌词]' '--json[JSON输出]' '--target[指定目标实例]:role:(cli desktop)' ;;
    status) _arguments '--json[JSON输出]' '--target[指定目标实例]:role:(cli desktop)' ;;
    like) _arguments '--unlike[取消喜欢]' '--target[指定目标实例]:role:(cli desktop)' ;;
    *) _arguments '--json[JSON输出]' '--target[指定目标实例]:role:(cli desktop)' ;;
  esac
}
compdef _kamusic kamusic
""";

    private const string BashCompletion = """
_kamusic_completions() {
  local cur prev commands
  cur="${COMP_WORDS[COMP_CWORD]}"
  prev="${COMP_WORDS[COMP_CWORD-1]}"
  commands="status play pause toggle next prev like seek vol sleep lyric-offset lyrics completions help"
  if [[ ${COMP_CWORD} -eq 1 ]]; then
    COMPREPLY=( $(compgen -W "${commands}" -- "${cur}") )
    return 0
  fi
  case "${COMP_WORDS[1]}" in
    completions) COMPREPLY=( $(compgen -W "zsh bash fish pwsh" -- "${cur}") ) ;;
    sleep) COMPREPLY=( $(compgen -W "off track 15m 30m 45m 60m" -- "${cur}") ) ;;
    lyric-offset) COMPREPLY=( $(compgen -W "+200 -200 +500 -500 reset" -- "${cur}") ) ;;
    lyrics) COMPREPLY=( $(compgen -W "--follow --json --target" -- "${cur}") ) ;;
    status) COMPREPLY=( $(compgen -W "--json --target" -- "${cur}") ) ;;
    like) COMPREPLY=( $(compgen -W "--unlike --json --target" -- "${cur}") ) ;;
    *)
      if [[ "${prev}" == "--target" ]]; then
        COMPREPLY=( $(compgen -W "cli desktop" -- "${cur}") )
      else
        COMPREPLY=( $(compgen -W "--json --target" -- "${cur}") )
      fi
      ;;
  esac
}
complete -F _kamusic_completions kamusic
""";

    private const string FishCompletion = """
complete -c kamusic -f
complete -c kamusic -n "__fish_use_subcommand" -a "status" -d "查看播放状态"
complete -c kamusic -n "__fish_use_subcommand" -a "play" -d "恢复播放"
complete -c kamusic -n "__fish_use_subcommand" -a "pause" -d "暂停播放"
complete -c kamusic -n "__fish_use_subcommand" -a "toggle" -d "切换播放与暂停"
complete -c kamusic -n "__fish_use_subcommand" -a "next" -d "下一首"
complete -c kamusic -n "__fish_use_subcommand" -a "prev" -d "上一首"
complete -c kamusic -n "__fish_use_subcommand" -a "like" -d "喜欢或取消喜欢"
complete -c kamusic -n "__fish_use_subcommand" -a "seek" -d "进度跳转"
complete -c kamusic -n "__fish_use_subcommand" -a "vol" -d "调整音量"
complete -c kamusic -n "__fish_use_subcommand" -a "sleep" -d "睡眠定时"
complete -c kamusic -n "__fish_use_subcommand" -a "lyric-offset" -d "歌词偏移"
complete -c kamusic -n "__fish_use_subcommand" -a "lyrics" -d "歌词输出/订阅"
complete -c kamusic -n "__fish_use_subcommand" -a "completions" -d "Shell 补全"
complete -c kamusic -n "__fish_seen_subcommand_from completions" -a "zsh bash fish pwsh"
complete -c kamusic -n "__fish_seen_subcommand_from sleep" -a "off track 15m 30m 45m 60m"
complete -c kamusic -n "__fish_seen_subcommand_from lyric-offset" -a "+200 -200 +500 -500 reset"
complete -c kamusic -n "__fish_seen_subcommand_from lyrics" -l follow -d "实时订阅逐行歌词"
complete -c kamusic -n "__fish_seen_subcommand_from like" -l unlike -d "取消喜欢"
complete -c kamusic -l json -d "JSON 输出"
complete -c kamusic -l target -xa "cli desktop" -d "指定目标实例"
""";

    private const string PwshCompletion = """
Register-ArgumentCompleter -Native -CommandName kamusic -ScriptBlock {
    param($wordToComplete, $commandAst, $cursorPosition)
    $tokens = $commandAst.ToString().Split(' ', [System.StringSplitOptions]::RemoveEmptyEntries)
    $commands = @('status','play','pause','toggle','next','prev','like','seek','vol','sleep','lyric-offset','lyrics','completions','help')
    if ($tokens.Count -le 1 -or ($tokens.Count -eq 2 -and $wordToComplete)) {
        $commands | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
            [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
        }
        return
    }
    $sub = $tokens[1]
    $candidates = switch ($sub) {
        'completions' { @('zsh','bash','fish','pwsh') }
        'sleep' { @('off','track','15m','30m','45m','60m') }
        'lyric-offset' { @('+200','-200','+500','-500','reset') }
        'lyrics' { @('--follow','--json','--target') }
        'like' { @('--unlike','--json','--target') }
        default { @('--json','--target') }
    }
    $candidates | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
        [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
    }
}
""";
}
