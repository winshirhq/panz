using Microsoft.Data.Sqlite;

// S3 门禁：SQLite 在 NativeAOT 下能不能用。
// 三个必验项，任何一条不过 ADR-002 都要回退：
//   1) provider 没被裁剪器移除 —— 靠 SQLitePCLRaw.bundle_e_sqlite3 静态绑定
//   2) AOT 下必须显式 Batteries_V2.Init()，否则运行期报 "You need to call SQLitePCL.raw.SetProvider()"
//   3) 参数化绑定 + 事务 + 聚合查询都能跑，结果数字对得上

// 这一句在 AOT 下不能省。JIT 时靠模块初始化器自动做，AOT 时会被裁掉。
SQLitePCL.Batteries_V2.Init();

var path = Path.Combine(Path.GetTempPath(), "panz-s3-probe.db");
foreach (var f in new[] { path, path + "-wal", path + "-shm" })
    if (File.Exists(f)) File.Delete(f);

Console.WriteLine("== S3: SQLite under NativeAOT ==");
Console.WriteLine($"db path = {path}");

using var conn = new SqliteConnection($"Data Source={path}");
conn.Open();

using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "select sqlite_version()";
    Console.WriteLine($"sqlite_version = {cmd.ExecuteScalar()}");
}

// 用真实业务形状建表：目录快照表，字段名跟 panz 一致
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
        create table dirs (
            snap_id   integer not null,
            path      text    not null,
            alloc     integer not null,
            files     integer not null,
            app_idx   integer not null,
            primary key (snap_id, path)
        ) without rowid;
        """;
    cmd.ExecuteNonQuery();
}

const int N = 2000;
var sw = System.Diagnostics.Stopwatch.StartNew();

using (var tx = conn.BeginTransaction())
using (var cmd = conn.CreateCommand())
{
    cmd.Transaction = tx;
    cmd.CommandText = "insert into dirs (snap_id, path, alloc, files, app_idx) values ($s, $p, $a, $f, $i)";

    // 参数对象只建一次，循环里改值 —— 这是 AOT 下参数绑定的真实用法
    var ps = cmd.CreateParameter();
    ps.ParameterName = "$s";
    cmd.Parameters.Add(ps);
    var pp = cmd.CreateParameter();
    pp.ParameterName = "$p";
    cmd.Parameters.Add(pp);
    var pa = cmd.CreateParameter();
    pa.ParameterName = "$a";
    cmd.Parameters.Add(pa);
    var pf = cmd.Parameters.Add("$f", SqliteType.Integer);
    var pi = cmd.Parameters.Add("$i", SqliteType.Integer);

    for (var i = 0; i < N; i++)
    {
        ps.Value = 1L;
        pp.Value = $@"C:\probe\dir{i:D5}";
        pa.Value = (long)(i * 1024);
        pf.Value = i;
        pi.Value = i % 7;
        cmd.ExecuteNonQuery();
    }

    tx.Commit();
}

sw.Stop();
Console.WriteLine($"insert {N} rows in {sw.ElapsedMilliseconds} ms");

using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "select count(*), sum(alloc), sum(files) from dirs where snap_id = 1";
    using var r = cmd.ExecuteReader();
    r.Read();
    var cnt = r.GetInt64(0);
    var alloc = r.GetInt64(1);
    var files = r.GetInt64(2);

    // 期望值手算：sum(i*1024, i=0..1999) = 1024 * (1999*2000/2) = 2046976000
    const long expectAlloc = 2046976000;
    const long expectFiles = 1999000;

    Console.WriteLine($"rows={cnt} alloc={alloc} files={files}");
    if (cnt != N || alloc != expectAlloc || files != expectFiles)
    {
        Console.WriteLine($"RESULT: FAIL numbers mismatch (expect {N}/{expectAlloc}/{expectFiles})");
        return 2;
    }
}

// 参数化查询回读一条，确认 text 绑定没被编码搞坏
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "select path, alloc from dirs where path = $p";
    cmd.Parameters.AddWithValue("$p", @"C:\probe\dir01234");
    using var r = cmd.ExecuteReader();
    if (!r.Read())
    {
        Console.WriteLine("RESULT: FAIL point lookup returned nothing");
        return 3;
    }
    var p = r.GetString(0);
    var a = r.GetInt64(1);
    Console.WriteLine($"lookup = {p} / {a}");
    if (p != @"C:\probe\dir01234" || a != 1234L * 1024)
    {
        Console.WriteLine("RESULT: FAIL point lookup mismatch");
        return 3;
    }
}

conn.Close();
Console.WriteLine("RESULT: SQLITE_OK");
return 0;
