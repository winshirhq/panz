using System.Text;
using Panz.Core.Rules;
using Panz.Core.Scan;
using Microsoft.Data.Sqlite;

namespace Panz.Core.Store;

/// <summary>一条目录指标。字段对齐 ADR-002 的 <c>dir_metrics</c>。</summary>
public readonly record struct MetricRow(
    long SnapshotId,
    long DirId,
    long Alloc,
    long Link,
    long SelfAlloc,
    int FileCount,
    long CloudCount,
    long? Delta = null,
    int? ChildDirs = null,
    long? ChildAlloc = null,
    long Size = 0,
    int Denied = 0,
    long OwnLink = 0,
    int OwnFiles = 0,
    long OwnCloud = 0,
    long? OwnDelta = null,
    // 自己枚举失败（不传播）。Denied 是传播值，用于「子树有禁区」的判断；
    // 这个只用于「自身占用」那一列的标黄 —— 父级自己读得到，就不该跟着标。
    int SelfDenied = 0);

/// <summary>一条待补归属（对齐 PS 版 pending.json items + derive 写回的继承四字段）。</summary>
public readonly record struct PendingRow(
    string Path,
    long Alloc,
    long RawAlloc,
    long OwnAlloc,
    int Files,
    string GuessCat,
    string SubCat,
    string WideParent,
    string Reason,
    string? Form = null,
    string? App = null,
    string? Cat = null,
    string? Note = null,
    // 下面四项是自动归档要用的判定依据。以前它们只活在 note 的
    // 「[conf 96 · 卸载项/精确]」里和内存中的候选对象上 —— 自动归类按阈值判就必须结构化，
    // 解析文案等于把判据绑在标点上。
    int Confidence = 0,
    /// <summary>候选的通配规则（空串 = 精确路径）。AppX 层产的是 pattern，path 只是样本目录。</summary>
    string CandPattern = "",
    /// <summary>类别是推断出来的（候选没给确定类别，按名字猜的）。</summary>
    bool CatInferred = false,
    /// <summary>名称有真冲突（快捷方式名与卸载项名互不包含），需要人看一眼。</summary>
    bool NameReview = false);

/// <summary>一条「目录视图行」：dir_metrics 联表 dirs + dir_attribution，供三视图聚合。</summary>
public readonly record struct SnapshotDirRow(
    long DirId,
    long? ParentId,
    string Path,
    long Alloc,
    long Link,
    long SelfAlloc,
    int FileCount,
    long CloudCount,
    long? Delta,
    long OwnLink,
    int OwnFiles,
    long OwnCloud,
    long? OwnDelta,
    string? AppId,
    string CategoryId,
    string Form,
    // 逻辑大小与「枚举被拒」。面板兼容层（DashboardExport）按 14 项老布局输出时要这两个，
    // 三视图用不到 —— 放在末尾，避免动既有构造点。
    long Size,
    bool Denied,
    // 自己枚举失败（不传播）。Denied 是传播值，两者用途不同，见 MetricRow 那段注释。
    bool SelfDenied = false);

/// <summary>
/// panz 的事实源存储。**单写者**（生产上由 Helper 写，主程序只读；这里不管进程边界，
/// 只保证同一连接上的读写语义）。手写 SQL，不用 EF Core（反射重、与 AOT 冲突，ADR-002）。
///
/// 六条只追加不变量（ADR-002）里，本类直接落定的：
///   · 历史行永不 UPDATE/DELETE（方法只 INSERT；唯一例外 <see cref="FinishSnapshot"/> 的 status 单向迁移）
///   · schema 迁移只 additive（见 <see cref="MigrationRunner"/>）
///   · 写入批量（一个事务），不逐行 autocommit
///
/// 单写者约束与 WAL 完整性标签（ADR-003）是 Helper 的职责，不在这里。
/// </summary>
public sealed class Store : IDisposable
{
    private readonly SqliteConnection _connection;

    /// <summary>批量写作用域当前的事务（没有批量化时为 null）。</summary>
    private SqliteTransaction? _batchTx;

    /// <summary>`dirs` 的 upsert 命令，复用。1 KB 门槛下要跑 8 万次。</summary>
    private SqliteCommand? _cmdDirUpsert;

    /// <summary>`dir_attribution` 的插入命令，复用。</summary>
    private SqliteCommand? _cmdInsertAttribution;

    /// <summary>
    /// 归属短串 → 字典 id 的缓存（kind：1 应用 / 2 类别 / 3 形态 / 4 置信度）。
    /// 一次扫描要写 8 万行、但不同的串只有几十个，不缓存的话每行都要查一次字典。
    /// </summary>
    private readonly Dictionary<(int Kind, string Name), int> _attrRefs = new();

    private Store(SqliteConnection connection)
    {
        _connection = connection;
    }

    /// <summary>
    /// 开一个批量写作用域：整批共用**一个事务**，`GetOrCreateDir` / `InsertAttribution` /
    /// `InsertMetrics` 在这个作用域里都复用同一条事务和各自的命令。
    ///
    /// 不加批量时这三条各自 autocommit —— 实测 1 KB 门槛（82,302 个目录）：
    /// `dirs` 表 9.3 s（112 µs/行）、`dir_attribution` 3.5 s（43 µs/行），
    /// 而同规模的 `dir_metrics` 本来就包在一个事务里，只要 409 ms（5 µs/行）。
    ///
    /// 用法：`using (var batch = store.BeginBatch()) { …; batch.Complete(); }`。
    /// 不调 <see cref="BatchWriter.Complete"/> 就 Dispose = 回滚（异常路径不会留半张表）。
    /// </summary>
    public BatchWriter BeginBatch()
    {
        if (_batchTx is not null)
            throw new InvalidOperationException("已经有批量写作用域了，不能嵌套");

        _batchTx = _connection.BeginTransaction();
        return new BatchWriter(this);
    }

    /// <summary>批量写作用域的句柄。见 <see cref="BeginBatch"/>。</summary>
    public sealed class BatchWriter : IDisposable
    {
        private readonly Store _store;
        private bool _done;

        internal BatchWriter(Store store) => _store = store;

        /// <summary>提交整批。必须在作用域结束前调用，否则 Dispose 会回滚。</summary>
        public void Complete()
        {
            var tx = _store._batchTx;
            _store._batchTx = null;
            _done = true;
            if (tx is null)
                return;

            try
            {
                tx.Commit();
            }
            finally
            {
                tx.Dispose();
            }
        }

        public void Dispose()
        {
            if (_done)
                return;

            var tx = _store._batchTx;
            _store._batchTx = null;
            if (tx is null)
                return;

            // 回滚会把这一批新增的字典项一起撤掉，缓存里的 id 就悬空了 —— 清掉重来
            _store._attrRefs.Clear();

            try
            {
                tx.Rollback();
            }
            finally
            {
                tx.Dispose();
            }
        }
    }

    public SqliteConnection Connection => _connection;

    public static Store Open(string dbPath)
    {
        SqliteRuntime.EnsureInitialized();

        // 空路径不会报错，SQLite 会开一份**临时库**（连接串 `Data Source=`），建完表查什么都是空 ——
        // 调用方以为在查真库，实际上面全空。2026-11-26 踩过：重建后的自动归档传了 null
        // （`dbPath` 在正常启动时就是 null），日志只说「没有盘符根快照」，查了半天才发现是空库。
        // 宁可在这里早失败：一个连库路径都没有的调用点，本身就是 bug。
        if (string.IsNullOrWhiteSpace(dbPath))
            throw new ArgumentException(
                "Store.Open 需要真实库路径；空路径会被 SQLite 当成临时库，所有查询都返回空", nameof(dbPath));

        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        Configure(connection);
        MigrationRunner.Apply(connection);
        var store = new Store(connection);
        store.EnsureDirHashes();
        return store;
    }

    public static Store OpenInMemory()
    {
        SqliteRuntime.EnsureInitialized();
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Configure(connection);
        MigrationRunner.Apply(connection);
        return new Store(connection);
    }

    /// <summary>连接级 PRAGMA，必须在任何事务之前、且不能放进迁移脚本（见 001_baseline.sql 头注）。</summary>
    private static void Configure(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();

        // 内存库返回 "memory"，文件库返回 "wal"，都不报错
        command.CommandText = "PRAGMA journal_mode = WAL;";
        command.ExecuteScalar();

        command.CommandText = "PRAGMA synchronous = NORMAL;";
        command.ExecuteNonQuery();

        // schema.sql 里 dir_metrics / elevation_delta / reconciliation_runs 的 REFERENCES 靠这个才生效
        // （连接级开关，事务里改是空操作）。不能靠驱动 / 编译默认值：Microsoft.Data.Sqlite 会复用
        // 连接池里的连接，别的调用方改过的 foreign_keys 会带到下一次 Open 上。
        command.CommandText = "PRAGMA foreign_keys = ON;";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 开一份快照（status=running）。返回快照 id。
    ///
    /// <paramref name="startedAt"/> 必须由调用方传**扫描开始那一刻**：这个方法是在扫描结束、
    /// build 开始时才被调用的，默认取 UtcNow 会把 started_at 记成「扫描结束时刻」——
    /// 于是 finished−started 只剩 build 的几秒，而 duration_ms 量的是 started_at 之前那段扫描，
    /// 两个字段指向互不相交的时间窗（2026-12-04 用 peek_db.js 在某台机器上实测出来的：
    /// 锁 00:24:49 → 扫描 90 s → started_at 00:26:20 → finished 00:26:26）。
    /// 不传的只有 CLI / 自测这类「没有扫描阶段」的路径。
    /// </summary>
    public long BeginSnapshot(string root, string mode, string engine, int? concurrency, string engineRev,
        string totalsJson, DateTimeOffset? startedAt = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO snapshots (started_at, root, mode, engine, concurrency, engine_rev, status, totals_json)
            VALUES ($started, $root, $mode, $engine, $concurrency, $engine_rev, 'running', $totals);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$started", (startedAt ?? DateTimeOffset.UtcNow).ToString("o"));
        command.Parameters.AddWithValue("$root", ScanPath.NormalizeRoot(root));
        command.Parameters.AddWithValue("$mode", mode);
        command.Parameters.AddWithValue("$engine", engine);
        command.Parameters.AddWithValue("$concurrency", (object?)concurrency ?? DBNull.Value);
        command.Parameters.AddWithValue("$engine_rev", (object?)engineRev ?? DBNull.Value);
        command.Parameters.AddWithValue("$totals", totalsJson);

        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 把快照从 <c>running</c> 推进到终态。**唯一允许的 UPDATE**（不变量 1 的例外）：
    /// 只沿 running → done / cancelled / failed 单向迁移一次。
    /// </summary>
    public void FinishSnapshot(long snapshotId, string status, int durationMs)
    {
        if (status is not ("done" or "cancelled" or "failed"))
            throw new ArgumentException($"非终态 status：{status}", nameof(status));

        using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE snapshots
               SET status = $status, finished_at = $finished, duration_ms = $duration
             WHERE id = $id AND status = 'running';
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$finished", DateTimeOffset.UtcNow.ToString("o"));
        command.Parameters.AddWithValue("$duration", durationMs);
        command.Parameters.AddWithValue("$id", snapshotId);

        var rows = command.ExecuteNonQuery();
        if (rows != 1)
            throw new InvalidOperationException($"快照 {snapshotId} 不是 running 态，无法推进到 {status}");
    }

    /// <summary>按路径取目录 id，不存在则插入。调用方按 DFS 序插入（父先于子），parent_id 已知。</summary>
    /// <summary>
    /// 路径的 64 位哈希（FNV-1a），大小写不敏感 —— Windows 路径本来就大小写不敏感，
    /// 同一个目录被两种大小写各写一行没有任何意义。迁移 013 起 `dirs` 靠它定位。
    /// </summary>
    public static long PathHash(string path)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        var hash = offset;
        foreach (var ch in path)
        {
            var c = ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch;
            hash ^= c;
            hash *= prime;
        }

        return (long)hash;
    }

    /// <summary>
    /// 迁移 013 之后的一次性回填：`dirs.path_hash`（SQL 里没有哈希函数）。
    /// 按 2 万行一批填，填完 VACUUM 把重建表留下的空页还给文件系统 ——
    /// 不 VACUUM 的话文件大小不会变小（SQLite 只会复用空闲页）。
    /// 已经是新库 / 已回填过：只多一次 COUNT 查询。
    /// </summary>
    private void EnsureDirHashes()
    {
        long missing;
        using (var count = _connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM dirs WHERE path_hash IS NULL";
            missing = Convert.ToInt64(count.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        if (missing == 0)
            return;

        while (true)
        {
            var ids = new List<long>();
            var paths = new List<string>();

            using (var read = _connection.CreateCommand())
            {
                read.CommandText = """
                    SELECT id, path FROM dirs WHERE path_hash IS NULL ORDER BY id LIMIT 20000;
                    """;
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    ids.Add(reader.GetInt64(0));
                    paths.Add(reader.GetString(1));
                }
            }

            if (ids.Count == 0)
                break;

            using (var tx = _connection.BeginTransaction())
            using (var update = _connection.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = "UPDATE dirs SET path_hash = $h WHERE id = $id";
                var pH = update.Parameters.Add("$h", SqliteType.Integer);
                var pId = update.Parameters.Add("$id", SqliteType.Integer);

                for (var i = 0; i < ids.Count; i++)
                {
                    pH.Value = PathHash(paths[i]);
                    pId.Value = ids[i];
                    update.ExecuteNonQuery();
                }

                tx.Commit();
            }
        }

        // VACUUM 要把整库重写一遍，磁盘空间不够会失败。失败就不收这几十 MB 空闲页了 ——
        // 功能一点不受影响（SQLite 会复用空闲页），不能因为省空间把程序卡在启动这一步。
        try
        {
            using var vacuum = _connection.CreateCommand();
            vacuum.CommandText = "VACUUM";
            vacuum.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // 空间不够 / 库被别的连接锁着：跳过，文件大小维持原样
        }
    }

    public long GetOrCreateDir(string path, long? parentId, int depth)
    {
        // 命令与参数复用：这一条在 1 KB 门槛下要跑 8 万次，
        // 每行新建 SqliteCommand + 重新绑参是纯浪费（实测单这一条占写库时间 73%）。
        //
        // 定位靠 (path_hash, path) 双条件：哈希索引省掉把整条路径再存一遍（12 MB），
        // 双条件保证万一两个路径撞了哈希也不会串行。
        var command = _cmdDirUpsert ??= CreateDirUpsertCommand();
        command.Transaction = _batchTx;

        var hash = PathHash(path);

        command.Parameters["$path"].Value = path;
        command.Parameters["$hash"].Value = hash;
        command.Parameters["$parent"].Value = (object?)parentId ?? DBNull.Value;
        command.Parameters["$depth"].Value = depth;

        return (long)command.ExecuteScalar()!;
    }

    private SqliteCommand CreateDirUpsertCommand()
    {
        var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO dirs (path, path_hash, parent_id, depth)
            SELECT $path, $hash, $parent, $depth
             WHERE NOT EXISTS (SELECT 1 FROM dirs WHERE path_hash = $hash AND path = $path);
            SELECT id FROM dirs WHERE path_hash = $hash AND path = $path;
            """;
        command.Parameters.Add("$path", SqliteType.Text);
        command.Parameters.Add("$hash", SqliteType.Integer);
        command.Parameters.Add("$parent", SqliteType.Integer);
        command.Parameters.Add("$depth", SqliteType.Integer);
        return command;
    }

    /// <summary>批量写目录指标。一个事务，81k 行不逐行 autocommit（不变量 1 的性能侧保障）。</summary>
    public void InsertMetrics(IReadOnlyList<MetricRow> rows)
    {
        if (rows.Count == 0)
            return;

        // 批量化作用域里复用外层事务（整批一个提交）；没人开作用域时自己开一个，
        // 老调用方（直接调 InsertMetrics 的）行为不变。
        var outer = _batchTx;
        using var transaction = outer is null ? _connection.BeginTransaction() : null;
        using var command = _connection.CreateCommand();
        command.Transaction = outer ?? transaction;
        command.CommandText = """
            INSERT INTO dir_metrics
              (snapshot_id, dir_id, alloc, link, self_alloc, file_count, cloud_count, delta, child_dirs, child_alloc, size, denied, own_link, own_files, own_cloud, own_delta, self_denied)
            VALUES ($snap, $dir, $alloc, $link, $self, $files, $cloud, $delta, $childDirs, $childAlloc, $size, $denied, $ownLink, $ownFiles, $ownCloud, $ownDelta, $selfDenied);
            """;

        var snap = command.Parameters.Add("$snap", SqliteType.Integer);
        var dir = command.Parameters.Add("$dir", SqliteType.Integer);
        var alloc = command.Parameters.Add("$alloc", SqliteType.Integer);
        var link = command.Parameters.Add("$link", SqliteType.Integer);
        var self = command.Parameters.Add("$self", SqliteType.Integer);
        var files = command.Parameters.Add("$files", SqliteType.Integer);
        var cloud = command.Parameters.Add("$cloud", SqliteType.Integer);
        var delta = command.Parameters.Add("$delta", SqliteType.Integer);
        var childDirs = command.Parameters.Add("$childDirs", SqliteType.Integer);
        var childAlloc = command.Parameters.Add("$childAlloc", SqliteType.Integer);
        var size = command.Parameters.Add("$size", SqliteType.Integer);
        var denied = command.Parameters.Add("$denied", SqliteType.Integer);
        var ownLink = command.Parameters.Add("$ownLink", SqliteType.Integer);
        var ownFiles = command.Parameters.Add("$ownFiles", SqliteType.Integer);
        var ownCloud = command.Parameters.Add("$ownCloud", SqliteType.Integer);
        var ownDelta = command.Parameters.Add("$ownDelta", SqliteType.Integer);
        var selfDenied = command.Parameters.Add("$selfDenied", SqliteType.Integer);

        foreach (var row in rows)
        {
            snap.Value = row.SnapshotId;
            dir.Value = row.DirId;
            alloc.Value = row.Alloc;
            link.Value = row.Link;
            self.Value = row.SelfAlloc;
            files.Value = row.FileCount;
            cloud.Value = row.CloudCount;
            delta.Value = (object?)row.Delta ?? DBNull.Value;
            childDirs.Value = (object?)row.ChildDirs ?? DBNull.Value;
            childAlloc.Value = (object?)row.ChildAlloc ?? DBNull.Value;
            size.Value = row.Size;
            denied.Value = row.Denied;
            ownLink.Value = row.OwnLink;
            ownFiles.Value = row.OwnFiles;
            ownCloud.Value = row.OwnCloud;
            ownDelta.Value = (object?)row.OwnDelta ?? DBNull.Value;
            selfDenied.Value = row.SelfDenied;
            command.ExecuteNonQuery();
        }

        transaction?.Commit();
    }

    /// <summary>写归属（app/cat/form/confidence）。一条目录一份。</summary>
    public void InsertAttribution(long snapshotId, long dirId, string? appId, string categoryId, string form, string confidence)
    {
        // 同 GetOrCreateDir：1 KB 门槛下 8 万次调用，命令与参数都复用；
        // 四个短串先翻成字典 id（缓存住，不同的串只有几十个）。
        var command = _cmdInsertAttribution ??= CreateInsertAttributionCommand();
        command.Transaction = _batchTx;

        command.Parameters["$snap"].Value = snapshotId;
        command.Parameters["$dir"].Value = dirId;
        command.Parameters["$app"].Value = appId is null ? DBNull.Value : AttrRef(AttrKind.App, appId);
        command.Parameters["$cat"].Value = AttrRef(AttrKind.Category, categoryId);
        command.Parameters["$form"].Value = AttrRef(AttrKind.Form, form);
        command.Parameters["$conf"].Value = AttrRef(AttrKind.Confidence, confidence);
        command.ExecuteNonQuery();
    }

    /// <summary>归属字典的四个维度。数值落库，改顺序会让历史行串味。</summary>
    private enum AttrKind
    {
        App = 1,
        Category = 2,
        Form = 3,
        Confidence = 4,
    }

    /// <summary>短串 → 字典 id。没有就新增（id = 该维度当前最大值 + 1）。
    /// 主体名在落库前统一走 <see cref="AppNames.Normalize"/>（中英文空格 + 指纹库规范名）。
    /// </summary>
    private int AttrRef(AttrKind kind, string name)
    {
        if (kind == AttrKind.App)
            name = AppNames.Normalize(name);
        if (_attrRefs.TryGetValue(((int)kind, name), out var known))
            return known;

        using var command = _connection.CreateCommand();
        command.Transaction = _batchTx;
        command.CommandText = """
            INSERT INTO dir_attr_dict (kind, id, name)
            VALUES ($kind, COALESCE((SELECT MAX(id) FROM dir_attr_dict WHERE kind = $kind), 0) + 1, $name)
            ON CONFLICT(kind, name) DO NOTHING;
            SELECT id FROM dir_attr_dict WHERE kind = $kind AND name = $name;
            """;
        command.Parameters.AddWithValue("$kind", (int)kind);
        command.Parameters.AddWithValue("$name", name);

        var id = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        _attrRefs[((int)kind, name)] = id;
        return id;
    }

    private SqliteCommand CreateInsertAttributionCommand()
    {
        var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO dir_attr (snapshot_id, dir_id, app_ref, cat_ref, form_ref, conf_ref)
            VALUES ($snap, $dir, $app, $cat, $form, $conf);
            """;
        command.Parameters.Add("$snap", SqliteType.Integer);
        command.Parameters.Add("$dir", SqliteType.Integer);
        command.Parameters.Add("$app", SqliteType.Integer);
        command.Parameters.Add("$cat", SqliteType.Integer);
        command.Parameters.Add("$form", SqliteType.Integer);
        command.Parameters.Add("$conf", SqliteType.Integer);
        return command;
    }

    /// <summary>按 watermark 增量读指标（流式：<c>WHERE row_id &gt; after</c>）。</summary>
    public IReadOnlyList<(long RowId, MetricRow Row)> ReadMetrics(long snapshotId, long afterRowId, int limit)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT row_id, snapshot_id, dir_id, alloc, link, self_alloc, file_count, cloud_count, delta, child_dirs, child_alloc, size, denied,
                   own_link, own_files, own_cloud, own_delta, self_denied
              FROM dir_metrics
             WHERE snapshot_id = $snap AND row_id > $after
             ORDER BY row_id
             LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);
        command.Parameters.AddWithValue("$after", afterRowId);
        command.Parameters.AddWithValue("$limit", limit);

        var result = new List<(long, MetricRow)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var rowId = reader.GetInt64(0);
            var row = new MetricRow(
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt32(6),
                reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetInt32(9),
                reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.IsDBNull(11) ? 0 : reader.GetInt64(11),
                reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
                reader.IsDBNull(13) ? 0 : reader.GetInt64(13),
                reader.IsDBNull(14) ? 0 : reader.GetInt32(14),
                reader.IsDBNull(15) ? 0 : reader.GetInt64(15),
                reader.IsDBNull(16) ? null : reader.GetInt64(16),
                reader.IsDBNull(17) ? 0 : reader.GetInt32(17));
            result.Add((rowId, row));
        }

        return result;
    }

    public int CountMetrics(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM dir_metrics WHERE snapshot_id = $snap";
        command.Parameters.AddWithValue("$snap", snapshotId);
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 迁移路径专用：把一条历史 ndjson 记录原样灌库。status 直接落 <c>done</c>（历史快照本来就是终态），
    /// <c>started_at</c> 用原记录的 <c>t</c>，<c>raw_json</c> 存原文供字节可逆导出。
    /// </summary>
    public long InsertMigratedSnapshot(string startedAt, string root, string totalsJson, string rawJson)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO snapshots (started_at, finished_at, root, mode, engine, status, duration_ms, totals_json, raw_json)
            VALUES ($started, $started, $root, 'elevated', 'ntquery', 'done', NULL, $totals, $raw);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$started", startedAt);
        command.Parameters.AddWithValue("$root", ScanPath.NormalizeRoot(root));
        command.Parameters.AddWithValue("$totals", totalsJson);
        command.Parameters.AddWithValue("$raw", rawJson);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// 一份快照的卷根（<c>C:\</c> / <c>D:\</c>）。找不到返回空串。
    ///
    /// **别为拿这一项去用 <see cref="ListSnapshots"/>**：那张表带着 <c>raw_json</c>，
    /// 本机 37 份合计 34 MB（单份最大 1.3 MB），而这段现在要跑在「首屏加载」的关键路径上
    /// （缓存键要 root）。一次全表扫就是 100 ms 上下，实测占了整条首屏时间的 1/8。
    /// </summary>
    public string RootOf(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT root FROM snapshots WHERE id = $id";
        command.Parameters.AddWithValue("$id", snapshotId);
        return command.ExecuteScalar() as string ?? string.Empty;
    }

    /// <summary>快照清单（id / root / started_at / raw_json），供导出与对账用。</summary>
    public IReadOnlyList<(long Id, string Root, string StartedAt, string? RawJson)> ListSnapshots()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT id, root, started_at, raw_json FROM snapshots ORDER BY id";
        var result = new List<(long, string, string, string?)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add((
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return result;
    }

    /// <summary>
    /// 一份快照的开始时间（显示用的时间标签就取自它）。找不到返回 null。
    ///
    /// **同样别用 <see cref="ListSnapshots"/> 取这一列** —— 那张表带着 <c>raw_json</c>，
    /// 本机几十份合计三十几 MB，而 <c>BuildPart</c> 每切一份快照都要问一次时间。
    /// 2026-11-20 用累计分配量量出来的：为了这一个字符串，切一份快照白分配 66 MB，
    /// 是「一次切换 258 MB」里最大的一项。
    /// </summary>
    public string? StartedAtOf(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT started_at FROM snapshots WHERE id = $id";
        command.Parameters.AddWithValue("$id", snapshotId);
        return command.ExecuteScalar() as string;
    }

    /// <summary>
    /// 一份快照的卷级摘要 JSON（dirCount / fileCount / dirAlloc / cloudBytes / deniedCount /
    /// total / avail / used / cluster / scanSec）。面板的趋势线与概览卡读它。
    /// </summary>
    public string? ReadTotalsJson(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT totals_json FROM snapshots WHERE id = $id";
        command.Parameters.AddWithValue("$id", snapshotId);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : (string)value;
    }

    /// <summary>
    /// 全部 done 快照的 (id, started_at, totals_json)，按时间正序。趋势序列用。
    /// 传 root 只取该卷的 —— 多卷之后趋势线不能把别的盘的数据混进来。
    /// </summary>
    public IReadOnlyList<(long Id, string StartedAt, string? Totals)> ListDoneSnapshots(string? root = null)
    {
        using var command = _connection.CreateCommand();
        if (root is null)
        {
            command.CommandText =
                "SELECT id, started_at, totals_json FROM snapshots WHERE status = 'done' ORDER BY id";
        }
        else
        {
            command.CommandText =
                "SELECT id, started_at, totals_json FROM snapshots WHERE status = 'done' AND root COLLATE NOCASE = $root ORDER BY id";
            command.Parameters.AddWithValue("$root", root);
        }

        var result = new List<(long, string, string?)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add((
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return result;
    }

    /// <summary>
    /// 按 id 取一份 done 快照的头部信息（根 / 开始时间 / 权限口径 / 卷级 totals）。
    /// 不存在或还没跑完时返回 null —— 面板允许「跟任意一份更早的快照对比」，
    /// 用户点的那一行必须先确认它在库里、且真的 done，否则算出来的是半截数据。
    /// </summary>
    public (long Id, string Root, string StartedAt, string Mode, string? Totals)? FindDoneSnapshot(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText =
            "SELECT id, root, started_at, mode, totals_json FROM snapshots " +
            "WHERE id = $id AND status = 'done'";
        command.Parameters.AddWithValue("$id", snapshotId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        return (reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    /// <summary>
    /// 同一条链上的上一份 done 快照：root + mode 相同的、id 比它小的最后一份。
    /// 拿不到就返回 null（链头，没有可比对象）。
    ///
    /// **不能拿「列表里的前一个」当上一份**：那个可能是别的权限口径、甚至别的卷。
    /// 普通扫描比管理员少看见几百个目录，两个口径的 used / 目录树合计相减都是假数。
    ///
    /// **engine 不参与判据**（2026-12-07 用户定）：同一个卷、同样的权限，升级后引擎从
    /// ntquery 换成 mft，历史不该断。代价是那一次 delta 里会掺进引擎差异
    /// （MFT 能读 SVI 内部、metaBytes 口径也不同），表现为一次跳变 —— 这是可接受的，
    /// 用户要的是「同权限下一直可比」，而不是「引擎一变就重新开始」。
    /// 权限（mode）不同仍然不可比：那是看得见 / 看不见的区别，不是测量精度的区别。
    /// </summary>
    public (long Id, string StartedAt, string? Totals)? PreviousInChain(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT p.id, p.started_at, p.totals_json
              FROM snapshots c
              JOIN snapshots p
                ON p.root = c.root AND p.mode = c.mode
               AND p.status = 'done' AND p.id < c.id
             WHERE c.id = $id
             ORDER BY p.id DESC
             LIMIT 1
            """;
        command.Parameters.AddWithValue("$id", snapshotId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        return (reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    /// <summary>
    /// 估算一份「全盘」快照占多少字节。取最近一份 <c>X:\</c> 根的 done 快照，按它的目录数算。
    ///
    /// 为什么用目录数乘常数：库里没有逐快照的字节统计（<c>dbstat</c> 没编进 e_sqlite3，
    /// 实测 <c>select * from dbstat</c> 直接报 no such table）。而快照体积几乎全由
    /// <c>dir_metrics</c> 决定 —— 它每份快照都整份写（每目录一行、定长整数列），跨机器也稳。
    ///
    /// **两个常数要分开**（2026-11-15 实测修正）：
    ///   · <see cref="BytesPerDir"/> —— 已有历史快照时的增量。此时 <c>dirs</c> 按路径复用、
    ///     <c>dir_attr</c> 走 base 差异只写几百行，一份快照基本就是 dir_metrics 的 8.7 万行。
    ///     实测：VACUUM 前后对比，87,742 个目录的快照净占 5,398,528 B ⇒ 61.5 B/目录。
    ///   · <see cref="FirstBytesPerDir"/> —— 该卷第一份快照，<c>dirs</c> 要全插、归属要全量写。
    ///     实测：9,809 个目录 = 1,060,864 B ⇒ 108 B/目录。
    ///
    /// 老代码只有一个 108，日常增量被高估约 1.75 倍（设置页把 5.2 MB 写成 9.0 MB）。
    /// </summary>
    public const int BytesPerDir = 62;

    /// <summary>该卷第一份快照每目录的字节数（dirs 全插 + 归属全量写）。见 <see cref="BytesPerDir"/>。</summary>
    public const int FirstBytesPerDir = 108;

    /// <summary>
    /// 最近一份全盘快照的 (id, 目录数, 该卷已有多少份 done 快照)。只扫过子目录时返回 null ——
    /// 拿 1 个目录的子目录扫描当参照会把「一份约 4 KB」写给用户，那是误导。
    /// 份数用来区分「首份」和「增量」，两者每目录字节差近一倍。
    /// </summary>
    public (long Id, int DirCount, int SnapCount)? LatestVolumeSnapshot()
    {
        using var command = _connection.CreateCommand();
        command.CommandText =
            "SELECT s.id, (SELECT COUNT(*) FROM dir_metrics m WHERE m.snapshot_id = s.id), " +
            "       (SELECT COUNT(*) FROM snapshots s2 WHERE s2.root = s.root AND s2.status = 'done') " +
            "FROM snapshots s " +
            "WHERE s.status = 'done' AND length(s.root) = 3 " +
            "ORDER BY s.id DESC LIMIT 1;";

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return (reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    /// <summary>
    /// 只保留**最新**的 <paramref name="keep"/> 份 done 快照，更早的连同它们的
    /// <c>dir_metrics</c> / <c>dir_attribution</c> / <c>hardlinks</c> /
    /// <c>reconciliation_runs</c> / <c>elevation_delta</c> 一起删掉。返回删掉的份数。
    ///
    /// <c>dirs</c> 是跨快照共用的路径表（按 path 去重），**不能删** —— 别的快照还在引用。
    /// <c>pending_items</c> 自 migration 006 起不再挂 snapshot_id（按 path 存），这里不能再去
    /// DELETE 那个列：多带它一条，整条语句就以「no such column」失败、事务回滚，裁剪静默失效。
    /// </summary>
    public int PruneSnapshots(int keep)
    {
        if (keep < 1)
            keep = 1;

        var ids = ListDoneSnapshotRoots().Select(s => s.Id).ToList();   // 按 id 正序
        if (ids.Count <= keep)
            return 0;

        return DeleteSnapshots(ids.Take(ids.Count - keep).ToList());
    }

    /// <summary>
    /// 按 id 删快照。返回实际删掉的份数（不存在的 id 直接跳过）。
    ///
    /// 跟 <see cref="PruneSnapshots"/> 只差「删哪几份」：那边按「保留最新 N 份」算，
    /// 这边由调用方点名。删除本体、delta 修复、归属 base 回收全部共用。
    ///
    /// 删的是**中间**那份时，同链里紧跟着它的下一份 delta 是对着已删数据算的，
    /// 也要清掉 —— <see cref="NullChainHeadDelta"/> 只处理链头。
    ///
    /// **不做 VACUUM**：删掉的页进 free list，会被下一次扫描的写入复用。596 MB 的库
    /// 为一份快照（约 7–10 MB）重写一遍不值得，要立刻还给磁盘得单独跑
    /// <see cref="Vacuum"/>。
    /// </summary>
    public int DeleteSnapshots(IReadOnlyCollection<long> ids)
    {
        if (ids is null || ids.Count == 0)
            return 0;

        var wanted = ids.Distinct().ToList();

        // 删除前先记下每条链断在哪：中间那份没了，后面那份的根 delta 就对不上任何人。
        var doomed = new List<(long Id, string Root, string Mode)>(wanted.Count);
        using (var query = _connection.CreateCommand())
        {
            var names = new string[wanted.Count];
            for (var i = 0; i < wanted.Count; i++)
            {
                names[i] = "$p" + i;
                query.Parameters.AddWithValue(names[i], wanted[i]);
            }

            query.CommandText =
                $"SELECT id, root, mode FROM snapshots WHERE id IN ({string.Join(", ", names)})";
            using var reader = query.ExecuteReader();
            while (reader.Read())
                doomed.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }

        if (doomed.Count == 0)
            return 0;

        using var transaction = _connection.BeginTransaction();

        // 有 snapshot_id 的表逐个清。顺序无所谓，没有外键级联，下面统一删 snapshots 行。
        string[] tables =
        [
            "dir_metrics", "dir_attr",
            "hardlinks", "reconciliation_runs", "elevation_delta",
        ];

        foreach (var table in tables)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table} WHERE snapshot_id = $s";
            var p = command.Parameters.Add("$s", SqliteType.Integer);
            foreach (var (id, _, _) in doomed)
            {
                p.Value = id;
                command.ExecuteNonQuery();
            }
        }

        using (var del = _connection.CreateCommand())
        {
            del.Transaction = transaction;
            del.CommandText = "DELETE FROM snapshots WHERE id = $s";
            var p = del.Parameters.Add("$s", SqliteType.Integer);
            foreach (var (id, _, _) in doomed)
            {
                p.Value = id;
                del.ExecuteNonQuery();
            }
        }

        // 中间那份被删：同链里紧跟着它的下一份，delta 对的是已经不存在的快照，清掉。
        // 删的是链头的情况由下面的 NullChainHeadDelta 兜。
        foreach (var (id, root, mode) in doomed)
        {
            using var next = _connection.CreateCommand();
            next.Transaction = transaction;
            next.CommandText = """
                SELECT id FROM snapshots
                 WHERE status = 'done' AND root = $r AND mode = $m AND id > $i
                 ORDER BY id LIMIT 1
                """;
            next.Parameters.AddWithValue("$r", root);
            next.Parameters.AddWithValue("$m", mode);
            next.Parameters.AddWithValue("$i", id);
            if (next.ExecuteScalar() is long nextId)
                NullRootDelta(transaction, nextId, root);
        }

        NullChainHeadDelta(transaction);

        // 归属 base 是按「规则版本」共享的，可能还有别的快照在用 —— 只清没人引用的。
        // 留着不管的话，改几次规则就攒几份 8 万行的 base，比不共享还占地方。
        foreach (var cleanup in new[]
                 {
                     "DELETE FROM dir_attr_base WHERE set_id NOT IN (SELECT attr_set_id FROM snapshots WHERE attr_set_id IS NOT NULL)",
                     "DELETE FROM attr_set WHERE id NOT IN (SELECT attr_set_id FROM snapshots WHERE attr_set_id IS NOT NULL)",
                 })
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = cleanup;
            command.ExecuteNonQuery();
        }

        _baseCache.Clear();

        transaction.Commit();
        return doomed.Count;
    }

    /// <summary>
    /// 回收已删快照占的页。DELETE 只把页放进 free list，文件不会自己变小 ——
    /// 删完看大小没变别以为没删掉。只在手工维护时跑：整库重写，大库要几秒。
    /// </summary>
    /// <summary>
    /// 整棵目录树：父路径 → 直接子目录路径（键已小写、去掉尾反斜杠）。
    ///
    /// P1 判「子目录各自是什么」时要的就是这个结构，而扫描阶段早把它写进 `dirs` 表了 ——
    /// 再去枚举一遍文件系统纯属重复劳动：实测 `C://Users//<user>` 一棵树枚举要 2.2 s，
    /// 查表是毫秒级，而且不受权限影响（`「开始」菜单` 那种 junction 直接是表里的一行）。
    ///
    /// 一次全量读进内存（本机 6.6 万个父目录）。改成按需查会变成 N 次往返，
    /// 而 P1 递归本来就要遍历大半个树。
    ///
    /// **只含当前视图**（2026-11-26 改）：`dirs` 是只追加的字典表，卸载掉的目录行永远留着
    /// （`DELETE FROM dirs` 全项目没有），直接全表 JOIN 会把它们当成现存子目录。
    /// `PF (x86)\MSI` 是现场：磁盘上只剩 `MSI_Driver_Utility_Installer`，树里还挂着早已卸载的
    /// `MSI Center` 整棵 49 行，于是「唯一子目录 → 壳」被一个不存在的兄弟挡掉。
    /// 推导要回答的是「这层现在有什么」，不是「这层历史上装过什么」。
    ///
    /// <paramref name="snapshotId"/> 给了就只取那一份快照；不给取**每个卷根最新完成快照**的
    /// 并集 —— 子目录扫描的快照（`C:\Windows\Fonts`）不算，判据同
    /// <see cref="LatestDoneSnapshotIdForVolume"/>，否则它比卷快照新时会顶替整卷视图。
    /// </summary>
    public Dictionary<string, IReadOnlyList<string>> ReadDirTree(long? snapshotId = null)
    {
        using var command = _connection.CreateCommand();
        if (snapshotId is { } id)
        {
            command.CommandText = """
                SELECT p.path, c.path
                  FROM dir_metrics cm
                  JOIN dirs c ON c.id = cm.dir_id
                  JOIN dirs p ON p.id = c.parent_id
                 WHERE cm.snapshot_id = $snap
                 ORDER BY p.path;
                """;
            command.Parameters.AddWithValue("$snap", id);
        }
        else
        {
            // length(root) = 3 且第 2 位是冒号 = 盘符根（C:\）。`status = 'done'` 才算数，
            // 半途失败的那份目录集合是残的，拿它当「现状」会凭空判出一堆已消失的目录。
            command.CommandText = """
                SELECT p.path, c.path
                  FROM dir_metrics cm
                  JOIN dirs c ON c.id = cm.dir_id
                  JOIN dirs p ON p.id = c.parent_id
                 WHERE cm.snapshot_id IN (
                       SELECT MAX(id) FROM snapshots
                        WHERE status = 'done'
                          AND length(root) = 3
                          AND substr(root, 2, 1) = ':'
                        GROUP BY upper(substr(root, 1, 1)))
                 ORDER BY p.path;
                """;
        }

        var tree = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var parent = TreeKey(reader.GetString(0));
            if (!tree.TryGetValue(parent, out var kids))
                tree[parent] = kids = [];

            kids.Add(reader.GetString(1));
        }

        var result = new Dictionary<string, IReadOnlyList<string>>(tree.Count, StringComparer.Ordinal);
        foreach (var (parent, kids) in tree)
            result[parent] = kids;

        return result;
    }

    /// <summary>目录树的键：小写 + 去尾反斜杠。与 <see cref="ReadDirTree"/> 一一对应。</summary>
    public static string TreeKey(string path)
        => path.ToLowerInvariant().TrimEnd('\\');

    public void Vacuum()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "VACUUM";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 把每条 (root, mode) 链头那份快照的**根目录** delta 清成 NULL。
    /// 只清根那一行：目录级 delta 服务于「变化」视图，取值本身仍然成立，清掉等于把历史变化抹了。
    /// 链头 = 同一链里没有更早快照的那一份。engine 不参与判据 —— 与
    /// <see cref="PreviousInChain"/> 一致，否则删完老快照后引擎切换那条边界的 delta 永远清不掉。
    ///
    /// 根目录行不能靠 <c>depth = 0</c> 或 <c>parent_id IS NULL</c> 认：前者对子目录也成立
    /// （实测 C:\ 与 C:\Users 的 depth 都是 0），后者会匹配到一条带尾斜杠的脏路径
    /// （C:\Windows\Fonts\）。只能按 <c>dirs.path = snapshots.root</c> 相等来认。
    ///
    /// **逐个点更新，不写一句带子查询的 UPDATE**：`dirs.path` 从迁移 013 起已经没有索引
    /// （唯一性改由 path_hash 承担），原来那句 `WHERE dir_id IN (SELECT ... WHERE d.path =
    /// (SELECT root ...))` 会对每一行 dir_metrics 全表扫一遍 dirs —— 3 份快照 × 7.6 万目录 ×
    /// 7.6 万行。2026-11-07 实测：设置里把快照上限从 30 改成 3，窗口卡死三分多钟没结束。
    /// 现在按 (path_hash, path) 取一次根目录 id，再走 idx_metrics_dir(dir_id, snapshot_id) 点更新。
    /// </summary>
    private void NullChainHeadDelta(SqliteTransaction transaction)
    {
        var heads = new List<(long Id, string Root)>(4);
        using (var query = _connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT s.id, s.root FROM snapshots s
                 WHERE s.status = 'done'
                   AND NOT EXISTS (
                         SELECT 1 FROM snapshots p
                          WHERE p.status = 'done' AND p.id < s.id
                            AND p.root = s.root AND p.mode = s.mode)
                """;
            using var reader = query.ExecuteReader();
            while (reader.Read())
                heads.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        foreach (var (id, root) in heads)
            NullRootDelta(transaction, id, root);
    }

    /// <summary>
    /// 把一份快照的**根目录** delta 清成 NULL。
    ///
    /// 逐个点更新，不写带子查询的 UPDATE：`dirs.path` 从迁移 013 起没有索引，
    /// `WHERE dir_id IN (SELECT ... WHERE d.path = (SELECT root ...))` 会对每一行
    /// dir_metrics 全表扫一遍 dirs（2026-11-07 实测：快照上限 30→3 卡死三分多钟）。
    ///
    /// 根目录行不能靠 depth = 0 或 parent_id IS NULL 认：前者对子目录也成立，
    /// 后者会匹配到一条带尾斜杠的脏路径。只能按 dirs.path = snapshots.root 相等来认。
    /// </summary>
    private void NullRootDelta(SqliteTransaction transaction, long snapshotId, string root)
    {
        long dirId;
        using (var find = _connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT id FROM dirs WHERE path_hash = $h AND path = $p";
            find.Parameters.AddWithValue("$h", PathHash(root));
            find.Parameters.AddWithValue("$p", root);
            var got = find.ExecuteScalar();
            // 根路径在 dirs 里找不到（子目录扫描 + 尾斜杠那种脏路径）：本来就没得清
            if (got is null or DBNull) return;
            dirId = (long)got;
        }

        using var update = _connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            "UPDATE dir_metrics SET delta = NULL "
            + "WHERE snapshot_id = $s AND dir_id = $d AND delta IS NOT NULL";
        update.Parameters.AddWithValue("$s", snapshotId);
        update.Parameters.AddWithValue("$d", dirId);
        update.ExecuteNonQuery();
    }

    /// <summary>
    /// 快照列表用的一行：时间 / 权限 / 引擎 / 目录数 / 目录合计 / 根 delta / 卷容量原始 totals。
    /// <c>Delta</c> 是**同 root/mode/engine 的上一份**算出来的（不变量 6），
    /// 没有可比对象时为 null —— 跨权限模式的差值是假的，宁可空着。
    /// </summary>
    public sealed record SnapshotRowDigest(
        long Id, string StartedAt, string Mode, long DirAlloc, long? Delta, string? Totals,
        string Engine, string Note = "");

    /// <summary>一条增长行（CLI <c>growth</c>）：目录路径、增量、当前占用、文件数，以及基线占用（对比任意两份时给）。</summary>
    public sealed record GrowthRow(long DirId, string Path, long Delta, long Alloc, int Files, long AllocFrom = 0);

    /// <summary>
    /// 该卷全部 done 快照的列表行（含卷容量缺失的老快照 —— 列表要显示它们，
    /// 只是那一列画成「—」）。
    ///
    /// 为什么不复用 <see cref="ListDoneSnapshots"/>：那个不带 mode 和 delta，
    /// 而列表要按「同权限」口径显示变化。一次 join 拿到，避免 N 次查询。
    ///
    /// <para>
    /// **根目录必须靠 <c>path_hash</c> 定位，不能用 <c>d.path = $root</c>**（2026-11-24）。
    /// <c>dirs.path</c> 上没有索引，写成 path 比较就是全表扫 27.9 万行 —— 实测 **2.6 s**，
    /// 而结果永远只有 1 行（根目录）。这条查询在每次首屏构建的必经路径上，
    /// 是冷启动最大的单笔开销（3.4 s 里占 2.6 s）。hash 只用来命中
    /// <c>idx_dirs_hash</c>，后面仍按 path 精确校验，撞哈希也不会串行。
    /// </para>
    /// </summary>
    public IReadOnlyList<SnapshotRowDigest> ListSnapshotRows(string root)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT s.id, s.started_at, s.mode, s.totals_json,
                   COALESCE(m.alloc, 0), m.delta, s.engine, s.note
              FROM snapshots s
              LEFT JOIN dirs d       ON d.path_hash = $hash AND d.path = $root
              LEFT JOIN dir_metrics m ON m.snapshot_id = s.id AND m.dir_id = d.id
             WHERE s.status = 'done' AND s.root = $root
             ORDER BY s.id;
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$hash", PathHash(root));

        var list = new List<SnapshotRowDigest>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new SnapshotRowDigest(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                reader.IsDBNull(7) ? string.Empty : reader.GetString(7)));
        }

        return list;
    }

    /// <summary>
    /// 写一份快照的备注（<c>snapshots.note</c>，迁移 024）。空串 = 没有备注 / 删除备注。
    /// 只改这一列，不动其它字段；返回受影响行数（0 = 这份快照不存在）。
    /// 备注随快照整行删除，不另建表、不写独立文件。
    /// </summary>
    public int UpdateSnapshotNote(long snapshotId, string note)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "UPDATE snapshots SET note = $note WHERE id = $id";
        command.Parameters.AddWithValue("$note", note ?? string.Empty);
        command.Parameters.AddWithValue("$id", snapshotId);
        return command.ExecuteNonQuery();
    }

    /// <summary>
    /// 一份快照里某个目录的**直接子目录**（path → 去重占用）。只读一层，不碰全表。
    ///
    /// 目录树按需加载后，每展开一次就要算「基线里这一层有什么」来补已删行。
    /// 早先那版把整份基线的 alloc 全读进内存再过滤（8.3 万行，实测 490 ms）——
    /// 为了一个目录的十几个子目录读整张表，纯亏。这里走 <c>dirs.parent_id</c> 直接下钻。
    /// </summary>
    public IReadOnlyList<(string Path, long Alloc)> ReadChildDirs(long snapshotId, string parentPath)
    {
        using var command = _connection.CreateCommand();
        // 先按 path_hash 命中（有索引），再用 path 精确校验 —— 光靠 path 是全表扫，
        // 8 万条目录时要几十毫秒，而这个查询每次展开都会跑一遍。
        command.CommandText = """
            SELECT d.path, m.alloc
              FROM dirs p
              JOIN dirs d        ON d.parent_id = p.id
              JOIN dir_metrics m ON m.dir_id = d.id AND m.snapshot_id = $s
             WHERE p.path_hash = $h AND p.path = $p
            """;
        command.Parameters.AddWithValue("$s", snapshotId);
        command.Parameters.AddWithValue("$h", PathHash(parentPath));
        command.Parameters.AddWithValue("$p", parentPath);

        var rows = new List<(string, long)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetInt64(1)));
        return rows;
    }

    /// <summary>
    /// 一份快照「目录树去重合计」= 卷根那一行的 <c>dir_metrics.alloc</c>。
    ///
    /// 隐藏占用（used − 目录树合计）要用它。不能只信 <c>totals_json.dirAlloc</c>：
    /// 脚本版 ndjson / 老库没有这个字段，缺了就会被当成 0、hidden 直接等于 used。
    /// 没有目录树（没导 dirs）时返回 0，调用方按「不知道」处理。
    /// </summary>
    public long RootDirAlloc(long snapshotId)
    {
        // **两步查，不要写成 JOIN dirs ON d.path = s.root** ——
        // dirs.path 上没有索引，那等于全表扫 27.9 万行（实测 45 ms/次），
        // 而这条在每次 diff 里要跑两遍（当前份 + 基线份）。
        // 先取卷根（单行查询），再用 path_hash 命中索引取那一行。
        var root = RootOf(snapshotId);
        if (root.Length == 0)
            return 0;

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(m.alloc, 0)
              FROM dirs d
              JOIN dir_metrics m ON m.snapshot_id = $id AND m.dir_id = d.id
             WHERE d.path_hash = $hash AND d.path = $root
            """;
        command.Parameters.AddWithValue("$id", snapshotId);
        command.Parameters.AddWithValue("$hash", PathHash(root));
        command.Parameters.AddWithValue("$root", root);
        var got = command.ExecuteScalar();
        return got is null or DBNull ? 0 : Convert.ToInt64(got, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 补齐 <c>dir_metrics</c> 的 <c>delta</c> / <c>own_delta</c>。
    ///
    /// 导入的 ndjson 只有占用、没有差值，于是快照列表的「较上次」整列是「—」——
    /// 哪怕每份快照的目录树都是完整的。口径跟 <see cref="BuildStep"/> 一致：
    /// <c>delta</c> = 本次去重占用 − 同链上一份同路径的占用（上一份没有这条路 = 新目录，按 0 算），
    /// <c>own_delta</c> = <c>delta</c> − 各直接子目录 <c>delta</c> 之和。
    /// 链 = 同 root / mode（不变量 6）。engine 不参与 —— 引擎升级不切断历史，
    /// 跨权限仍然相减无意义。
    ///
    /// **只补整份都还没有差值的快照**：扫描写进去的是现场数据（硬链接、排除目录都算过），
    /// 这里重算的只是「按路径对账」的近似，能不动就不动。
    /// 链上第一份没有可比对象，保持 NULL（页面画「—」，不是 0）。
    /// </summary>
    /// <returns>实际补了多少份快照。</returns>
    public int BackfillDeltas(string root)
    {
        var chainOf = new List<(long Id, string Mode)>();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText =
                "SELECT id, mode FROM snapshots WHERE status = 'done' AND root = $r ORDER BY id";
            command.Parameters.AddWithValue("$r", root);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                chainOf.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        var previous = new Dictionary<string, long?>(StringComparer.Ordinal);
        var filled = 0;

        using var transaction = _connection.BeginTransaction();

        foreach (var (id, mode) in chainOf)
        {
            var chain = mode;
            long? prevId = previous.TryGetValue(chain, out var prev) ? prev : null;
            previous[chain] = id;

            if (prevId is null || HasAnyDelta(id, transaction))
                continue;

            var prevAlloc = ReadAllocByPath(prevId.Value, transaction);
            var rows = ReadAllocRows(id, transaction);

            var childDelta = new Dictionary<string, long>(StringComparer.Ordinal);
            var deltas = new List<(long DirId, string Path, long Delta)>(rows.Count);
            foreach (var (dirId, path, alloc) in rows)
            {
                var delta = alloc - prevAlloc.GetValueOrDefault(path);
                deltas.Add((dirId, path, delta));

                var parent = Rules.Labeler.ParentPathOf(path);
                if (parent.Length > 0)
                    childDelta[parent] = childDelta.GetValueOrDefault(parent) + delta;
            }

            using var update = _connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                "UPDATE dir_metrics SET delta = $d, own_delta = $o WHERE snapshot_id = $s AND dir_id = $i";
            var pDelta = update.Parameters.Add("$d", SqliteType.Integer);
            var pOwn = update.Parameters.Add("$o", SqliteType.Integer);
            update.Parameters.AddWithValue("$s", id);
            var pDir = update.Parameters.Add("$i", SqliteType.Integer);

            foreach (var (dirId, path, delta) in deltas)
            {
                pDelta.Value = delta;
                pOwn.Value = delta - childDelta.GetValueOrDefault(path);
                pDir.Value = dirId;
                update.ExecuteNonQuery();
            }

            filled++;
        }

        transaction.Commit();
        return filled;
    }

    /// <summary>
    /// 把 <c>totals_json.dirAlloc</c> 补进老快照的摘要。
    ///
    /// 脚本版 ndjson 没有这个字段，导入后 `totals` 里一直缺着。读取端已经有回落
    /// （<see cref="RootDirAlloc"/>），所以页面显示不受影响；但摘要是「这份快照的卷级事实」，
    /// 缺字段会让以后任何直接读 totals 的代码再踩一次同一个坑，所以按目录树补回去。
    ///
    /// 只动**缺这个字段**的行（已经有的一字不改），值取卷根 <c>dir_metrics.alloc</c>，
    /// 与扫描写进去的 <c>rootRec.UniqueAlloc</c> 同一口径。目录树不完整时返回 0、跳过。
    /// </summary>
    /// <returns>补了多少份快照。</returns>
    public int BackfillTotals(string root)
    {
        var targets = new List<(long Id, string Totals, long Alloc)>();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = """
                SELECT s.id, s.totals_json, COALESCE(m.alloc, 0)
                  FROM snapshots s
                  JOIN dirs d        ON d.path = s.root
                  LEFT JOIN dir_metrics m ON m.snapshot_id = s.id AND m.dir_id = d.id
                 WHERE s.status = 'done' AND s.root = $r
                   AND instr(s.totals_json, '"dirAlloc":') = 0
                 ORDER BY s.id
                """;
            command.Parameters.AddWithValue("$r", root);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                targets.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2)));
        }

        var filled = 0;
        using var transaction = _connection.BeginTransaction();

        foreach (var (id, totals, alloc) in targets)
        {
            if (alloc <= 0)
                continue;

            var json = totals.TrimEnd();
            if (json.Length < 2 || json[^1] != '}')
                continue;

            var body = json[..^1].TrimEnd();
            if (body.Length > 0 && body[^1] == ',')
                body = body[..^1];

            var patched = body.TrimEnd() + (body.TrimEnd().EndsWith('{') ? "" : ",")
                        + "\"dirAlloc\":" + alloc.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + "}";

            using var update = _connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE snapshots SET totals_json = $j WHERE id = $id";
            update.Parameters.AddWithValue("$j", patched);
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
            filled++;
        }

        transaction.Commit();
        return filled;
    }

    /// <summary>这份快照里有没有任何一个 dir 已经有差值（有 = 扫描产出，别覆盖）。</summary>
    private bool HasAnyDelta(long snapshotId, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT EXISTS (SELECT 1 FROM dir_metrics WHERE snapshot_id = $s AND delta IS NOT NULL)";
        command.Parameters.AddWithValue("$s", snapshotId);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>该快照的 path → 去重占用。列少、不走归属 join，几千行只要几毫秒。</summary>
    private Dictionary<string, long> ReadAllocByPath(long snapshotId, SqliteTransaction transaction)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (_, path, alloc) in ReadAllocRows(snapshotId, transaction))
            map[path] = alloc;
        return map;
    }

    private List<(long DirId, string Path, long Alloc)> ReadAllocRows(long snapshotId, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT m.dir_id, d.path, m.alloc
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             WHERE m.snapshot_id = $s
            """;
        command.Parameters.AddWithValue("$s", snapshotId);

        var rows = new List<(long, string, long)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2)));
        return rows;
    }

    /// <summary>
    /// 全部 done 快照的 (id, root)，按 id 正序。按卷筛快照、按卷重算归属用它 ——
    /// <see cref="ListDoneSnapshots"/> 那份不带 root，跨卷场景分不出是谁的。
    /// </summary>
    public IReadOnlyList<(long Id, string Root)> ListDoneSnapshotRoots()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT id, root FROM snapshots WHERE status = 'done' ORDER BY id";

        var list = new List<(long, string)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetInt64(0), reader.GetString(1)));
        return list;
    }

    /// <summary>
    /// 每个卷最新一份 done 快照：root → (id, started_at, duration_ms, totals_json)。
    /// 首屏总览要「每个盘各显示自己的文件数 / 扫描耗时」，就是靠它一次查完。
    /// </summary>
    public IReadOnlyDictionary<string, (long Id, string StartedAt, int DurationMs, string? Totals)>
        LatestDoneByRoot()
    {
        using var command = _connection.CreateCommand();
        command.CommandText =
            "SELECT root, id, started_at, COALESCE(duration_ms, 0), totals_json " +
            "FROM snapshots WHERE status = 'done' ORDER BY id DESC";

        var result = new Dictionary<string, (long, string, int, string?)>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var root = reader.GetString(0);
            if (result.ContainsKey(root))
                continue;   // DESC 排序：第一个见到的就是最新的

            result[root] = (reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4));
        }

        return result;
    }

    // ---------------- appmap（规则表，migration 005） ----------------
    //
    // 规则从 appmap.json 搬进库之后，这里是唯一出入口。三条原因：
    //   · derive 补一条规则不再需要重写整个 JSON 文件
    //   · 按卷分（C 那 277 条是 C 盘专属，套到 D 盘既不命中又会污染 D 的推导）
    //   · 和快照同库同写者，不会出现「库更新了但 JSON 还是旧的」

    /// <summary>某卷的规则，含 <c>volume='*'</c> 的共享规则。</summary>
    public IReadOnlyList<AppMapRuleRow> ReadAppMapRules(string volume)
    {
        using var command = _connection.CreateCommand();
        // 按 key 字母序（不区分大小写），seq 只做稳定兜底。
        // 原来是 (volume, seq) = 入库顺序，规则页看着就是「谁先加的排前面」，
        // 几百条之后根本找不到东西。页面自己也排一遍，这里对齐是给 CLI/导出用的。
        command.CommandText =
            "SELECT key, is_pattern, form, app, cat, note, source FROM appmap_rules " +
            "WHERE volume = $vol OR volume = '*' ORDER BY key COLLATE NOCASE, seq";
        command.Parameters.AddWithValue("$vol", volume);

        var list = new List<AppMapRuleRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AppMapRuleRow(
                reader.GetString(0),
                reader.GetInt32(1) != 0,
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? "manual" : reader.GetString(6)));
        }

        return list;
    }

    /// <summary>
    /// 自动归档页要的：某卷 <c>source='auto'</c> 的规则。
    /// 多带一个 <c>updated_at</c>，页面按时间倒序看着才像「这次扫出来的东西」。
    /// </summary>
    public IReadOnlyList<(AppMapRuleRow Rule, string UpdatedAt)> ReadAutoRules(string volume)
    {
        using var command = _connection.CreateCommand();
        command.CommandText =
            "SELECT key, is_pattern, form, app, cat, note, source, updated_at FROM appmap_rules " +
            "WHERE volume = $vol AND source = 'auto' ORDER BY updated_at DESC, key COLLATE NOCASE";
        command.Parameters.AddWithValue("$vol", volume);

        var list = new List<(AppMapRuleRow, string)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add((
                new AppMapRuleRow(
                    reader.GetString(0),
                    reader.GetInt32(1) != 0,
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? "manual" : reader.GetString(6)),
                reader.GetString(7)));
        }

        return list;
    }

    /// <summary>类别表，顺序即下标。空表返回空列表。</summary>
    public IReadOnlyList<string> ReadAppMapCategories()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT name FROM appmap_categories ORDER BY idx";

        var list = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0));

        return list;
    }

    /// <summary>
    /// 全库出现过的应用名（跨卷去重）。规则页「应用名」那个选择框用它 ——
    /// 应用不是独立的表，它就是规则里的那串名字，没有别的权威清单。
    /// 按名字排；换到没扫过的卷也照样能选到已有的应用。
    /// </summary>
    public IReadOnlyList<string> ReadAppMapAppNames()
    {
        using var command = _connection.CreateCommand();
        command.CommandText =
            "SELECT DISTINCT app FROM appmap_rules " +
            "WHERE app IS NOT NULL AND app <> '' ORDER BY app COLLATE NOCASE";

        var list = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    /// <summary>
    /// 每个应用「当前用的是哪个分类」（跨全部卷）。规则页在选已有主体时把分类带过来用。
    ///
    /// 同一个应用名可能因为多卷、多时期留下**不同的分类**（老数据里出现过）。
    /// 这里取出现次数最多的那个；并列时取字典序靠前的 —— 求个稳定，
    /// 不然同一份库每次打开页面带出来的分类都可能不一样。
    /// </summary>
    public IReadOnlyDictionary<string, string> ReadAppMapAppCats()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT app, cat, COUNT(*) AS n
              FROM appmap_rules
             WHERE app IS NOT NULL AND app <> ''
               AND cat IS NOT NULL AND cat <> ''
             GROUP BY app, cat
             ORDER BY app COLLATE NOCASE, n DESC, cat COLLATE NOCASE;
            """;

        // 应用名按不区分大小写归并：同一条规则集里 ".NET" 和 ".net" 是同一个主体
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var app = reader.GetString(0);
            if (!map.ContainsKey(app))
                map[app] = reader.GetString(1);
        }

        return map;
    }

    /// <summary>
    /// 把一个应用名下所有规则的分类统一改成 <paramref name="cat"/>，返回被改动的行数。
    ///
    /// 分类是跟着**主体**走的，不是跟着某一条路径走：同一个应用在哪个卷、哪条路径上都该是
    /// 同一个分类。规则页改了一条的分类，其余同主体的规则得一起改，
    /// 否则面板上同一个应用会出现在两个类别里。
    /// </summary>
    public int SyncAppCategoryInTransaction(SqliteTransaction? transaction, string app, string cat)
    {
        // 主体名按入库口径规范化后再比 —— 否则手输「Xbox配件」写进库是「XBOX 配件」，
        // 这里拿原文去 UPDATE 会一条都匹配不上，同名主体在别的规则行上的分类就不同步。
        app = AppNames.Normalize(app);
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE appmap_rules
               SET cat = $c, updated_at = $t
             WHERE app = $a COLLATE NOCASE
               AND form = 'app'
               AND (cat IS NULL OR cat <> $c);
            """;
        command.Parameters.AddWithValue("$c", cat);
        command.Parameters.AddWithValue("$a", app);
        command.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("o"));
        return command.ExecuteNonQuery();
    }

    /// <summary>类别表为空时写入（幂等）。18 个大类是跨卷共享的，只写一次。</summary>
    public void EnsureAppMapCategories(IReadOnlyList<string> categories)
    {
        using (var check = _connection.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM appmap_categories";
            if (Convert.ToInt32(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0)
                return;
        }

        using var transaction = _connection.BeginTransaction();
        for (var i = 0; i < categories.Count; i++)
        {
            using var insert = _connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO appmap_categories (idx, name) VALUES ($i, $n)";
            insert.Parameters.AddWithValue("$i", i);
            insert.Parameters.AddWithValue("$n", categories[i]);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>写一条规则。<c>form</c> = app | wide | nonapp；同一 (volume, key, is_pattern) 覆盖。</summary>
    public void UpsertAppMapRule(
        string volume, string key, bool isPattern, string form,
        string? app, string? cat, string? note, string source = "manual")
        => UpsertAppMapRuleInTransaction(null, volume, key, isPattern, form, app, cat, note, source);

    /// <summary>主体名入库前的唯一出口：空值原样，非空统一显示规范化。</summary>
    private static string? NormalizeStoredApp(string? app)
        => string.IsNullOrEmpty(app) ? app : Panz.Core.Rules.AppNames.Normalize(app);

    /// <summary>
    /// 带事务的版本：批量导入时整批一个事务，别每条提交一次。
    ///
    /// <paramref name="source"/>：'manual'（人写的 / 改过的）或 'auto'（首扫自动归类）。
    /// **覆盖同一条规则时 source 跟着更新** —— 用户编辑一条自动规则，它就变回 manual。
    /// 反过来自动归类不会盖掉人工规则：进了 pending 的路径本来就没有规则。
    /// </summary>
    public void UpsertAppMapRuleInTransaction(
        SqliteTransaction? transaction,
        string volume, string key, bool isPattern, string form,
        string? app, string? cat, string? note, string source = "manual")
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT INTO appmap_rules (volume, key, is_pattern, seq, form, app, cat, note, source, updated_at) " +
            "VALUES ($v, $k, $p, " +
            "  (SELECT COALESCE(MAX(seq), 0) + 1 FROM appmap_rules WHERE volume = $v), " +
            "  $f, $a, $c, $n, $s, $t) " +
            "ON CONFLICT(volume, key, is_pattern) DO UPDATE SET " +
            "  form = excluded.form, app = excluded.app, cat = excluded.cat, " +
            "  note = excluded.note, source = excluded.source, updated_at = excluded.updated_at";
        command.Parameters.AddWithValue("$v", volume);
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$p", isPattern ? 1 : 0);
        command.Parameters.AddWithValue("$f", form);
        command.Parameters.AddWithValue("$a", (object?)NormalizeStoredApp(app) ?? DBNull.Value);
        command.Parameters.AddWithValue("$c", (object?)cat ?? DBNull.Value);
        command.Parameters.AddWithValue("$n", (object?)note ?? DBNull.Value);
        command.Parameters.AddWithValue("$s", source);
        command.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("o"));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 自动归档一轮的落盘：N 条规则 + N 条待复核删除，**同一个事务**。
    ///
    /// 分开做会留下「规则写进去了、待复核还挂着」的中间态 —— 用户刷新一下看到同一条
    /// 既在规则里又在待办里，两边都是错的。
    ///
    /// 规则写 <c>source='auto'</c>，用户之后在规则页改它就变回 <c>manual</c>（见
    /// <see cref="UpsertAppMapRuleInTransaction"/>）。
    /// </summary>
    public void ApplyAutoClassifiedRules(string volume, IReadOnlyList<AutoClassify.RuleWrite> writes)
    {
        if (writes.Count == 0) return;

        using var transaction = _connection.BeginTransaction();
        foreach (var w in writes)
        {
            UpsertAppMapRuleInTransaction(
                transaction, volume, w.Key, w.IsPattern, w.Form, w.App, w.Cat, w.Note, source: "auto");
            DeletePendingByPathInTransaction(transaction, w.PendingPath);
        }
        transaction.Commit();
    }

    /// <summary>
    /// 按路径删一条待复核项。确认 / 丢弃之后这条路径就不该再出现在列表里。
    ///
    /// **必须和写规则在同一个事务里** —— 分开做的话，中途崩掉就会出现
    /// 「规则写进去了、待复核还挂着」或者相反，用户看两次都是错的。
    ///
    /// 用主键直接比（<see cref="NormalizePendingKey"/> 归一化），不再靠
    /// NOCASE + rtrim 两个技巧去猜：那两个坑（原始大小写、扫描根带尾反斜杠）
    /// 现在在写入时就统一掉了。
    /// </summary>
    public int DeletePendingByPathInTransaction(SqliteTransaction? transaction, string path)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM pending_items WHERE path = $p";
        command.Parameters.AddWithValue("$p", NormalizePendingKey(path));
        return command.ExecuteNonQuery();
    }

    /// <summary>
    /// 批量写回待复核结论（<c>pending_items</c> 自己的 <c>form/app/cat/note</c> 四列）——
    /// <c>panzcli pending apply</c> 默认模式的落点（不写规则表、不动归属、保留待复核行）。
    ///
    /// <para>
    /// 清掉旧候选的四个判据列（<c>confidence</c> / <c>cand_pattern</c> / <c>cat_inferred</c> /
    /// <c>name_review</c>）：不清的话旧置信度还在，<c>AutoClassify</c> 下次自动归档会按旧分数
    /// 把这条重新当候选落成规则 —— 人填的结论会绕道变成规则。
    /// </para>
    /// <para>
    /// 一个事务，按归一化主键（<see cref="NormalizePendingKey"/>）<c>WHERE path</c> 点更新；
    /// 任一路径 0 行（已不在待复核里）→ 回滚整批并返回 <c>-1</c>，调用方按 <c>NOT_PENDING</c> 报。
    /// </para>
    /// </summary>
    /// <returns>更新行数；有任一路径不在 <c>pending_items</c> 时整批回滚并返回 -1。</returns>
    public int UpdatePendingConclusions(
        IReadOnlyList<(string Path, string Form, string? App, string? Cat, string? Note)> rows)
    {
        if (rows.Count == 0)
            return 0;

        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE pending_items
               SET form = $f, app = $a, cat = $c, note = $n,
                   confidence = 0, cand_pattern = '', cat_inferred = 0, name_review = 0
             WHERE path = $p;
            """;
        var pKey = command.Parameters.Add("$p", SqliteType.Text);
        var pForm = command.Parameters.Add("$f", SqliteType.Text);
        var pApp = command.Parameters.Add("$a", SqliteType.Text);
        var pCat = command.Parameters.Add("$c", SqliteType.Text);
        var pNote = command.Parameters.Add("$n", SqliteType.Text);

        var updated = 0;
        foreach (var row in rows)
        {
            pKey.Value = NormalizePendingKey(row.Path);
            pForm.Value = row.Form;
            pApp.Value = (object?)NormalizeStoredApp(row.App) ?? DBNull.Value;
            pCat.Value = (object?)row.Cat ?? DBNull.Value;
            pNote.Value = (object?)row.Note ?? DBNull.Value;
            var n = command.ExecuteNonQuery();
            if (n != 1)
            {
                transaction.Rollback();
                return -1;
            }
            updated += n;
        }

        transaction.Commit();
        return updated;
    }

    /// <summary>
    /// 删一条规则。返回受影响行数（0 = 本来就没有）。
    /// 规则页的「删除」用它；pending 那一侧不动 —— 删规则不代表那条路径重新待复核，
    /// 下次扫描会自己按新规则重算归属。
    /// </summary>
    public int DeleteAppMapRule(string volume, string key, bool isPattern)
        => DeleteAppMapRuleInTransaction(null, volume, key, isPattern);

    /// <summary>带事务的版本：规则页一次提交可能删几条又写几条，必须同一个事务。</summary>
    public int DeleteAppMapRuleInTransaction(
        SqliteTransaction? transaction, string volume, string key, bool isPattern)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "DELETE FROM appmap_rules WHERE volume = $v AND key = $k AND is_pattern = $p";
        command.Parameters.AddWithValue("$v", volume);
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$p", isPattern ? 1 : 0);
        return command.ExecuteNonQuery();
    }

    /// <summary>有多少条规则用了这个类别（跨全部卷）。删/改类别前先查，别造出悬空引用。</summary>
    public int CountRulesUsingCategory(string category)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM appmap_rules WHERE cat = $c";
        command.Parameters.AddWithValue("$c", category);
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 类别表加一条，下标取当前最大值 +1（不重排 —— 重排会让历史快照里的
    /// <c>sub_cat_idx</c> 全部错位）。重名返回 false。
    /// </summary>
    public bool AddAppMapCategory(string name) => AddAppMapCategoryInTransaction(null, name);

    /// <summary>带事务的版本：批量提交里「先加分类、后加规则」要同一个事务。</summary>
    public bool AddAppMapCategoryInTransaction(SqliteTransaction? transaction, string name)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            // INSERT OR IGNORE 而不是 ON CONFLICT DO NOTHING：后者在 SQLite 里
            // 只对 VALUES 形态有效，写成 INSERT..SELECT 会报 near "DO": syntax error
            "INSERT OR IGNORE INTO appmap_categories (idx, name) " +
            "SELECT COALESCE(MAX(idx), 0) + 1, $n FROM appmap_categories";
        command.Parameters.AddWithValue("$n", name);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// 类别改名。<c>appmap_rules.cat</c> 存的是名字（不是下标），所以规则也要跟着改，
    /// 否则那批规则会指向一个不存在的类别。同一个事务里做完。
    /// 返回改到多少条规则。
    /// </summary>
    public int RenameAppMapCategory(string from, string to)
        => RenameAppMapCategoryInTransaction(null, from, to);

    /// <summary>
    /// 带事务的版本。<paramref name="transaction"/> 为 null 时自己开一个并提交；
    /// 传进来的事务不在这里提交 —— 由调用方决定整批提交还是回滚。
    /// </summary>
    public int RenameAppMapCategoryInTransaction(SqliteTransaction? transaction, string from, string to)
    {
        var own = transaction is null;
        var tx = transaction ?? _connection.BeginTransaction();
        try
        {
            using (var update = _connection.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = "UPDATE appmap_categories SET name = $to WHERE name = $from";
                update.Parameters.AddWithValue("$to", to);
                update.Parameters.AddWithValue("$from", from);
                if (update.ExecuteNonQuery() == 0)
                {
                    if (own) tx.Rollback();     // 没有这个类别
                    return 0;
                }
            }

            using var rules = _connection.CreateCommand();
            rules.Transaction = tx;
            rules.CommandText = "UPDATE appmap_rules SET cat = $to WHERE cat = $from";
            rules.Parameters.AddWithValue("$to", to);
            rules.Parameters.AddWithValue("$from", from);
            var affected = rules.ExecuteNonQuery();
            if (own) tx.Commit();
            return affected;
        }
        finally
        {
            if (own) tx.Dispose();
        }
    }

    /// <summary>
    /// 删类别。**调用方必须先查 <see cref="CountRulesUsingCategory"/>** ——
    /// 这里不级联删规则，规则指向不存在的类别会在下次 build 里静默退化成「非应用目录」。
    /// </summary>
    public int DeleteAppMapCategory(string name) => DeleteAppMapCategoryInTransaction(null, name);

    /// <summary>带事务的版本。级联行为跟无事务版一样：不删规则，悬空引用由调用方在提交前查。</summary>
    public int DeleteAppMapCategoryInTransaction(SqliteTransaction? transaction, string name)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM appmap_categories WHERE name = $n";
        command.Parameters.AddWithValue("$n", name);
        return command.ExecuteNonQuery();
    }

    /// <summary>
    /// 还有哪些规则指向了不存在的分类（提交前查，查出来就别提交）。
    /// 规则页删分类时，「这条规则也在同一批里被删掉了」是合法的 —— 所以必须在
    /// **所有改动都执行完之后**再查，不能在删分类那一刻判。
    /// </summary>
    public IReadOnlyList<(string Cat, int Count)> DanglingCategoryRefs(SqliteTransaction? transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT cat, COUNT(*) FROM appmap_rules " +
            "WHERE cat IS NOT NULL AND cat <> '' " +
            "  AND NOT EXISTS (SELECT 1 FROM appmap_categories c WHERE c.name = appmap_rules.cat) " +
            "GROUP BY cat ORDER BY 2 DESC";

        var list = new List<(string, int)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetString(0), reader.GetInt32(1)));
        return list;
    }

    // ---------------- 原地重算归属（改完规则不用重扫） ----------------
    //
    // 目录树、alloc、link、file_count 跟规则无关，早就落在 dir_metrics 里了；
    // 规则一改，过期的只有「哪个目录归哪个应用」。所以重算 = 拿回目录行 → 重跑 Labeler
    // → 整份替换 dir_attribution。**不新建快照，dirs / dir_metrics 一行不动。**

    /// <summary>某快照的 root / mode / engine。重算时照抄，不用再问一遍。</summary>
    public (string Root, string Mode, string Engine)? SnapshotHeader(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT root, mode, engine FROM snapshots WHERE id = $id";
        command.Parameters.AddWithValue("$id", snapshotId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return (reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    /// <summary>同 root 下、比它早的那份 done 快照。重算时当 previous 用（gone 逻辑要它）。</summary>
    public long? FindPreviousDoneSnapshot(string root, long excludeId)    {
        using var command = _connection.CreateCommand();
        command.CommandText =
            "SELECT id FROM snapshots WHERE root = $root AND status = 'done' AND id < $id " +
            "ORDER BY id DESC LIMIT 1";
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$id", excludeId);
        var value = command.ExecuteScalar();
        return value is null or DBNull
            ? null
            : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 整份替换某快照的归属行：先删后插，一个事务。
    /// 中途失败要回滚 —— 半份归属比没有归属更糟（会把应用占用算错一半）。
    /// </summary>
    public int ReplaceAttribution(
        long snapshotId,
        IReadOnlyList<(long DirId, string? App, string Category, string Form)> rows)
    {
        var (overlay, _) = WriteAttribution(snapshotId, rows);
        return overlay;
    }

    /// <summary>
    /// 写一份快照的归属：能共享上一份的 base 就只写差异（overlay），否则新建一份 base。
    ///
    /// 归属是**规则的函数**，同一套规则下两次扫描约 96% 的行一字不差，
    /// 所以每份快照各存 8 万行等于把同一份结论抄 N 遍。
    /// base 记在 <c>attr_set</c> + <c>dir_attr_base</c>，overlay 记在 <c>dir_attr</c>。
    ///
    /// 复用条件：上一份同 root 的 done 快照有 base，且它的 <c>rules_rev</c> 与当前规则表一致。
    /// 不一致（改过规则 / 换过分类）就新建一份 base —— 那是真的换了答案，不能拿旧的凑。
    ///
    /// 返回 (overlay 行数, 是否新建了 base)。
    /// </summary>
    public (int Overlay, bool NewBase) WriteAttribution(
        long snapshotId,
        IReadOnlyList<(long DirId, string? App, string Category, string Form)> rows)
    {
        var rev = RulesRevision();

        long? prevSet = null;
        var prevRev = string.Empty;
        using (var probe = _connection.CreateCommand())
        {
            probe.CommandText = """
                SELECT s2.attr_set_id, COALESCE(a.rules_rev, '')
                  FROM snapshots s1
                  JOIN snapshots s2 ON s2.root = s1.root AND s2.status = 'done' AND s2.id < s1.id
                  LEFT JOIN attr_set a ON a.id = s2.attr_set_id
                 WHERE s1.id = $id AND s2.attr_set_id IS NOT NULL
                 ORDER BY s2.id DESC LIMIT 1;
                """;
            probe.Parameters.AddWithValue("$id", snapshotId);
            using var reader = probe.ExecuteReader();
            if (reader.Read())
            {
                prevSet = reader.GetInt64(0);
                prevRev = reader.GetString(1);
            }
        }

        var reuse = prevSet is not null && prevRev == rev;
        var baseMap = reuse ? LoadBaseMap(prevSet!.Value) : null;

        // base 覆盖不到九成就别复用（2026-11-24）。base 的行集属于**建它那一份**快照：
        // 实测 C 盘某份只有 8,986 行的老快照当了 base，之后 83,879 行的快照有 7.8 万行
        // 在 base 里查不到 —— 全部落成 overlay 插入，每份快照白写 7.8 万行，库涨到 380 MB。
        // 覆盖不够时整份重建 base：一次 8 万行的 base 写，换后面每份只写差异。
        if (baseMap is not null)
        {
            var covered = 0;
            foreach (var r in rows)
                if (baseMap.ContainsKey(r.DirId)) covered++;

            if (covered < rows.Count * 0.9)
            {
                baseMap = null;
                reuse = false;
            }
        }

        long setId;
        if (reuse)
        {
            setId = prevSet!.Value;
        }
        else
        {
            using var make = _connection.CreateCommand();
            make.CommandText = "INSERT INTO attr_set (rules_rev, created_at) VALUES ($rev, $at); SELECT last_insert_rowid();";
            make.Parameters.AddWithValue("$rev", rev);
            make.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("o"));
            setId = (long)make.ExecuteScalar()!;
        }

        var overlay = 0;
        using var batch = BeginBatch();

        using (var del = _connection.CreateCommand())
        {
            del.Transaction = _batchTx;
            del.CommandText = "DELETE FROM dir_attr WHERE snapshot_id = $snap";
            del.Parameters.AddWithValue("$snap", snapshotId);
            del.ExecuteNonQuery();
        }

        // 行先攒起来再一次性插：以前 overlay 是「每行 new 一个 SqliteCommand」，
        // 一份快照 7.8 万行就是 7.8 万个命令对象（2026-11-24 实测占单份重建 743 ms 里的绝大部分）。
        var baseRows = new List<(long DirId, int? App, int Cat, int Form, int Conf)>(reuse ? 0 : rows.Count);
        List<(long DirId, int? App, int Cat, int Form, int Conf)>? overlayRows =
            baseMap is null ? null : new List<(long, int?, int, int, int)>();

        foreach (var r in rows)
        {
            var app = r.App is null ? (int?)null : AttrRef(AttrKind.App, r.App);
            var cat = AttrRef(AttrKind.Category, r.Category);
            var form = AttrRef(AttrKind.Form, r.Form);
            var conf = AttrRef(AttrKind.Confidence, "rule");

            if (baseMap is not null
                && baseMap.TryGetValue(r.DirId, out var b)
                && b.App == app && b.Cat == cat && b.Form == form && b.Conf == conf)
                continue;   // 跟 base 一模一样，一个字都不用写

            if (overlayRows is null)
                baseRows.Add((r.DirId, app, cat, form, conf));
            else
                overlayRows.Add((r.DirId, app, cat, form, conf));
        }

        if (overlayRows is null)
        {
            InsertBaseRows(setId, baseRows);
        }
        else
        {
            InsertOverlayRows(snapshotId, overlayRows);
            overlay = overlayRows.Count;
        }

        using (var mark = _connection.CreateCommand())
        {
            mark.Transaction = _batchTx;
            mark.CommandText = "UPDATE snapshots SET attr_set_id = $set WHERE id = $id";
            mark.Parameters.AddWithValue("$set", setId);
            mark.Parameters.AddWithValue("$id", snapshotId);
            mark.ExecuteNonQuery();
        }

        batch.Complete();

        if (baseMap is null)
        {
            _baseCache.Remove(setId);   // 刚建的那份不用缓存，下次读的时候自然加载

            // 换 base 之后，原来那份可能已经没人引用（重建把某份快照指到了新 set）。
            // 不清的话改几次规则就攒几份 8 万行的孤儿 base，比不共享还占地方。
            foreach (var sql in new[]
                     {
                         "DELETE FROM dir_attr_base WHERE set_id NOT IN (SELECT attr_set_id FROM snapshots WHERE attr_set_id IS NOT NULL)",
                         "DELETE FROM attr_set WHERE id NOT IN (SELECT attr_set_id FROM snapshots WHERE attr_set_id IS NOT NULL)",
                     })
            {
                using var cleanup = _connection.CreateCommand();
                cleanup.CommandText = sql;
                cleanup.ExecuteNonQuery();
            }

            _baseCache.Clear();
        }

        return (overlay, baseMap is null);
    }

    private void InsertOverlayRows(long snapshotId, List<(long DirId, int? App, int Cat, int Form, int Conf)> rows)
    {
        if (rows.Count == 0)
            return;

        using var ins = _connection.CreateCommand();
        ins.Transaction = _batchTx;
        ins.CommandText = """
            INSERT INTO dir_attr (snapshot_id, dir_id, app_ref, cat_ref, form_ref, conf_ref)
            VALUES ($snap, $dir, $app, $cat, $form, $conf);
            """;
        ins.Parameters.AddWithValue("$snap", snapshotId);
        var pDir = ins.Parameters.Add("$dir", SqliteType.Integer);
        var pApp = ins.Parameters.Add("$app", SqliteType.Integer);
        var pCat = ins.Parameters.Add("$cat", SqliteType.Integer);
        var pForm = ins.Parameters.Add("$form", SqliteType.Integer);
        var pConf = ins.Parameters.Add("$conf", SqliteType.Integer);

        foreach (var r in rows)
        {
            pDir.Value = r.DirId;
            pApp.Value = (object?)r.App ?? DBNull.Value;
            pCat.Value = r.Cat;
            pForm.Value = r.Form;
            pConf.Value = r.Conf;
            ins.ExecuteNonQuery();
        }
    }

    private void InsertBaseRows(long setId, List<(long DirId, int? App, int Cat, int Form, int Conf)> rows)
    {
        if (rows.Count == 0)
            return;

        using var ins = _connection.CreateCommand();
        ins.Transaction = _batchTx;
        ins.CommandText = """
            INSERT INTO dir_attr_base (set_id, dir_id, app_ref, cat_ref, form_ref, conf_ref)
            VALUES ($set, $dir, $app, $cat, $form, $conf);
            """;
        ins.Parameters.AddWithValue("$set", setId);
        var pDir = ins.Parameters.Add("$dir", SqliteType.Integer);
        var pApp = ins.Parameters.Add("$app", SqliteType.Integer);
        var pCat = ins.Parameters.Add("$cat", SqliteType.Integer);
        var pForm = ins.Parameters.Add("$form", SqliteType.Integer);
        var pConf = ins.Parameters.Add("$conf", SqliteType.Integer);

        foreach (var r in rows)
        {
            pDir.Value = r.DirId;
            pApp.Value = (object?)r.App ?? DBNull.Value;
            pCat.Value = r.Cat;
            pForm.Value = r.Form;
            pConf.Value = r.Conf;
            ins.ExecuteNonQuery();
        }
    }

    /// <summary>规则表指纹：条数 + 最大 updated_at + 分类数。规则一变它必变。</summary>
    public string RulesRevision()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM appmap_rules),
                   COALESCE((SELECT MAX(updated_at) FROM appmap_rules), ''),
                   (SELECT COUNT(*) FROM appmap_categories);
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        return $"{reader.GetInt64(0)}|{reader.GetString(1)}|{reader.GetInt64(2)}";
    }

    /// <summary>
    /// 磁盘缓存的键用这一份，比 <see cref="RulesRevision"/> 更严。
    ///
    /// <see cref="RulesRevision"/> = 条数 + max(updated_at) + 分类数，判「规则表变没变」够用，
    /// 但当键有个缺口：**同一秒里改两条、条数不变**，指纹就不动，缓存会留下过期 JSON。
    /// 这里再叠一层内容长度和（key / form / app / cat 四段都算）+ 最大 seq（pattern 规则
    /// 是「第一个命中生效」，顺序变了结果就变），撞上要求「同一秒 + 同条数 + 同长度和」，
    /// 实际不会发生。
    ///
    /// 只给缓存用，别拿它替 <see cref="RulesRevision"/> —— 后者还写进
    /// <c>attr_set.rules_rev</c>，改口径会让历史 base 全部重建。
    /// </summary>
    public string CacheRevision()
    {
        // 先单独取一遍 RulesRevision：一个是它已经在别处验过，另一个是
        // 同一个连接上开着 reader 时不能再发一条（ADO 会抛「已有打开的 DataReader」）。
        var baseRev = RulesRevision();

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE((SELECT SUM(LENGTH(key) + LENGTH(form)
                                        + LENGTH(COALESCE(app, '')) + LENGTH(COALESCE(cat, '')))
                               FROM appmap_rules), 0),
                   COALESCE((SELECT MAX(seq) FROM appmap_rules), 0),
                   (SELECT COUNT(*) FROM appmap_categories),
                   COALESCE((SELECT SUM(LENGTH(name)) FROM appmap_categories), 0);
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        return $"{baseRev}|{reader.GetInt64(0)}|{reader.GetInt64(1)}|{reader.GetInt64(2)}|{reader.GetInt64(3)}";
    }

    /// <summary>
    /// 一个卷的快照表指纹：份数 + 最大 id + 最大完成时间。
    ///
    /// 首屏那份 JSON 里带着**快照下拉和趋势线**，它们只看这张表。缓存键带上它，
    /// 「扫完一份新的」「剪掉一份旧的」「一份 running 变 done」都会让首屏那份失效。
    /// **不按 status 过滤** —— 状态变了列表也该跟着变。
    /// </summary>
    public string SnapshotShellKey(string root)
    {
        using var command = _connection.CreateCommand();
        // 备注（note）也进 schema 指纹：首屏缓存里的 snaps 带着每份快照的 note，
        // 改完备注如果不换键，重启 / 切卷回来还会命中旧 boot 缓存（备注显示成改之前的值）。
        // 用「按 id 排好序的 GROUP_CONCAT」而不是长度和：同长度换字也必须让键变。
        command.CommandText = """
            SELECT COUNT(*), COALESCE(MAX(id), 0), COALESCE(MAX(finished_at), ''),
                   (SELECT COALESCE(GROUP_CONCAT(note, ''), '')
                      FROM (SELECT note FROM snapshots WHERE root = $root2 ORDER BY id))
              FROM snapshots WHERE root = $root;
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$root2", root);
        using var reader = command.ExecuteReader();
        reader.Read();
        return $"{reader.GetInt64(0)}|{reader.GetInt64(1)}|{reader.GetString(2)}|{reader.GetString(3)}";
    }

    private readonly Dictionary<long, Dictionary<long, (int? App, int Cat, int Form, int Conf)>> _baseCache = new();

    /// <summary>读一份 base（缓存住：base 一旦建好就不再变）。</summary>
    private Dictionary<long, (int? App, int Cat, int Form, int Conf)> LoadBaseMap(long setId)
    {
        if (_baseCache.TryGetValue(setId, out var cached))
            return cached;

        var map = new Dictionary<long, (int?, int, int, int)>();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "SELECT dir_id, app_ref, cat_ref, form_ref, conf_ref FROM dir_attr_base WHERE set_id = $s";
            command.Parameters.AddWithValue("$s", setId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                map[reader.GetInt64(0)] = (
                    reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
        }

        // 只留最近两份，别让缓存随规则版本一直涨
        if (_baseCache.Count >= 2)
            _baseCache.Clear();
        _baseCache[setId] = map;
        return map;
    }

    /// <summary>
    /// 归属表指纹：<c>path|app|cat|form</c> 逐行哈希。
    /// 拿「同样的规则重算一遍」前后的指纹比对，就能证明重算和 build 是同一套结果。
    /// </summary>
    public string AttributionFingerprint(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.path, COALESCE(a.app_id, ''), a.category_id, a.form
              FROM dir_attribution a
              JOIN dirs d ON d.id = a.dir_id
             WHERE a.snapshot_id = $snap
             ORDER BY d.path;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);

        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var line = $"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}|{reader.GetString(3)}\n";
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(line));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>第一个「没有应用归属」的精确目录路径。冒烟里拿它试重算。</summary>
    public string? FirstUnownedPath(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.path FROM dir_attribution a JOIN dirs d ON d.id = a.dir_id
             WHERE a.snapshot_id = $snap AND a.app_id IS NULL
             ORDER BY length(d.path) LIMIT 1;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : (string)value;
    }

    /// <summary>某目录在某快照里的归属应用名（null / 空 = 没有归属）。</summary>
    public string? AttributionAppOf(long snapshotId, string path)
    {
        using var command = _connection.CreateCommand();
        // 按 path_hash 命中 dirs（idx_dirs_hash），再用 path 精确校验 ——
        // 光写 d.path 是全表扫 27.9 万行（2026-11-24 实测量到这条 2.6 s 的同族查询）。
        command.CommandText = """
            SELECT a.app_id FROM dir_attribution a JOIN dirs d ON d.id = a.dir_id
             WHERE a.snapshot_id = $snap AND d.path_hash = $hash AND d.path = $path;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);
        command.Parameters.AddWithValue("$hash", PathHash(path));
        command.Parameters.AddWithValue("$path", path);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : (string)value;
    }

    /// <summary>某卷已有多少条规则。迁移导入前用它判断是否已经导过。</summary>
    public int CountAppMapRules(string volume)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM appmap_rules WHERE volume = $v";
        command.Parameters.AddWithValue("$v", volume);
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>规则表里出现过的卷（去重）。</summary>
    public IReadOnlyList<string> ListAppMapVolumes()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT volume FROM appmap_rules ORDER BY volume";

        var list = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0));

        return list;
    }

    /// <summary>某份快照里所有被枚举拒绝的目录路径（hidden 归因与「无权限目录」卡片用）。</summary>
    public int CountDenied(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(SUM(CASE WHEN denied <> 0 THEN 1 ELSE 0 END), 0) FROM dir_metrics WHERE snapshot_id = $snap";
        command.Parameters.AddWithValue("$snap", snapshotId);
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    /// <summary>最新一份快照的 (id, status)。App 拉提权 Helper 后靠它 watermark 轮询进度。</summary>
    public (long Id, string Status) ReadLatestSnapshot()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT id, status FROM snapshots ORDER BY id DESC LIMIT 1";
        using var reader = command.ExecuteReader();
        if (reader.Read())
            return (reader.GetInt64(0), reader.GetString(1));
        return (-1, string.Empty);
    }

    /// <summary>原 ndjson 行原文（导出用）。</summary>
    public string? GetRawLine(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT raw_json FROM snapshots WHERE id = $id";
        command.Parameters.AddWithValue("$id", snapshotId);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : (string)value;
    }

    /// <summary>
    /// 把 <c>dir_metrics</c> 与 <c>dirs.path</c> 联表导出，供 cmp_snapshots.js 做「独立重推导」对账。
    /// 每行：snapshot_id, path, alloc, link, self_alloc, file_count, cloud_count, delta, child_dirs, child_alloc, size, denied,
    ///       own_link, own_files, own_cloud, own_delta。
    /// </summary>
    public void DumpMetrics(TextWriter writer)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT m.snapshot_id, d.path, m.alloc, m.link, m.self_alloc, m.file_count, m.cloud_count,
                   m.delta, m.child_dirs, m.child_alloc, m.size, m.denied, m.own_link, m.own_files, m.own_cloud, m.own_delta
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             ORDER BY m.snapshot_id, d.path;
            """;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            writer.Write(reader.GetInt64(0));
            writer.Write('\t');
            writer.Write(reader.GetString(1));
            writer.Write('\t');
            writer.Write(reader.GetInt64(2));
            writer.Write('\t');
            writer.Write(reader.GetInt64(3));
            writer.Write('\t');
            writer.Write(reader.GetInt64(4));
            writer.Write('\t');
            writer.Write(reader.GetInt32(5));
            writer.Write('\t');
            writer.Write(reader.GetInt64(6));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(7) ? 0 : reader.GetInt64(7));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(8) ? 0 : reader.GetInt32(8));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(9) ? 0 : reader.GetInt64(9));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(10) ? 0 : reader.GetInt64(10));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(11) ? 0 : reader.GetInt32(11));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(12) ? 0 : reader.GetInt64(12));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(13) ? 0 : reader.GetInt32(13));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(14) ? 0 : reader.GetInt64(14));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(15) ? null : reader.GetInt64(15));
            writer.Write('\n');
        }
    }

    /// <summary>
    /// 写待复核项：**按路径覆盖**（同一条目录只留一行）。
    ///
    /// 原来按 snapshot_id 存，等于每扫一次留一份待办历史，带来三个问题：
    /// 角标数虚高、只看最新快照会漏、裁剪历史快照时把没处理的待办一起删。
    /// 现在 path 就是主键（归一化：小写 + / → \ + 去尾反斜杠），path_raw 存原样给界面显示。
    /// derive 候选写回的继承四字段 Form/App/Cat/Note 可为 null。
    /// </summary>
    public void UpsertPending(IReadOnlyList<PendingRow> rows)
    {
        if (rows.Count == 0)
            return;

        using var transaction = _connection.BeginTransaction();
        UpsertPendingInTransaction(transaction, rows);
        transaction.Commit();
    }

    /// <summary>
    /// <see cref="UpsertPending"/> 的内核：**不开事务、不提交**，由调用方决定边界。
    /// <see cref="ReplacePendingForVolume"/> 要在同一个事务里先删后写，必须走这个重载。
    /// </summary>
    private void UpsertPendingInTransaction(SqliteTransaction transaction, IReadOnlyList<PendingRow> rows)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO pending_items
              (path, path_raw, alloc, raw_alloc, own_alloc, files, guess_cat, sub_cat, wide_parent, reason, form, app, cat, note,
               confidence, cand_pattern, cat_inferred, name_review, seen_at)
            VALUES ($key, $path, $alloc, $raw, $own, $files, $guess, $sub, $wide, $reason, $form, $app, $cat, $note,
                    $conf, $pat, $inferred, $review, $seen)
            ON CONFLICT(path) DO UPDATE SET
                path_raw = excluded.path_raw,
                alloc = excluded.alloc,
                raw_alloc = excluded.raw_alloc,
                own_alloc = excluded.own_alloc,
                files = excluded.files,
                guess_cat = excluded.guess_cat,
                sub_cat = excluded.sub_cat,
                wide_parent = excluded.wide_parent,
                reason = excluded.reason,
                form = excluded.form,
                app = excluded.app,
                cat = excluded.cat,
                note = excluded.note,
                confidence = excluded.confidence,
                cand_pattern = excluded.cand_pattern,
                cat_inferred = excluded.cat_inferred,
                name_review = excluded.name_review,
                seen_at = excluded.seen_at;
            """;

        var key = command.Parameters.Add("$key", SqliteType.Text);
        var seen = command.Parameters.Add("$seen", SqliteType.Text);
        var path = command.Parameters.Add("$path", SqliteType.Text);
        var alloc = command.Parameters.Add("$alloc", SqliteType.Integer);
        var raw = command.Parameters.Add("$raw", SqliteType.Integer);
        var own = command.Parameters.Add("$own", SqliteType.Integer);
        var files = command.Parameters.Add("$files", SqliteType.Integer);
        var guess = command.Parameters.Add("$guess", SqliteType.Text);
        var sub = command.Parameters.Add("$sub", SqliteType.Text);
        var wide = command.Parameters.Add("$wide", SqliteType.Text);
        var reason = command.Parameters.Add("$reason", SqliteType.Text);
        var form = command.Parameters.Add("$form", SqliteType.Text);
        var app = command.Parameters.Add("$app", SqliteType.Text);
        var cat = command.Parameters.Add("$cat", SqliteType.Text);
        var note = command.Parameters.Add("$note", SqliteType.Text);
        var conf = command.Parameters.Add("$conf", SqliteType.Integer);
        var pat = command.Parameters.Add("$pat", SqliteType.Text);
        var inferred = command.Parameters.Add("$inferred", SqliteType.Integer);
        var review = command.Parameters.Add("$review", SqliteType.Integer);

        var seenAt = DateTimeOffset.UtcNow.ToString("o");
        foreach (var row in rows)
        {
            key.Value = NormalizePendingKey(row.Path);
            seen.Value = seenAt;
            path.Value = row.Path;
            alloc.Value = row.Alloc;
            raw.Value = row.RawAlloc;
            own.Value = row.OwnAlloc;
            files.Value = row.Files;
            guess.Value = row.GuessCat;
            sub.Value = row.SubCat;
            wide.Value = row.WideParent;
            reason.Value = row.Reason;
            form.Value = (object?)row.Form ?? DBNull.Value;
            app.Value = (object?)NormalizeStoredApp(row.App) ?? DBNull.Value;
            cat.Value = (object?)row.Cat ?? DBNull.Value;
            note.Value = (object?)row.Note ?? DBNull.Value;
            conf.Value = row.Confidence;
            pat.Value = row.CandPattern;
            inferred.Value = row.CatInferred ? 1 : 0;
            review.Value = row.NameReview ? 1 : 0;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 用「重建归属」算出来的清单**整份替换**某个卷的待复核条目。
    ///
    /// 为什么必须整份替换：pending 是**规则的产物** —— <c>PendingScan</c> 判的就是
    /// 「没有应用归属的子树，只报最上面那一层」。规则从 app 改成 wide，子树立刻该冒出条目；
    /// 从 wide 改回 app，那些子条目必须消失。只 upsert 不清旧行，前者一条都出不来
    /// （2026-11-02 用户报的：C:\Users 判 wide → 重建 → 子目录不在待复核里，得重扫才有）。
    ///
    /// ⚠️ 只动 <paramref name="volume"/> 这一卷。前缀用 <c>substr(path,1,2)</c> 比，不用 LIKE ——
    /// 路径里出现 <c>%</c> / <c>_</c> 时 LIKE 会当通配符。
    ///
    /// 传进来的 <paramref name="rows"/> 已经带好 derive 候选（<see cref="PendingBuilder"/> 产），
    /// 这里**不再从旧行继承任何东西** —— 跟扫描口径一致：命中就写候选、没命中就是空的。
    /// </summary>
    /// <returns>新增 / 移除 / 保留（路径本来就在清单里）三条计数，给回执用。</returns>
    public (int Added, int Removed, int Kept) ReplacePendingForVolume(
        string volume, IReadOnlyList<PendingRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var vol = volume.TrimEnd(':', '\\');
        if (vol.Length == 0 || vol.Length > 2)
            return (0, 0, 0);

        var prefix = char.ToLowerInvariant(vol[0]) + ":";

        var existing = new HashSet<string>(StringComparer.Ordinal);
        using (var read = _connection.CreateCommand())
        {
            read.CommandText = "SELECT path FROM pending_items WHERE substr(path, 1, 2) = $v";
            read.Parameters.AddWithValue("$v", prefix);

            using var reader = read.ExecuteReader();
            while (reader.Read())
                existing.Add(reader.GetString(0));
        }

        var clean = new List<PendingRow>(rows.Count);
        var next = new HashSet<string>(rows.Count, StringComparer.Ordinal);
        var added = 0;
        var kept = 0;

        foreach (var row in rows)
        {
            var key = NormalizePendingKey(row.Path);
            if (!next.Add(key))
                continue;   // 同路径只留一条（PendingScan 不会重复报，防御性去重）

            if (existing.Contains(key))
                kept++;
            else
                added++;

            clean.Add(row);
        }

        var removed = 0;
        using (var transaction = _connection.BeginTransaction())
        {
            // 逐条按主键删，不用 NOT IN：一卷最多几百条，事务里几十微秒，
            // 而 NOT IN 的占位符数量会随清单长度涨（老 SQLite 上限 999）。
            foreach (var key in existing)
            {
                if (next.Contains(key))
                    continue;

                using var del = _connection.CreateCommand();
                del.Transaction = transaction;
                del.CommandText = "DELETE FROM pending_items WHERE path = $p";
                del.Parameters.AddWithValue("$p", key);
                removed += del.ExecuteNonQuery();
            }

            UpsertPendingInTransaction(transaction, clean);
            transaction.Commit();
        }

        return (added, removed, kept);
    }

    /// <summary>
    /// 把 <c>dir_attribution</c> 联表 <c>dirs.path</c> 导出，验证归属写库。
    /// 每行：snapshot_id, path, app_id, category_id, form, confidence。
    /// </summary>
    public void DumpAttribution(TextWriter writer)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT a.snapshot_id, d.path, a.app_id, a.category_id, a.form, a.confidence
              FROM dir_attribution a
              JOIN dirs d ON d.id = a.dir_id
             ORDER BY a.snapshot_id, d.path;
            """;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            writer.Write(reader.GetInt64(0));
            writer.Write('\t');
            writer.Write(reader.GetString(1));
            writer.Write('\t');
            writer.Write(reader.IsDBNull(2) ? "" : reader.GetString(2));
            writer.Write('\t');
            writer.Write(reader.GetString(3));
            writer.Write('\t');
            writer.Write(reader.GetString(4));
            writer.Write('\t');
            writer.Write(reader.GetString(5));
            writer.Write('\n');
        }
    }

    /// <summary>
    /// 读一份快照的全部「目录视图行」（dir_metrics 联表 dirs + dir_attribution），供三视图聚合。
    /// 用 LEFT JOIN attribution：migrate 灌进来的历史快照没有归属，attribution 列为空。
    /// </summary>
    /// <summary>
    /// 只读「路径 → 去重占用」。给差异计算用（<see cref="DashboardExport"/> 的 delta / 新增已删）。
    ///
    /// 跟 <see cref="ReadSnapshotDirs"/> 的区别：那个是 18 列 + JOIN 归属视图，8.2 万行要 1 s；
    /// 而算差异只要 path 和 alloc。切快照时这一步纯属多余 I/O ——
    /// 实测占整个 build 的 40%（1087 / 2596 ms，2026-11-09）。
    /// </summary>
    /// <summary>
    /// 按路径批量取归属（应用 / 类别 / 形态）。给「已删目录」用 ——
    /// 那一段最多 200 条，没必要为它把基线整份 8.2 万行连归属一起读进来。
    /// </summary>
    public Dictionary<string, (string App, string Cat, string Form)> ReadAttributionByPaths(
        long snapshotId, IReadOnlyList<string> paths)
    {
        var result = new Dictionary<string, (string, string, string)>(paths.Count, StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0)
            return result;

        // 1) path → dir_id
        var idOf = new Dictionary<long, string>(paths.Count);
        using (var command = _connection.CreateCommand())
        {
            var names = new StringBuilder();
            for (var i = 0; i < paths.Count; i++)
            {
                if (i > 0) names.Append(',');
                names.Append("$p").Append(i);
                command.Parameters.AddWithValue("$p" + i, paths[i]);
            }

            command.CommandText = $"SELECT id, path FROM dirs WHERE path IN ({names})";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                idOf[reader.GetInt64(0)] = reader.GetString(1);
        }

        if (idOf.Count == 0)
            return result;

        // 2) 只查这几条目录的归属（base + 本快照覆盖），3) 再把引用翻成名字
        var (appNames, catNames, formNames) = ReadAttrDict();
        var refs = ReadAttrRefs(snapshotId, idOf.Keys.ToList());

        foreach (var pair in idOf)
        {
            refs.TryGetValue(pair.Key, out var attr);
            result[pair.Value] = (
                attr.App > 0 ? appNames.GetValueOrDefault(attr.App, string.Empty) : string.Empty,
                attr.Cat > 0 ? catNames.GetValueOrDefault(attr.Cat, string.Empty) : string.Empty,
                attr.Form > 0 ? formNames.GetValueOrDefault(attr.Form, string.Empty) : string.Empty);
        }

        return result;
    }

    public Dictionary<string, long> ReadSnapshotAllocMap(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.path, m.alloc
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             WHERE m.snapshot_id = $snap;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);

        var result = new Dictionary<string, long>(90000, StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result[reader.GetString(0)] = reader.GetInt64(1);

        return result;
    }

    /// <summary>
    /// 某份快照的全部路径（**原始大小写、不排序**）。给重建归属判「已删目录」用。
    ///
    /// 为什么不能直接复用 <see cref="ReadSnapshotPaths"/>：那个转小写 + 排序，是给指纹命中
    /// 做二分用的。而 <c>Labeler.CollectGoneApps</c> 拿这些路径跟 <c>map.ExactAppRules</c>
    /// 的键做**精确字符串**比较（PS 版逐字口径，改了会让历史清单多出应用），
    /// 递小写路径过去等于把那条判据从「几乎不命中」变成「按小写命中」，结果会变。
    /// 只要路径、不读指标列，比 <see cref="ReadSnapshotDirs"/> 省 ~480 ms（83k 行，2026-11-24 实测）。
    /// </summary>
    public string[] ReadSnapshotRawPaths(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.path
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             WHERE m.snapshot_id = $snap;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);

        var result = new List<string>(90000);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetString(0));

        return result.ToArray();
    }

    /// <summary>
    /// 重建专用：一次读回 <c>dir_id</c> + 归属判定要用的 <see cref="DirRec"/>，**不带归属引用**。
    ///
    /// <see cref="ReadSnapshotDirs"/> 会多查两样重建根本用不到的东西：
    /// 一是 <c>ReadAttrRefs</c>（84k 行的 base+overlay 归属引用），二是 8 个视图列。
    /// 重建只算归属、不读旧归属，这两样纯属白读 —— 实测 83k 行省 ~280 ms（2026-11-24）。
    ///
    /// 顺序按 <c>dir_id</c>：<c>dirs</c> 表里父一定是先建出来的（parent_id &lt; id），
    /// 满足 Labeler「父先于子」的要求；它自己还会按路径长度再稳定排一次。
    /// </summary>
    public List<(long DirId, DirRec Rec)> ReadSnapshotDirRecs(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT m.dir_id, d.path, m.alloc, m.link, m.size, m.file_count, m.cloud_count, m.denied
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             WHERE m.snapshot_id = $snap
             ORDER BY m.dir_id;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);

        var result = new List<(long, DirRec)>(90000);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var alloc = reader.GetInt64(2);
            var link = reader.GetInt64(3);
            result.Add((reader.GetInt64(0), new DirRec
            {
                Path = reader.GetString(1),
                // 库里存的是**去重后**的 alloc，复原成 Alloc 必须补上 link（见 Reclassify 类注释）
                Alloc = alloc + link,
                Link = link,
                Size = reader.GetInt64(4),
                FileCount = reader.GetInt32(5),
                CloudBytes = reader.IsDBNull(6) ? 0 : reader.GetInt64(6),
                Denied = reader.GetInt64(7) != 0,
            }));
        }

        return result;
    }

    /// <param name="orderById">
    /// 排序键。<c>false</c>（默认）= 按 path 字典序，<b>父先于子</b> —— 重建归属（Labeler）
    /// 依赖这个顺序，CLI 的 diff 输出也按路径顺眼。
    /// <c>true</c> = 按 dir_id，同样父先于子（dirs 表里不存在 parent_id &gt; id 的行：
    /// 父一定是先被 GetOrCreateDir 建出来的），但对 8 万行来说比按字符串排序省 ~95 ms
    /// （2026-11-10 实测 #29：321 ms → 226 ms，其中 dir_id 排序 295 ms）。
    /// 只给「不需要字典序」的调用方用（视图聚合只按父索引回填，顺序无所谓，只要父先于子）。
    /// </param>
    /// <summary>
    /// 一份快照里增长最大的目录（<c>dir_metrics.delta</c> &gt; 0，降序）—— 给 CLI <c>growth</c> 用。
    ///
    /// 在 SQL 里聚合、只返回 top N 行，不是把整份 <c>dir_metrics</c> 拉出来再排。
    /// <c>delta</c> 是同 root/mode 上一份的差（不变量 6）；没有可比基线时返回空。
    /// </summary>
    public IReadOnlyList<GrowthRow> ReadTopGrowth(long snapshotId, int limit)
    {
        if (limit <= 0) return [];

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT m.dir_id, d.path, m.delta, m.alloc, m.file_count
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             WHERE m.snapshot_id = $snap AND m.delta IS NOT NULL AND m.delta > 0
               AND d.parent_id IS NOT NULL
             ORDER BY m.delta DESC, d.path
             LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);
        command.Parameters.AddWithValue("$limit", limit);

        var result = new List<GrowthRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new GrowthRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt32(4)));
        }
        return result;
    }

    /// <summary>
    /// 任意两份快照之间的增长 top N（<c>growth --from/--to</c>）：按 <c>dir_id</c> 对齐两份的
    /// <c>dir_metrics.alloc</c>（库里存的是去重后值）；<c>to</c> 里有、<c>from</c> 里没有的目录按 0；
    /// <c>delta = to.alloc − from.alloc &gt; 0</c>；排除卷根（<c>dirs.parent_id IS NULL</c>）；
    /// delta 降序、路径升序；<c>alloc</c> 取 to、<c>files</c> 取 to 的 file_count。
    /// 只列正增长（已删除目录不算，只在 from 里的行没有 to 行）。
    /// SQL 里聚合排序只取 top N，不拉全表到内存。
    /// </summary>
    public IReadOnlyList<GrowthRow> ReadGrowthBetween(long fromId, long toId, int limit)
    {
        if (limit <= 0) return [];

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT t.dir_id, d.path,
                   t.alloc - COALESCE(f.alloc, 0) AS delta,
                   t.alloc, t.file_count,
                   COALESCE(f.alloc, 0) AS alloc_from
              FROM dir_metrics t
              JOIN dirs d ON d.id = t.dir_id
              LEFT JOIN dir_metrics f ON f.snapshot_id = $from AND f.dir_id = t.dir_id
             WHERE t.snapshot_id = $to
               AND d.parent_id IS NOT NULL
               AND t.alloc - COALESCE(f.alloc, 0) > 0
             ORDER BY delta DESC, d.path
             LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$from", fromId);
        command.Parameters.AddWithValue("$to", toId);
        command.Parameters.AddWithValue("$limit", limit);

        var result = new List<GrowthRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new GrowthRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt32(4),
                reader.GetInt64(5)));
        }
        return result;
    }

    public IReadOnlyList<SnapshotDirRow> ReadSnapshotDirs(long snapshotId, bool orderById = false)
    {
        var (appNames, catNames, formNames) = ReadAttrDict();
        var attrRefs = ReadAttrRefs(snapshotId);

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT m.dir_id, d.parent_id, d.path,
                   m.alloc, m.link, m.self_alloc, m.file_count, m.cloud_count, m.delta,
                   m.own_link, m.own_files, m.own_cloud, m.own_delta,
                   m.size, m.denied, m.self_denied
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             WHERE m.snapshot_id = $snap
            """
            + (orderById ? " ORDER BY m.dir_id;" : " ORDER BY d.path;");
        command.Parameters.AddWithValue("$snap", snapshotId);

        var result = new List<SnapshotDirRow>(90000);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var dirId = reader.GetInt64(0);
            // 没有归属行 → 三项都是 0 → 空串 / null
            attrRefs.TryGetValue(dirId, out var attr);

            result.Add(new SnapshotDirRow(
                dirId,
                reader.IsDBNull(1) ? null : reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt32(6),
                reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.IsDBNull(9) ? 0 : reader.GetInt64(9),
                reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                reader.IsDBNull(11) ? 0 : reader.GetInt64(11),
                reader.IsDBNull(12) ? null : reader.GetInt64(12),
                attr.App > 0 ? appNames.GetValueOrDefault(attr.App) : null,
                attr.Cat > 0 ? catNames.GetValueOrDefault(attr.Cat, string.Empty) : string.Empty,
                attr.Form > 0 ? formNames.GetValueOrDefault(attr.Form, string.Empty) : string.Empty,
                reader.IsDBNull(13) ? 0 : reader.GetInt64(13),
                !reader.IsDBNull(14) && reader.GetInt64(14) != 0,
                !reader.IsDBNull(15) && reader.GetInt64(15) != 0));
        }

        return result;
    }


    /// <summary>
    /// 按快照 + 路径取单个目录节点（panzcli <c>tree</c> 用；口径同 <see cref="ViewBuilder"/> 的 <see cref="DirNode"/>：
    /// 去重 alloc / 自身 / delta / 归属 / 形态 / denied / selfDenied）。路径大小写不敏感；
    /// 卷根写 <c>C:\</c> 或 <c>C:</c> 都行。目录不在该快照里返回 null。
    ///
    /// 定位走 <c>dirs.path_hash</c>（大小写不敏感哈希，索引命中）+ <c>COLLATE NOCASE</c> 校验 ——
    /// 不用 <c>d.path = $p</c> 全表扫 dirs（实测几十万行 2.6 s）。
    /// </summary>
    public DirNode? ReadTreeDir(long snapshotId, string path)
    {
        var p = TreeLookupPath(path);
        if (p.Length == 0) return null;

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.id, d.parent_id, COALESCE(p.path, ''), d.path,
                   m.alloc, m.link, m.self_alloc, m.file_count, m.cloud_count, m.delta,
                   m.own_link, m.own_files, m.own_cloud, m.own_delta,
                   m.size, m.denied, m.self_denied,
                   (SELECT COUNT(*) FROM dirs c
                      JOIN dir_metrics cm ON cm.dir_id = c.id AND cm.snapshot_id = $snap
                     WHERE c.parent_id = d.id)
              FROM dirs d
              JOIN dir_metrics m ON m.dir_id = d.id AND m.snapshot_id = $snap
              LEFT JOIN dirs p ON p.id = d.parent_id
             WHERE d.path_hash = $h AND d.path COLLATE NOCASE = $p
             LIMIT 1;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);
        command.Parameters.AddWithValue("$h", PathHash(p));
        command.Parameters.AddWithValue("$p", p);
        var rows = ReadDirNodeRows(snapshotId, command);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <summary>
    /// 某个目录在该快照里的直接子目录（一层，不递归）：<c>alloc</c> 倒序、同 alloc 按 <c>path</c> 升序；
    /// 返回（全部直接子目录数, 前 <paramref name="limit"/> 条）。<paramref name="limit"/> &lt;= 0 只算总数。
    /// 行形状同 <see cref="ReadSnapshotDirs"/> 的 <see cref="DirNode"/>（childDirs 是每行自己的子目录数）。
    /// </summary>
    public (int Total, IReadOnlyList<DirNode> Children) ReadTreeChildren(long snapshotId, string parentPath, int limit)
    {
        var p = TreeLookupPath(parentPath);
        if (p.Length == 0) return (0, []);
        var hash = PathHash(p);

        int total;
        using (var count = _connection.CreateCommand())
        {
            count.CommandText = """
                SELECT COUNT(*)
                  FROM dirs p
                  JOIN dirs d ON d.parent_id = p.id
                  JOIN dir_metrics m ON m.dir_id = d.id AND m.snapshot_id = $snap
                 WHERE p.path_hash = $h AND p.path COLLATE NOCASE = $p;
                """;
            count.Parameters.AddWithValue("$snap", snapshotId);
            count.Parameters.AddWithValue("$h", hash);
            count.Parameters.AddWithValue("$p", p);
            total = Convert.ToInt32(count.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        if (total == 0 || limit <= 0) return (total, []);

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.id, d.parent_id, p.path, d.path,
                   m.alloc, m.link, m.self_alloc, m.file_count, m.cloud_count, m.delta,
                   m.own_link, m.own_files, m.own_cloud, m.own_delta,
                   m.size, m.denied, m.self_denied,
                   (SELECT COUNT(*) FROM dirs c
                      JOIN dir_metrics cm ON cm.dir_id = c.id AND cm.snapshot_id = $snap
                     WHERE c.parent_id = d.id)
              FROM dirs p
              JOIN dirs d ON d.parent_id = p.id
              JOIN dir_metrics m ON m.dir_id = d.id AND m.snapshot_id = $snap
             WHERE p.path_hash = $h AND p.path COLLATE NOCASE = $p
             ORDER BY m.alloc DESC, d.path
             LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);
        command.Parameters.AddWithValue("$h", hash);
        command.Parameters.AddWithValue("$p", p);
        command.Parameters.AddWithValue("$limit", limit);
        return (total, ReadDirNodeRows(snapshotId, command));
    }

    /// <summary>
    /// <see cref="ReadTreeDir"/> / <see cref="ReadTreeChildren"/> 的共用查询：
    /// SELECT 列固定为 0 d.id、1 d.parent_id、2 父路径、3 d.path、4 alloc、5 link、6 self_alloc、
    /// 7 file_count、8 cloud_count、9 delta、10 own_link、11 own_files、12 own_cloud、13 own_delta、
    /// 14 size、15 denied、16 self_denied、17 child_dirs。
    /// </summary>
    private List<DirNode> ReadDirNodeRows(long snapshotId, SqliteCommand command)
    {
        var raw = new List<(long DirId, string ParentPath, string Path, long Alloc, long Link, long SelfAlloc,
            int FileCount, long CloudCount, long? Delta, long OwnLink, int OwnFiles, long OwnCloud, long? OwnDelta,
            long Size, bool Denied, bool SelfDenied, int ChildDirs)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                raw.Add((
                    reader.GetInt64(0),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    reader.GetInt32(7),
                    reader.IsDBNull(8) ? 0 : reader.GetInt64(8),
                    reader.IsDBNull(9) ? null : reader.GetInt64(9),
                    reader.IsDBNull(10) ? 0 : reader.GetInt64(10),
                    reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
                    reader.IsDBNull(12) ? 0 : reader.GetInt64(12),
                    reader.IsDBNull(13) ? null : reader.GetInt64(13),
                    reader.IsDBNull(14) ? 0 : reader.GetInt64(14),
                    !reader.IsDBNull(15) && reader.GetInt64(15) != 0,
                    !reader.IsDBNull(16) && reader.GetInt64(16) != 0,
                    reader.IsDBNull(17) ? 0 : reader.GetInt32(17)));
            }
        }

        if (raw.Count == 0) return [];

        var (appNames, catNames, formNames) = ReadAttrDict();
        var attrRefs = ReadAttrRefs(snapshotId, raw.Select(r => r.DirId).ToList());
        var result = new List<DirNode>(raw.Count);
        foreach (var r in raw)
        {
            attrRefs.TryGetValue(r.DirId, out var attr);
            result.Add(new DirNode(
                r.Path,
                r.ParentPath,
                r.Alloc,
                r.Link,
                r.SelfAlloc,
                r.FileCount,
                r.CloudCount,
                r.Delta ?? 0,
                r.ChildDirs,
                attr.App > 0 ? appNames.GetValueOrDefault(attr.App, string.Empty) : string.Empty,
                attr.Cat > 0 ? catNames.GetValueOrDefault(attr.Cat, string.Empty) : string.Empty,
                r.Size,
                r.Denied,
                r.OwnLink,
                r.OwnFiles,
                r.OwnCloud,
                r.OwnDelta ?? 0,
                attr.Form > 0 ? formNames.GetValueOrDefault(attr.Form, string.Empty) : string.Empty,
                r.SelfDenied));
        }
        return result;
    }

    /// <summary>tree 查询的路径规范化：正斜杠折反斜杠、折叠重复反斜杠、去尾斜杠（卷根保留 <c>C:\</c>）。</summary>
    private static string TreeLookupPath(string path)
    {
        var s = (path ?? string.Empty).Trim().Replace('/', '\\');
        while (s.Contains(@"\\", StringComparison.Ordinal))
            s = s.Replace(@"\\", @"\", StringComparison.Ordinal);
        if (s.Length == 2 && s[1] == ':') return s + "\\";
        if (s.Length > 3 && s.EndsWith('\\')) s = s.TrimEnd('\\');
        return s;
    }

    /// <summary>归属字典的三张名字表（应用 / 类别 / 形态）。总共 136 行，一次读完常驻。</summary>
    private (Dictionary<long, string> Apps, Dictionary<long, string> Cats, Dictionary<long, string> Forms) ReadAttrDict()
    {
        var apps = new Dictionary<long, string>(160);
        var cats = new Dictionary<long, string>(32);
        var forms = new Dictionary<long, string>(8);

        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT kind, id, name FROM dir_attr_dict";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var kind = reader.GetInt64(0);
            var id = reader.GetInt64(1);
            var name = reader.GetString(2);
            if (kind == 1) apps[id] = name;
            else if (kind == 2) cats[id] = name;
            else if (kind == 3) forms[id] = name;
        }

        return (apps, cats, forms);
    }

    /// <summary>给 IN 过滤绑参数，返回 <c>" AND dir_id IN (...)"</c> 或空串。</summary>
    private static string BindIds(SqliteCommand command, IReadOnlyList<long>? ids, string prefix)
    {
        if (ids is null || ids.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(" AND dir_id IN (");
        for (var i = 0; i < ids.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(prefix).Append(i);
            command.Parameters.AddWithValue(prefix + i, ids[i]);
        }
        return sb.Append(')').ToString();
    }

    /// <summary>
    /// 每个目录的归属引用（app / cat / form），0 = 这一项没有。
    ///
    /// 语义与 <c>dir_attribution</c> 视图的 <c>COALESCE(o.x_ref, b.x_ref)</c> 一致：
    /// 先铺 base（同一 attr_set 的快照共用一份），再用本快照的 <c>dir_attr</c> **逐字段**覆盖。
    ///
    /// 为什么不直接 JOIN 那个视图（2026-11-09）：视图内部除了 dir_attr / dir_attr_base，
    /// 还有 4 个 dir_attr_dict 的 LEFT JOIN，外面再和 dir_metrics JOIN 一次。
    /// 8.2 万行 × 6 次查找，实测 1063 ms；而「主表 297 ms + 两张小表 63 ms + 内存合并」
    /// 一共 360 ms。字典表只有 136 行，本来就不该让 SQLite 在结果集里反复回查它 ——
    /// 那种「小维表 × 大事实表」的 JOIN，在内存里做比在 SQL 里做便宜一个数量级。
    /// </summary>
    private Dictionary<long, (int App, int Cat, int Form)> ReadAttrRefs(long snapshotId)
        => ReadAttrRefs(snapshotId, null);

    /// <param name="only">
    /// 只解析这些 dir_id（null = 整份快照）。「已删目录」那一段只有两三百条，
    /// 没必要为它把两万行 dir_attr 拉一遍 —— 但更没必要的是原来那条路：
    /// 那条 SQL 会先把 dir_attribution 视图整份物化（8.2 万行 × 6 个 JOIN），
    /// 再和 200 个路径做连接，实测 200 ms（2026-11-09）。
    /// </param>
    private Dictionary<long, (int App, int Cat, int Form)> ReadAttrRefs(long snapshotId, IReadOnlyList<long>? only)
    {
        var map = new Dictionary<long, (int App, int Cat, int Form)>(only?.Count ?? 90000);

        var set = 0L;
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "SELECT COALESCE(attr_set_id, 0) FROM snapshots WHERE id = $id";
            command.Parameters.AddWithValue("$id", snapshotId);
            if (command.ExecuteScalar() is long v) set = v;
        }

        if (set > 0)
        {
            using var command = _connection.CreateCommand();
            var filter = BindIds(command, only, "$b");
            command.CommandText = "SELECT dir_id, app_ref, cat_ref, form_ref FROM dir_attr_base WHERE set_id = $set" + filter;
            command.Parameters.AddWithValue("$set", set);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                map[reader.GetInt64(0)] = (
                    reader.IsDBNull(1) ? 0 : (int)reader.GetInt64(1),
                    reader.IsDBNull(2) ? 0 : (int)reader.GetInt64(2),
                    reader.IsDBNull(3) ? 0 : (int)reader.GetInt64(3));
        }

        using (var command = _connection.CreateCommand())
        {
            var filter = BindIds(command, only, "$o");
            command.CommandText = "SELECT dir_id, app_ref, cat_ref, form_ref FROM dir_attr WHERE snapshot_id = $snap" + filter;
            command.Parameters.AddWithValue("$snap", snapshotId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var dirId = reader.GetInt64(0);
                var app = reader.IsDBNull(1) ? 0 : (int)reader.GetInt64(1);
                var cat = reader.IsDBNull(2) ? 0 : (int)reader.GetInt64(2);
                var form = reader.IsDBNull(3) ? 0 : (int)reader.GetInt64(3);

                // 逐字段覆盖：本快照没写的那一项沿用 base（这就是 COALESCE 的语义）
                if (map.TryGetValue(dirId, out var prev))
                {
                    if (app == 0) app = prev.App;
                    if (cat == 0) cat = prev.Cat;
                    if (form == 0) form = prev.Form;
                }

                map[dirId] = (app, cat, form);
            }
        }

        return map;
    }

    /// <summary>
    /// 把 <c>pending_items</c> 导出，验证 derive 候选写回。
    ///
    /// **按路径存的表，没有 snapshot_id**（migration 006 改的）。以前那条查询还带着
    /// `ORDER BY snapshot_id`，跨版本一跑就 `no such column` —— 整条命令直接报错。
    ///
    /// 每行：path, alloc, form, app, cat, note, reason, seen_at（第一行是 `#` 开头的列名）。
    /// 顺序按路径字母序（不区分大小写），跟规则页的两条列表一致 ——
    /// 以前是占用降序，导出来跟页面对不上号，对账时得先在脑子里重排一遍。
    /// </summary>
    public void DumpPending(TextWriter writer)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT path_raw, alloc, form, app, cat, note, reason, seen_at
              FROM pending_items
             ORDER BY path_raw COLLATE NOCASE, path_raw;
            """;

        writer.WriteLine("# path\talloc\tform\tapp\tcat\tnote\treason\tseen_at");

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            for (var i = 0; i < 8; i++)
            {
                if (i > 0)
                    writer.Write('\t');

                writer.Write(reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i)) ?? "");
            }

            writer.Write('\n');
        }
    }

    /// <summary>
    /// 不变量 6（同卷权限与 delta 可比性）：找「同 root + mode」的最近一份 done 快照。
    ///
    /// **engine 不参与**（2026-12-07 用户定）：同一个卷、同样的权限下，引擎从 ntquery 换成
    /// mft 不该切断历史。那一次 delta 会掺进引擎差异（MFT 能读 SVI 内部、metaBytes 口径不同），
    /// 表现为一次跳变，可接受。权限不同仍返回 null —— 看得见 / 看不见的差别不能相减。
    /// </summary>
    public long? FindLatestComparable(string root, string mode)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT id FROM snapshots
             WHERE root = $root AND mode = $mode AND status = 'done'
             ORDER BY id DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$root", ScanPath.NormalizeRoot(root));
        command.Parameters.AddWithValue("$mode", mode);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : (long)value;
    }

    /// <summary>
    /// 读一份快照的 path → 去重占用（dir_metrics.alloc），给下一轮 build 当 delta 的「上次值」。
    /// 注意 alloc 是去重后的（BuildStep 写入 <see cref="DirRec.UniqueAlloc"/>），正好对齐 delta 口径。
    /// </summary>
    public IReadOnlyDictionary<string, long> ReadPreviousAlloc(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.path, m.alloc
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             WHERE m.snapshot_id = $snap;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);

        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result[reader.GetString(0)] = reader.GetInt64(1);
        return result;
    }

    /// <summary>
    /// 读某份快照的待补归属（含 derive 候选写回的 Form/App/Cat/Note），供复核 UI 展示。
    /// 只返回最新快照的 pending 即可 —— 复核针对的是「刚扫出来的、还没归类」的目录。
    /// </summary>
    /// <summary>
    /// 全库还有多少条待复核。标题栏「规则」右上角那个未读角标用它 —— 跨卷总数，
    /// 因为角标在每一页都显示，只数当前卷会让人以为别的盘没事。
    /// </summary>
    public int CountPending()
    {
        // path 是主键，一条目录一行 —— 直接数就是「还有几件事没处理」
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pending_items";
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    /// <summary>
    /// 每个卷还剩多少条待复核（按「该卷最新一份带 pending 的快照」算，跟列表口径一致）。
    /// 规则页那排盘符上的红点用它。
    /// </summary>
    public IReadOnlyDictionary<string, int> CountPendingByVolume()
    {
        // 一条 SQL 算完，不逐个卷回调方法：同一连接上 reader 没彻底关就再发命令，
        // 曾经让这里静默返回空字典（页面角标全空），而 total 又有数，很难看出来。
        // 口径跟 CountPending 一致：按路径去重，卷就是路径的首字母（C://Users → C）。
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT UPPER(substr(path_raw, 1, 1)) AS v, COUNT(*)
              FROM pending_items
             GROUP BY v;
            """;

        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(0))
                result[reader.GetString(0)] = reader.GetInt32(1);
        }

        return result;
    }

    /// <summary>
    /// 某个卷最新一份 done 快照的 id；这个卷还没扫过就返回 null。
    /// </summary>
    public long? LatestDoneSnapshotIdForVolume(string volume)
    {
        var vol = (volume ?? string.Empty).TrimEnd(':', '\\');
        if (vol.Length == 0)
            return null;

        // 只认盘符根（C:\）。子目录扫描的快照（比如测试扫 C:\Windows\Fonts）root 首字母也是 C，
        // 按首字母匹配会把它的 id 当成「C 卷最新」，Reclassify 于是判定「不是最新」拒绝同步 pending
        // （2026-11-03 用户报：删规则重建，C:\Users 不回待复核）。
        long best = 0;
        foreach (var (id, root) in ListDoneSnapshotRoots())
        {
            if (string.Equals(root.TrimEnd('\\'), vol + ":", StringComparison.OrdinalIgnoreCase)
                && id > best)
            {
                best = id;
            }
        }

        return best > 0 ? best : null;
    }

    /// <summary>
    /// 某份快照里所有目录的路径：**小写、按 <see cref="StringComparer.Ordinal"/> 排好**，
    /// 只读 <c>dirs.path</c> 这一列。
    ///
    /// <para>
    /// 给「指纹库在本卷命中了哪几条」用。那边的判据只是「这个路径在不在」，不需要
    /// <c>dir_metrics</c> 的任何一个数字 —— 走 <see cref="ReadSnapshotDirs"/> 会把 8.9 万行
    /// 连同归属字典一起读出来（几百毫秒），纯浪费。
    /// </para>
    ///
    /// <para>
    /// **排序必须在转小写之后做**（2026-11-20 踩过）：SQL 的 <c>ORDER BY d.path</c> 按原始
    /// 大小写排，`C:\Program Files` 的 P 是 80，排在 `c:\a`（a=97）前面；转小写后位置反过来，
    /// 调用方的二分就找不到前缀起点，命中数凭空少 50 条。所以 SQL 不排，这里排。
    /// </para>
    /// </summary>
    public List<string> ReadSnapshotPaths(long snapshotId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.path
              FROM dir_metrics m
              JOIN dirs d ON d.id = m.dir_id
             WHERE m.snapshot_id = $snap;
            """;
        command.Parameters.AddWithValue("$snap", snapshotId);

        var list = new List<string>(90000);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0).ToLowerInvariant());

        list.Sort(StringComparer.Ordinal);
        return list;
    }

    /// <summary>
    /// 把「本卷哪些出厂指纹落到了目录上」整份刷新进 <c>fingerprint_hits</c>。
    ///
    /// <para>
    /// 只存键，不存 form / app / cat 的副本 —— 那些是出厂知识，永远从当前 fingerprints.json 读。
    /// 存副本的话，库改了 app 名或分类，页面会一直显示旧值。
    /// </para>
    ///
    /// <para>
    /// 三件事一个事务：删掉当前库里已经不存在的键（库删过条目，那行就是查不到内容的孤儿）、
    /// 本次命中的 upsert、记下这份命中照着哪一版库算的。目录这次不在了但库还在的**保留** ——
    /// 那是历史命中，用户要看得见（2026-11-20 用户定）。
    /// </para>
    /// </summary>
    /// <param name="knownKeys">当前指纹库的全部键，用来判孤儿。空集合 = 不做清理。</param>
    public (int Kept, int Written, int Pruned) ReplaceFingerprintHits(
        string volume,
        IReadOnlyCollection<string> hitKeys,
        IReadOnlySet<string> knownKeys,
        long snapshotId,
        string libSig)
    {
        var vol = (volume ?? string.Empty).TrimEnd(':', '\\').ToUpperInvariant();
        if (vol.Length == 0) return (0, 0, 0);

        var now = DateTimeOffset.UtcNow.ToString("o");
        var pruned = 0;
        var kept = 0;

        using var tx = _connection.BeginTransaction();
        try
        {
            using (var upsert = _connection.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO fingerprint_hits (volume, key, last_snapshot_id, last_seen_at)
                    VALUES ($v, $k, $s, $t)
                    ON CONFLICT(volume, key) DO UPDATE SET
                        last_snapshot_id = excluded.last_snapshot_id,
                        last_seen_at     = excluded.last_seen_at;
                    """;
                var pv = upsert.Parameters.Add("$v", SqliteType.Text);
                var pk = upsert.Parameters.Add("$k", SqliteType.Text);
                var ps = upsert.Parameters.Add("$s", SqliteType.Integer);
                var pt = upsert.Parameters.Add("$t", SqliteType.Text);
                pv.Value = vol;
                ps.Value = snapshotId;
                pt.Value = now;

                foreach (var key in hitKeys)
                {
                    pk.Value = key;
                    upsert.ExecuteNonQuery();
                }
            }

            // 清孤儿放在 upsert **之后**：先删后写的话，刚删掉的行会被这次命中又加回来。
            // 判据只有一条 —— 键不在当前指纹库里就是孤儿（库删过条目），
            // 目录这次不在了但库还在的保留，那是历史命中。
            if (knownKeys.Count > 0)
            {
                var existing = new List<string>();
                using (var read = _connection.CreateCommand())
                {
                    read.Transaction = tx;
                    read.CommandText = "SELECT key FROM fingerprint_hits WHERE volume = $v;";
                    read.Parameters.AddWithValue("$v", vol);
                    using var r = read.ExecuteReader();
                    while (r.Read()) existing.Add(r.GetString(0));
                }

                foreach (var key in existing)
                {
                    if (knownKeys.Contains(key)) { kept++; continue; }

                    using var del = _connection.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM fingerprint_hits WHERE volume = $v AND key = $k;";
                    del.Parameters.AddWithValue("$v", vol);
                    del.Parameters.AddWithValue("$k", key);
                    del.ExecuteNonQuery();
                    pruned++;
                }
            }

            using (var meta = _connection.CreateCommand())
            {
                meta.Transaction = tx;
                meta.CommandText = """
                    INSERT INTO fingerprint_hits_meta (volume, lib_sig) VALUES ($v, $s)
                    ON CONFLICT(volume) DO UPDATE SET lib_sig = excluded.lib_sig;
                    """;
                meta.Parameters.AddWithValue("$v", vol);
                meta.Parameters.AddWithValue("$s", libSig);
                meta.ExecuteNonQuery();
            }

            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch (Exception) { /* 已经回滚过就别再抛 */ }
            throw;
        }

        return (kept, hitKeys.Count, pruned);
    }

    /// <summary>
    /// 读某卷的指纹命中：<c>Signature</c> 是当时照着哪一版库算的（空串 = 没算过）。
    ///
    /// **签名对不上不代表数据要重算**：程序换过指纹库但用户没重建时，当前快照的归属还是
    /// 旧库算出来的，实时算一遍列出来的东西也不会更对，白烧 192 ms
    /// （2026-11-20 用户定）。回填点只有两个：扫描（<see cref="BuildStep"/>）和重建。
    /// </summary>
    public (string Signature, IReadOnlyList<string> Keys) ReadFingerprintHits(string volume)
    {
        var vol = (volume ?? string.Empty).TrimEnd(':', '\\').ToUpperInvariant();
        if (vol.Length == 0) return (string.Empty, Array.Empty<string>());

        var sig = string.Empty;
        using (var meta = _connection.CreateCommand())
        {
            meta.CommandText = "SELECT lib_sig FROM fingerprint_hits_meta WHERE volume = $v;";
            meta.Parameters.AddWithValue("$v", vol);
            if (meta.ExecuteScalar() is string s) sig = s;
        }

        var keys = new List<string>();
        using (var cmd = _connection.CreateCommand())
        {
            cmd.CommandText = "SELECT key FROM fingerprint_hits WHERE volume = $v ORDER BY key;";
            cmd.Parameters.AddWithValue("$v", vol);
            using var r = cmd.ExecuteReader();
            while (r.Read()) keys.Add(r.GetString(0));
        }

        return (sig, keys);
    }

    /// <summary>
    /// 待复核路径的归一化键：小写、<c>/</c> → <c>\</c>、折叠重复反斜杠、去尾反斜杠。
    /// 跟规则 key 同一口径（<c>RulesAdmin.NormalizeKey</c>），两边对得上，删的时候才删得掉。
    /// </summary>
    public static string NormalizePendingKey(string path)
    {
        var key = (path ?? string.Empty).Trim().Replace('/', '\\');
        while (key.Contains(@"\\", StringComparison.Ordinal))
            key = key.Replace(@"\\", @"\", StringComparison.Ordinal);
        return key.Length == 0 ? string.Empty : key.ToLowerInvariant().TrimEnd('\\');
    }

    /// <summary>
    /// <see cref="ReadDirFacts"/> 的查询正文（单独拎出来：单测拿同一段跑 <c>EXPLAIN QUERY PLAN</c>，
    /// 断言按路径定位走 <c>idx_dirs_hash</c>，不另抄一份 SQL）。
    /// </summary>
    internal const string DirFactsSql = """
        SELECT m.alloc, m.link, m.self_alloc, m.file_count, m.cloud_count,
               m.delta, m.denied, m.child_dirs,
               COALESCE(a.app_id, ''), COALESCE(a.category_id, '')
          FROM dirs d
          CROSS JOIN dir_metrics m ON m.dir_id = d.id AND m.snapshot_id = $s
          LEFT JOIN dir_attribution a ON a.dir_id = d.id AND a.snapshot_id = $s
         WHERE d.path_hash = $h AND d.path COLLATE NOCASE = $p
         LIMIT 1;
        """;

    /// <summary>
    /// 单条目录在某个快照里的客观数据。给取证工具的 <c>path_facts</c> 用 ——
    /// 只取一行，不建整棵树（<see cref="ViewBuilder"/> 要扫一万条才出一个节点）。
    ///
    /// 路径大小写：<c>dirs.path</c> 存的是枚举出来的原始大小写，待复核路径是归一化小写，
    /// 所以比较用 <c>COLLATE NOCASE</c>。SQLite 的 NOCASE 只折 ASCII —— 路径里混了
    /// 非 ASCII 的大小写差异会漏（实测还没有，真遇到再上自定义排序规则）。
    /// 定位走 <c>d.path_hash = $h</c>（<c>idx_dirs_hash</c>，<see cref="PathHash"/> 与 NOCASE 同口径只折 A-Z）
    /// 再用 <c>d.path COLLATE NOCASE</c> 精确核对：光写 <c>d.path</c> 会整表扫 <c>dirs</c>。
    /// <c>CROSS JOIN</c> 是把 <c>dirs</c> 固定成外层的 join 顺序提示：不固定的话，没跑过 ANALYZE 的库上
    /// 规划器会先扫整份快照的 <c>dir_metrics</c>（<c>idx_metrics_snap</c>）再按 rowid 回查 <c>dirs</c>，
    /// <c>idx_dirs_hash</c> 根本用不上（实测计划里是 m 外层 → d 按 rowid，等于整份快照全扫）。
    /// </summary>
    public DirFact? ReadDirFacts(long snapshotId, string path)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = DirFactsSql;
        command.Parameters.AddWithValue("$s", snapshotId);
        // dirs.path 里卷根存的是 "C:\"（带尾斜杠），子目录不带。归一化路径传进来时
        // 卷根已经变成 "c:"（没有尾斜杠），这里补回去，否则根永远查不到。
        var queryPath = path.EndsWith(':') ? path + "\\" : path.TrimEnd('\\');
        // 先按 path_hash 命中 idx_dirs_hash（PathHash 与 dirs.path_hash 同一口径：只折 A-Z 大小写），
        // 再用 d.path COLLATE NOCASE 精确定位 —— 光写 d.path 是全表扫 dirs（同文件其它按路径查询同款做法）。
        command.Parameters.AddWithValue("$h", PathHash(queryPath));
        command.Parameters.AddWithValue("$p", queryPath);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        return new DirFact(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.GetInt64(6) != 0,
            reader.GetInt32(7),
            reader.GetString(8),
            reader.GetString(9));
    }

    /// <summary>一条目录的客观数据（去重后占用 / 硬链接 / 自身 / 文件 / 云占位 / 变化 / 归属）。</summary>
    public readonly record struct DirFact(
        long Alloc,
        long Link,
        long SelfAlloc,
        int FileCount,
        long CloudCount,
        long? Delta,
        bool Denied,
        int ChildDirs,
        string App,
        string Category);

    /// <summary>
    /// 追加一场复核的取证审计。<c>seq</c> 由调用方给（会话内自增），这里只负责落库。
    /// 只追加不更新 —— 审计被改过就没有价值了。
    /// </summary>
    public void AppendReviewCalls(string sessionId,
        IEnumerable<(int Seq, string Tool, string Args, bool Ok, int Bytes, int Ms, string Note)> rows)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR REPLACE INTO review_calls (session_id, seq, at, tool, args, ok, bytes, ms, note)
            VALUES ($s, $seq, $at, $tool, $args, $ok, $bytes, $ms, $note);
            """;
        var pSession = command.Parameters.Add("$s", SqliteType.Text);
        var pSeq = command.Parameters.Add("$seq", SqliteType.Integer);
        var pAt = command.Parameters.Add("$at", SqliteType.Text);
        var pTool = command.Parameters.Add("$tool", SqliteType.Text);
        var pArgs = command.Parameters.Add("$args", SqliteType.Text);
        var pOk = command.Parameters.Add("$ok", SqliteType.Integer);
        var pBytes = command.Parameters.Add("$bytes", SqliteType.Integer);
        var pMs = command.Parameters.Add("$ms", SqliteType.Integer);
        var pNote = command.Parameters.Add("$note", SqliteType.Text);

        var at = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");
        foreach (var row in rows)
        {
            pSession.Value = sessionId;
            pSeq.Value = row.Seq;
            pAt.Value = at;
            pTool.Value = row.Tool;
            pArgs.Value = row.Args;
            pOk.Value = row.Ok ? 1 : 0;
            pBytes.Value = row.Bytes;
            pMs.Value = row.Ms;
            pNote.Value = row.Note;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>读一场复核的取证审计，按 seq 正序。</summary>
    public IReadOnlyList<(int Seq, string At, string Tool, string Args, bool Ok, int Bytes, int Ms, string Note)>
        ReadReviewCalls(string sessionId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT seq, at, tool, args, ok, bytes, ms, note
              FROM review_calls WHERE session_id = $s ORDER BY seq;
            """;
        command.Parameters.AddWithValue("$s", sessionId);

        var list = new List<(int, string, string, string, bool, int, int, string)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4) != 0, reader.GetInt32(5), reader.GetInt32(6), reader.GetString(7)));
        }

        return list;
    }

    /// <summary>
    /// 全部待复核项，按占用降序。
    /// path 是主键（一条目录一行），不需要按快照挑、也不需要去重。
    /// </summary>
    public IReadOnlyList<PendingRow> ReadPendingAll()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT path_raw, alloc, raw_alloc, own_alloc, files, guess_cat, sub_cat,
                   wide_parent, reason, form, app, cat, note,
                   confidence, cand_pattern, cat_inferred, name_review
              FROM pending_items
             ORDER BY path_raw COLLATE NOCASE, path_raw;
            """;

        var result = new List<PendingRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new PendingRow(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt32(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetInt32(13),
                reader.IsDBNull(14) ? "" : reader.GetString(14),
                reader.GetInt32(15) != 0,
                reader.GetInt32(16) != 0));
        }

        return result;
    }

    public void Dispose()
    {
        _cmdDirUpsert?.Dispose();
        _cmdInsertAttribution?.Dispose();
        _connection.Dispose();
    }
}
