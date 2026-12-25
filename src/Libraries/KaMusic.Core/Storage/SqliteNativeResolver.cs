using System.Reflection;
using System.Runtime.InteropServices;
using SQLitePCL;

namespace KaMusic.Core.Storage;

/// <summary>
///     Linux 系统 SQLite 原生库加载器：发行版运行时通常仅提供带主版本号的 <c>libsqlite3.so.0</c>，
///     而无版本号的 <c>libsqlite3.so</c> 往往只在开发包中存在。
/// </summary>
public static class SqliteNativeResolver
{
    private static int _initialized;

    /// <summary>
    ///     注册 <c>sqlite3</c> 到 <c>libsqlite3.so.0</c> 的原生库解析器并初始化指定 SQLitePCLRaw 提供程序（幂等）。
    /// </summary>
    public static void InitializeSystemSqlite(ISQLite3Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
            return;

        RegisterLinuxLibSqlite3(provider.GetType().Assembly);
        raw.SetProvider(provider);
    }

    /// <summary>
    ///     为指定的 SQLitePCLRaw 提供程序程序集注册 Linux <c>libsqlite3.so.0</c> 映射。
    /// </summary>
    public static void RegisterLinuxLibSqlite3(Assembly providerAssembly)
    {
        ArgumentNullException.ThrowIfNull(providerAssembly);

        NativeLibrary.SetDllImportResolver(
            providerAssembly,
            static (name, assembly, searchPath) =>
                string.Equals(name, "sqlite3", StringComparison.Ordinal)
                    ? LoadSystemSqlite(assembly, searchPath)
                    : IntPtr.Zero);
    }

    private static IntPtr LoadSystemSqlite(Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (NativeLibrary.TryLoad("libsqlite3.so.0", assembly, searchPath, out var handle))
            return handle;

        return NativeLibrary.Load("libsqlite3.so", assembly, searchPath);
    }
}
