#if KUGOU_WINDOWS
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace KugouAvaloniaPlayer.Services.SystemMediaSession;

internal static partial class WindowsAppIdentity
{
    private const string AppUserModelId = "KugouAvaloniaPlayer";
    private const string ShortcutFileName = "KugouAvaloniaPlayer.lnk";
    private const string DisplayName = "KA Music";
    private const uint ClsctxInprocServer = 0x1;

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly StrategyBasedComWrappers ComWrappers = new();

    public static void Register()
    {
        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            EnsureStartMenuShortcut();
        }
        catch
        {
            // App identity only affects Windows shell presentation. Startup should continue if it fails.
        }
    }

    private static void EnsureStartMenuShortcut()
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return;

        var programsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        if (string.IsNullOrWhiteSpace(programsDirectory))
            return;

        var shortcutPath = Path.Combine(programsDirectory, "Programs", ShortcutFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);

        var hr = CoCreateInstance(
            in ClsidShellLink,
            IntPtr.Zero,
            ClsctxInprocServer,
            in IidShellLinkW,
            out var pShellLink);
        if (hr < 0 || pShellLink == IntPtr.Zero)
            return;

        object? shellLinkObject = null;
        try
        {
            // GetOrCreateObjectForComInstance AddRefs the pointer; release our CoCreateInstance ref in finally.
            shellLinkObject = ComWrappers.GetOrCreateObjectForComInstance(
                pShellLink,
                CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(pShellLink);
        }

        try
        {
            if (shellLinkObject is not IShellLinkW shellLink)
                return;

            shellLink.SetPath(executablePath);
            shellLink.SetWorkingDirectory(Path.GetDirectoryName(executablePath));
            shellLink.SetDescription(DisplayName);
            shellLink.SetIconLocation(executablePath, 0);

            if (shellLinkObject is IPropertyStore propertyStore)
            {
                var appUserModelIdKey = PropertyKeys.AppUserModelId;
                using var appId = PropVariant.FromString(AppUserModelId);
                propertyStore.SetValue(in appUserModelIdKey, in appId);
                propertyStore.Commit();
            }

            if (shellLinkObject is IPersistFile persistFile)
                persistFile.Save(shortcutPath, true);
        }
        finally
        {
            (shellLinkObject as IDisposable)?.Dispose();
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out IntPtr ppv);

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal partial interface IShellLinkW
    {
        void GetPath(IntPtr pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription(IntPtr pszName, int cchMaxName);
        void SetDescription(string pszName);
        void GetWorkingDirectory(IntPtr pszDir, int cchMaxPath);
        void SetWorkingDirectory(string? pszDir);
        void GetArguments(IntPtr pszArgs, int cchMaxPath);
        void SetArguments(string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation(IntPtr pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation(string pszIconPath, int iIcon);
        void SetRelativePath(string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath(string pszFile);
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    internal partial interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        void Load(string pszFileName, uint dwMode);
        void Save(string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted(string pszFileName);
        void GetCurFile(out IntPtr ppszFileName);
    }

    [GeneratedComInterface]
    [Guid("00000138-0000-0000-C000-000000000046")]
    internal partial interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PropertyKey pkey);
        void GetValue(in PropertyKey key, IntPtr pv);
        void SetValue(in PropertyKey key, in PropVariant pv);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal readonly struct PropertyKey(Guid formatId, uint propertyId)
    {
        private readonly Guid _formatId = formatId;
        private readonly uint _propertyId = propertyId;
    }

    private static class PropertyKeys
    {
        public static readonly PropertyKey AppUserModelId = new(
            new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
            5);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropVariant : IDisposable
    {
        private ushort _vt;
        private ushort _reserved1;
        private ushort _reserved2;
        private ushort _reserved3;
        private IntPtr _value;
        private IntPtr _value2;

        public static PropVariant FromString(string value)
        {
            return new PropVariant
            {
                _vt = 31,
                _value = Marshal.StringToCoTaskMemUni(value)
            };
        }

        public void Dispose()
        {
            if (_value != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(_value);
                _value = IntPtr.Zero;
            }

            _vt = 0;
            GC.SuppressFinalize(this);
        }
    }
}
#endif
