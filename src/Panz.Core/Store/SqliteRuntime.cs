using Microsoft.Data.Sqlite;

namespace Panz.Core.Store;

/// <summary>
/// SQLite 运行期引导。
///
/// **AOT 下 <c>SQLitePCL.Batteries_V2.Init()</c> 不能省。** JIT 时靠模块初始化器自动注册 provider，
/// AOT 会把模块初始化器裁掉，不调就在第一次开连接时报
/// "You need to call SQLitePCL.raw.SetProvider()"（SPIKE-RESULTS §4 实测）。
///
/// 放在 Store 而不是 App：Helper 进程是存储的唯一写者，它同样需要这一步，
/// 而 Helper 不该依赖 App。原生 dll 由 <see cref="SqliteNative"/> 从 exe 同目录加载
/// （三宿主共用一份旁挂的 e_sqlite3.dll，见 SqliteNative 注释）。
/// </summary>
public static class SqliteRuntime
{
    private static readonly object Gate = new();
    private static volatile bool _initialized;

    public static void EnsureInitialized()
    {
        if (_initialized)
            return;

        lock (Gate)
        {
            if (_initialized)
                return;

            SQLitePCL.Batteries_V2.Init();
            _initialized = true;
        }
    }

    /// <summary>
    /// 自检：在内存库里跑一次 <c>select sqlite_version()</c>。
    /// 这一条同时验三件事 —— provider 没被裁掉、原生库能加载、参数无关的查询能跑。
    /// 任何一步失败都直接抛，不吞。
    /// </summary>
    public static string Probe()
    {
        EnsureInitialized();

        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select sqlite_version()";
        return cmd.ExecuteScalar() as string ?? "unknown";
    }
}
