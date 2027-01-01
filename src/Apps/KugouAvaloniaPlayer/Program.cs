using System;
using Avalonia;
using KugouAvaloniaPlayer.Services;
#if KUGOU_WINDOWS
using KugouAvaloniaPlayer.Services.SystemMediaSession;
#endif
using KugouAvaloniaPlayer.Services.Startup;
using Serilog;
using Velopack;

namespace KugouAvaloniaPlayer;

internal sealed class Program
{
    private static readonly StartupInstanceCoordinator StartupCoordinator = new();

    internal static bool ShouldStartActivationServer => StartupCoordinator.OwnsInstanceLock;

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build().Run();

        CrashReporting.ConfigureLogging();
        CrashReporting.RegisterGlobalHandlers();

        if (ShouldEnforceSingleInstance(args))
        {
            var launchResult = StartupCoordinator.TryAcquireOrForward(args);
            if (launchResult == StartupInstanceLaunchResult.ForwardedToPrimary)
            {
                Log.CloseAndFlush();
                return;
            }

            if (launchResult == StartupInstanceLaunchResult.PrimaryRunningWithoutAck)
            {
                Log.Warning("检测到已有主实例运行且激活通道未在重试窗口内响应，本次启动已退出以避免多开。");
                Log.CloseAndFlush();
                return;
            }
        }

#if KUGOU_WINDOWS
        WindowsAppIdentity.Register();
#endif

        try
        {
            BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "桌面程序启动或运行期间发生致命异常");
            throw;
        }
        finally
        {
            AppDatabase.CloseAllPools();
            ShutdownStartupCoordinator();
            Log.CloseAndFlush();
        }
    }

    internal static bool ShouldEnforceSingleInstance(string[]? args)
    {
#if DEBUG
        if (args is null || args.Length == 0)
            return false;

        foreach (var arg in args)
        {
            if (string.Equals(arg, StartupActivationConstants.EnforceSingleInstanceArg, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
#else
        _ = args;
        return true;
#endif
    }

    internal static void ShutdownStartupCoordinator()
    {
        StartupCoordinator.Dispose();
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

#if KUGOU_MACOS
        builder = builder
            .With(new AvaloniaNativePlatformOptions
            {
                RenderingMode =
                [
                    AvaloniaNativeRenderingMode.OpenGl,
                    AvaloniaNativeRenderingMode.Software,
                ],
            })
            .With(new MacOSPlatformOptions
            {
                DisableDefaultApplicationMenuItems = true,
            });
#elif KUGOU_WINDOWS
        builder = builder.With(new Win32PlatformOptions
        {
            RenderingMode =
            [
                Win32RenderingMode.AngleEgl,
                Win32RenderingMode.Wgl,
                Win32RenderingMode.Software,
            ],
        });
#elif KUGOU_LINUX
        builder = builder.With(new X11PlatformOptions
        {
            RenderingMode =
            [
                X11RenderingMode.Egl,
                X11RenderingMode.Glx,
                X11RenderingMode.Software,
            ],
        });
#endif

        return builder;
    }
}
