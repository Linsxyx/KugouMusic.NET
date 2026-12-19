#if KUGOU_MACOS
using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using KugouAvaloniaPlayer.Views;

namespace KugouAvaloniaPlayer;

partial class App
{
    private MainWindowViewModel? _macMenuMainViewModel;
    private IMainWindowService? _macMenuMainWindowService;

    private void InitializeMacApplicationMenu()
    {
        var appName = string.IsNullOrWhiteSpace(Name) ? "KA Music" : Name;

        var aboutItem = new NativeMenuItem($"关于 {appName}");
        aboutItem.Click += (_, _) => OpenSettingsFromMacMenu("about");

        var settingsItem = new NativeMenuItem("设置…")
        {
            Gesture = new KeyGesture(Key.OemComma, KeyModifiers.Meta)
        };
        settingsItem.Click += (_, _) => OpenSettingsFromMacMenu(null);

        var hideItem = new NativeMenuItem($"隐藏 {appName}")
        {
            Gesture = new KeyGesture(Key.H, KeyModifiers.Meta)
        };
        hideItem.Click += (_, _) => MacNativeApplicationCommands.Hide();

        var hideOthersItem = new NativeMenuItem("隐藏其他")
        {
            Gesture = new KeyGesture(Key.H, KeyModifiers.Meta | KeyModifiers.Alt)
        };
        hideOthersItem.Click += (_, _) => MacNativeApplicationCommands.HideOthers();

        var showAllItem = new NativeMenuItem("全部显示");
        showAllItem.Click += (_, _) => MacNativeApplicationCommands.ShowAll();

        var quitItem = new NativeMenuItem($"退出 {appName}")
        {
            Gesture = new KeyGesture(Key.Q, KeyModifiers.Meta)
        };
        quitItem.Click += (_, _) => RequestQuitFromMacMenu();

        var menu = new NativeMenu();
        menu.Add(aboutItem);
        menu.Add(settingsItem);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(hideItem);
        menu.Add(hideOthersItem);
        menu.Add(showAllItem);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(quitItem);

        NativeMenu.SetMenu(this, menu);
    }

    private void AttachMacApplicationMenuHandlers(
        MainWindowViewModel mainViewModel,
        IMainWindowService mainWindowService)
    {
        _macMenuMainViewModel = mainViewModel;
        _macMenuMainWindowService = mainWindowService;
    }

    private void DetachMacApplicationMenuHandlers()
    {
        _macMenuMainViewModel = null;
        _macMenuMainWindowService = null;
    }

    private void OpenSettingsFromMacMenu(string? section)
    {
        var mainViewModel = _macMenuMainViewModel;
        var mainWindowService = _macMenuMainWindowService;
        if (mainViewModel is null || mainWindowService is null)
            return;

        mainViewModel.OpenSettings(section);
        mainWindowService.ShowMainWindow();
    }

    private void RequestQuitFromMacMenu()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.MainWindow is MainWindow mainWindow)
                mainWindow.CanClose = true;
            desktop.TryShutdown();
        }
        else if (ApplicationLifetime is IControlledApplicationLifetime controlledLifetime)
        {
            controlledLifetime.Shutdown();
        }
    }

    private static partial class MacNativeApplicationCommands
    {
        private static readonly IntPtr NsApplicationClass = objc_getClass("NSApplication");
        private static readonly IntPtr SelSharedApplication = sel_registerName("sharedApplication");
        private static readonly IntPtr SelDelegate = sel_registerName("delegate");
        private static readonly IntPtr SelHide = sel_registerName("hide:");
        private static readonly IntPtr SelHideOthers = sel_registerName("hideOtherApplications:");
        private static readonly IntPtr SelShowAll = sel_registerName("unhideAllApplications:");

        public static void Hide() => InvokeWithDelegateSender(SelHide);

        public static void HideOthers() => InvokeWithDelegateSender(SelHideOthers);

        public static void ShowAll() => InvokeWithDelegateSender(SelShowAll);

        private static void InvokeWithDelegateSender(IntPtr selector)
        {
            if (NsApplicationClass == IntPtr.Zero || selector == IntPtr.Zero)
                return;

            var nsApp = objc_msgSend(NsApplicationClass, SelSharedApplication);
            if (nsApp == IntPtr.Zero)
                return;

            var appDelegate = SelDelegate == IntPtr.Zero
                ? IntPtr.Zero
                : objc_msgSend(nsApp, SelDelegate);

            objc_msgSend_void_IntPtr(nsApp, selector, appDelegate);
        }

        [LibraryImport("/usr/lib/libobjc.A.dylib", StringMarshalling = StringMarshalling.Utf8)]
        private static partial IntPtr objc_getClass(string name);

        [LibraryImport("/usr/lib/libobjc.A.dylib", StringMarshalling = StringMarshalling.Utf8)]
        private static partial IntPtr sel_registerName(string name);

        [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static partial IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

        [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static partial void objc_msgSend_void_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);
    }
}
#endif
