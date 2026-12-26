#if KUGOU_SYSTEM_SQLITE
using System.Runtime.CompilerServices;
using KaMusic.Core.Storage;
using SQLitePCL;

namespace KaMusic.Cli;

/// <summary>
///     在加载 <c>KaMusic.Cli</c> 程序集时尽早初始化 Linux 系统 SQLite 原生库解析器与 SQLitePCLRaw 提供程序，
///     避免任何早于 <c>TerminalLocalMusicService</c> 的数据库访问（如 <c>KaMusicRuntime</c> 启动或测试上下文初始化）失败。
/// </summary>
internal static class CliSqliteInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        SqliteNativeResolver.InitializeSystemSqlite(new SQLite3Provider_sqlite3());
    }
}
#endif
