using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Panz.Core.Store;

/// <summary>
/// schema 初始化与增量迁移。**落地 ADR-002 不变量 2 的机制**。
///
/// 规则：
///   · schema 版本记在 <c>PRAGMA user_version</c>，配套 <c>schema_version</c> 表记应用历史
///   · **空库**跑一份 <c>store/schema.sql</c> 一次建到位（基线 v20），不走增量
///   · 库里 <c>user_version</c> **高于**程序支持的最高版本 → 抛异常拒绝启动（绝不猜着读，
///     防的是用户装回旧版程序把新库读坏）
///   · 高于基线、低于最新 → 按顺序跑增量脚本（021 以后），每个在一个事务里
///   · 早于基线（v1~v19）→ 拒绝：那段历史已经合并进 schema.sql，无法增量升级
///
/// **2026-11-09 合并**：001~020 二十个脚本并成一份 <c>schema.sql</c>。依据是 v15 之后没再动过
/// DDL，017~020 全是数据迁移（删类别 / 改名 / 修 idx / 展开占位符），空库不需要重放。
/// 已经建好的库（v20）不受影响，版本号相同直接放过。
///
/// additive 的静态约束（DROP / DROP COLUMN / UPDATE / DELETE 判失败）属于 CI 检查，
/// 这里不重复实现 —— 运行时只保证「只前进、每个版本恰好应用一次」。
/// </summary>
internal static class MigrationRunner
{
    /// <summary>当前程序支持的最高 schema 版本。</summary>
    public const int LatestVersion = 24;

    /// <summary>schema.sql 建到的版本。空库从 0 直接建到这里，再往上的才走增量。</summary>
    public const int Baseline = 20;

    public static void Apply(SqliteConnection connection)
    {
        var current = ReadUserVersion(connection);

        if (current > LatestVersion)
            throw new InvalidOperationException(
                $"数据库 schema 版本 {current} 高于程序支持的 {LatestVersion}，拒绝启动。" +
                "请升级程序，或换用更新版本的 panz。");

        if (current == LatestVersion)
            return;

        if (current == 0)
        {
            CreateBaseline(connection);
            current = Baseline;
            if (current == LatestVersion)
                return;
        }
        else if (current < Baseline)
        {
            throw new InvalidOperationException(
                $"数据库 schema 版本 {current} 早于基线 v{Baseline}，拒绝启动。" +
                $"001~{Baseline:D3} 已经合并成一份初始化脚本，这一段不再支持增量升级 —— " +
                $"请先用支持 v{current} 的旧版程序把它升到 v{Baseline}，再换用这一版。");
        }

        // 基线之后的增量（021+）。脚本可能重建表，而子表声明了 REFERENCES，外键开着
        // DROP TABLE 会直接失败。所以先关掉 —— 只能在事务外关（事务里改这个 PRAGMA 是空操作）。
        // 跑完再打开，并用 foreign_key_check 兜一次：有孤儿行就抛，不带病启动。
        var fkEnabled = ReadForeignKeyEnabled(connection);
        if (fkEnabled)
            SetForeignKey(connection, false);

        try
        {
            for (var i = current; i < LatestVersion; i++)
                ApplyOne(connection, i + 1);
        }
        finally
        {
            if (fkEnabled)
            {
                SetForeignKey(connection, true);
                AssertNoForeignKeyViolation(connection);
            }
        }
    }

    /// <summary>空库：跑一份 schema.sql 建到位，版本号直接写基线（不逐个版本走增量）。</summary>
    private static void CreateBaseline(SqliteConnection connection)
    {
        var sql = LoadEmbedded("store/schema.sql");

        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        // 版本号与建表同事务提交 —— 半途失败整个回滚，不会出现「表建了一半但版本记成最新」
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO schema_version (version, applied_at, description) VALUES ($v, $t, $d)";
            command.Parameters.AddWithValue("$v", Baseline);
            command.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("o"));
            command.Parameters.AddWithValue("$d", $"baseline schema v{Baseline}（001~{Baseline:D3} 合并）");
            command.ExecuteNonQuery();

            command.Parameters.Clear();
            command.CommandText = $"PRAGMA user_version = {Baseline}";
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static bool ReadForeignKeyEnabled(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    private static void SetForeignKey(SqliteConnection connection, bool on)
    {
        using var command = connection.CreateCommand();
        command.CommandText = on ? "PRAGMA foreign_keys = ON" : "PRAGMA foreign_keys = OFF";
        command.ExecuteNonQuery();
    }

    private static void AssertNoForeignKeyViolation(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_key_check";
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return;

        var table = reader.GetString(0);
        var rowId = reader.IsDBNull(1) ? "?" : reader.GetInt64(1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        throw new InvalidOperationException(
            $"迁移后外键校验失败：表 {table} 第 {rowId} 行指向不存在的父行。库已回滚到迁移前状态，请反馈。");
    }

    private static int ReadUserVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 增量脚本里的 <c>${USER}</c> 用它替换。目前没有脚本用到（020 已经并进 schema.sql），
    /// 留着是因为规则的占位符展开迟早还要在迁移里做一次。
    /// </summary>
    private static string CurrentUserName() => Rules.Fingerprint.PathCanon.LocalUserName();

    private static void ApplyOne(SqliteConnection connection, int version)
    {
        var (name, sql) = LoadScript(version);
        sql = sql.Replace("${USER}", CurrentUserName());
        sql = SkipExistingAddColumns(connection, sql);

        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        // 版本号与应用记录同事务提交 —— 半途失败整个回滚，不会出现「表建了但版本没记」
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO schema_version (version, applied_at, description) VALUES ($v, $t, $d)";
            command.Parameters.AddWithValue("$v", version);
            command.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("o"));
            // description 从脚本文件名取（021_add_xxx.sql → 021_add_xxx），
            // 不另外维护一张对照表 —— 那张表迟早跟文件名对不上。
            command.Parameters.AddWithValue("$d", name);
            command.ExecuteNonQuery();

            command.CommandText = $"PRAGMA user_version = {version}";
            command.Parameters.Clear();
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>
    /// 跳过「列已存在」的 <c>ALTER TABLE t ADD COLUMN c …;</c>（语句独占一行、以分号结尾）。
    /// 新库的 <c>schema.sql</c> 会同步补上新增列（如 024 的 <c>snapshots.note</c>），
    /// 而空库建完基线后仍会从 v20 把增量脚本跑一遍 —— 不跳过就会报 duplicate column name。
    /// 旧库没有这一列，照常补上。
    /// </summary>
    private static string SkipExistingAddColumns(SqliteConnection connection, string sql)
    {
        return System.Text.RegularExpressions.Regex.Replace(
            sql,
            @"(?im)^[ \t]*ALTER[ \t]+TABLE[ \t]+(""?[A-Za-z_][A-Za-z0-9_]*""?)[ \t]+ADD[ \t]+COLUMN[ \t]+(""?[A-Za-z_][A-Za-z0-9_]*""?)[^;\r\n]*;",
            match =>
            {
                var table = match.Groups[1].Value.Trim('"');
                var column = match.Groups[2].Value.Trim('"');
                return ColumnExists(connection, table, column) ? string.Empty : match.Value;
            });
    }

    private static bool ColumnExists(SqliteConnection connection, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"")}\")";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>找 <c>store/migrations/NNN_*.sql</c>，返回（文件名去扩展名, 正文）。</summary>
    private static (string Name, string Sql) LoadScript(int version)
    {
        var prefix = $"store/migrations/{version:D3}_";
        var assembly = Assembly.GetExecutingAssembly();

        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var name = resource[(resource.LastIndexOf('/') + 1)..];
            return (name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name,
                    LoadEmbedded(resource));
        }

        throw new InvalidOperationException($"migration script for version {version} not found (prefix '{prefix}')");
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"embedded resource '{resourceName}' stream is null");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
