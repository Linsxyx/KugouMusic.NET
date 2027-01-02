using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using KaMusic.Cli.Services;
using KaMusic.Cli.Tui;
using SimpleAudio;

namespace KaMusic.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        TerminalRenderer.EnableWindowsVirtualTerminalStatic();
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        if (args.Length > 0 &&
            (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase) ||
             args.Contains("--preview-image", StringComparer.OrdinalIgnoreCase)))
        {
            return await CliDiagnostics.RunAsync(args);
        }

        if (CliCommandRunner.IsSubcommand(args))
        {
            using var subCts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                subCts.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;
            try
            {
                return await CliCommandRunner.RunAsync(args, ct: subCts.Token);
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }

        CliLog.Initialize();
        CliLog.RegisterGlobalExceptionHandlers();
        var version = Environment.GetEnvironmentVariable("KAMUSIC_VERSION");
        if (string.IsNullOrWhiteSpace(version))
        {
            version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "dev";
        }

        CliLog.Info(
            "Program",
            $"CLI 启动 pid={Environment.ProcessId} version={version} os={RuntimeInformation.OSDescription} arch={RuntimeInformation.ProcessArchitecture}");

        var updateRequested = false;
        var audioInitialized = false;
        try
        {
            SimpleAudioPlayer.Initialize();
            audioInitialized = true;
            await using var app = new TerminalApp();
            using var signals = RegisterShutdownSignals(app);
            await app.RunAsync();
            updateRequested = app.UpdateRequested;
        }
        catch (Exception ex)
        {
            CliLog.Error("Program", "CLI 运行过程中发生未处理异常", ex);
            throw;
        }
        finally
        {
            if (audioInitialized)
            {
                SimpleAudioPlayer.Free();
            }

            CliLog.Info("Program", $"CLI 退出 updateRequested={updateRequested}");
            CliLog.Shutdown();
        }

        if (!updateRequested)
        {
            return 0;
        }

        var installSource = TerminalUpdateService.DetectInstallSource();
        if (installSource == CliInstallSource.NpmWrapper)
        {
            return TerminalUpdateService.UpdateExitCode;
        }

        if (installSource == CliInstallSource.NpmDirect)
        {
            return RunDirectNpmUpdate();
        }

        Console.WriteLine($"[kamusic] 当前为独立二进制安装，请前往 GitHub Releases 下载最新版本：{TerminalUpdateService.ReleasesUrl}");
        Console.WriteLine("[kamusic] 如需启用命令内自动更新，也可通过 npm 安装：npm install -g @linsxyx/kamusic@latest");
        return 0;
    }

    private static IDisposable RegisterShutdownSignals(TerminalApp app)
    {
        var shutdownCount = 0;

        void RequestGracefulExit(string signalName)
        {
            if (Interlocked.Increment(ref shutdownCount) == 1)
            {
                CliLog.Info("Program", $"收到退出信号 {signalName}，开始优雅退出并恢复终端状态");
                app.RequestShutdown(signalName);
            }
        }

        void OnCancelKeyPress(object? _, ConsoleCancelEventArgs e)
        {
            if (Volatile.Read(ref shutdownCount) == 0)
            {
                e.Cancel = true;
                RequestGracefulExit(e.SpecialKey.ToString());
            }
        }

        Console.CancelKeyPress += OnCancelKeyPress;

        var sigTerm = TryCreatePosixSignal(PosixSignal.SIGTERM, () => RequestGracefulExit("SIGTERM"));
        var sigHup = OperatingSystem.IsWindows()
            ? null
            : TryCreatePosixSignal(PosixSignal.SIGHUP, () => RequestGracefulExit("SIGHUP"));

        return new SignalRegistrationScope(OnCancelKeyPress, sigTerm, sigHup);
    }

    private static PosixSignalRegistration? TryCreatePosixSignal(PosixSignal signal, Action onSignal)
    {
        try
        {
            return PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                onSignal();
            });
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static int RunDirectNpmUpdate()
    {
        Console.WriteLine("[kamusic] 正在通过 npm 更新 @linsxyx/kamusic@latest ...");
        var isWin = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWin ? "cmd.exe" : "npm",
            Arguments = isWin
                ? "/c npm install -g @linsxyx/kamusic@latest --prefer-online"
                : "install -g @linsxyx/kamusic@latest --prefer-online",
            UseShellExecute = false
        };
        using var proc = Process.Start(psi);
        proc?.WaitForExit();
        return proc?.ExitCode ?? 1;
    }

    private sealed class SignalRegistrationScope(
        ConsoleCancelEventHandler cancelHandler,
        PosixSignalRegistration? sigTerm,
        PosixSignalRegistration? sigHup) : IDisposable
    {
        public void Dispose()
        {
            Console.CancelKeyPress -= cancelHandler;
            sigTerm?.Dispose();
            sigHup?.Dispose();
        }
    }
}
