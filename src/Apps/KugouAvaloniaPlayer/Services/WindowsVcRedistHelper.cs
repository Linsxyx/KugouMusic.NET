using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using Serilog;

namespace KugouAvaloniaPlayer.Services;

internal static class WindowsVcRedistHelper
{
    internal const string X64DownloadUrl = "https://aka.ms/vc14/vc_redist.x64.exe";
    internal const string Arm64DownloadUrl = "https://aka.ms/vc14/vc_redist.arm64.exe";

    private const uint StatusDllNotFound = 0xC0000135;
    private const uint StatusEntryPointNotFound = 0xC0000139;

    private static int _prompted;
    private static IKugouDialogManager? _dialogManager;

    public static void AttachDialogManager(IKugouDialogManager? dialogManager) =>
        Volatile.Write(ref _dialogManager, dialogManager);

    public static string GetDownloadUrl(Architecture? architecture = null) =>
        (architecture ?? RuntimeInformation.ProcessArchitecture) == Architecture.Arm64
            ? Arm64DownloadUrl
            : X64DownloadUrl;

    public static bool IsMissingDllExitCode(int exitCode)
    {
        var code = unchecked((uint)exitCode);
        return code is StatusDllNotFound or StatusEntryPointNotFound;
    }

    public static bool IsNativeDependencyException(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                return true;
        }

        return false;
    }

    public static bool IsVcRuntimeMissing()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (NativeLibrary.TryLoad("vcruntime140.dll", out var handle))
        {
            NativeLibrary.Free(handle);
            return false;
        }

        return true;
    }

    public static bool TryPromptOnNativeLoadFailure(
        Exception exception,
        string componentName,
        IKugouDialogManager? dialogManager = null)
    {
        if (!OperatingSystem.IsWindows() || !IsNativeDependencyException(exception) || !IsVcRuntimeMissing())
            return false;

        return PromptOnce(componentName, dialogManager);
    }

    public static bool TryPromptOnProcessExitCode(
        int exitCode,
        string componentName,
        IKugouDialogManager? dialogManager = null)
    {
        if (!OperatingSystem.IsWindows() || !IsMissingDllExitCode(exitCode) || !IsVcRuntimeMissing())
            return false;

        return PromptOnce(componentName, dialogManager);
    }

    private static bool PromptOnce(string componentName, IKugouDialogManager? dialogManager)
    {
        if (Interlocked.Exchange(ref _prompted, 1) != 0)
            return false;

        var url = GetDownloadUrl();
        Log.Warning(
            "检测到系统缺少 Visual C++ 运行库（受影响组件：{Component}），正在打开官方下载链接：{Url}",
            componentName,
            url);

        TryOpenUrl(url);

        var targetDialogManager = dialogManager ?? Volatile.Read(ref _dialogManager);
        if (targetDialogManager is null)
            return true;

        void ShowDialog()
        {
            try
            {
                targetDialogManager.CreateDialog()
                    .OfType(NotificationType.Warning)
                    .WithTitle("缺少 Visual C++ 运行库")
                    .WithContent(
                        $"检测到系统缺少 Microsoft Visual C++ 运行库（受影响组件：{componentName}），" +
                        $"已自动为您打开官方下载链接：\n{url}\n\n请安装完成后重启 KA Music。")
                    .WithActionButton("稍后再说", _ => { }, true, "ghost", "EscapeDialogCancelButton")
                    .WithActionButton("重新打开下载链接", _ => TryOpenUrl(url), false, "primary")
                    .TryShow();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "显示 Visual C++ 运行库提示弹窗失败。");
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            ShowDialog();
        else
            Dispatcher.UIThread.Post(ShowDialog);

        return true;
    }

    private static void TryOpenUrl(string url)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "自动打开 Visual C++ 运行库下载链接失败：{Url}", url);
        }
    }
}
