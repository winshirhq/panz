# ADR-002: 存储层 —— SQLite，配「只追加不变量（Insert-Only Invariant）」

## Status

**Accepted（2026-10-27，第二次修订）**

修订沿革（保留以便追溯，避免团队按旧版本执行）：
- 初版：ndjson 迁到 SQLite（事实源）
- 二版：ndjson 只追加为事实源，MVP 不引入 SQLite
- **本版（现行）**：SQLite 为事实源，但把「只追加」上升为存储层的**不变量**。由评审裁决：PM 的担忧前提有误、意图正确——**schema 与历史积累是两件事，拆开处理**：SQLite 可以有 schema，同时历史照样只追加。

上一版 `ADR-002-storage-append-only.md` 已删除，以本版为准。

## Background

- 现有资产：`snapshots.ndjson` 25 MB（只追加）、`appmap.json` 99 KB（266 条规则）、全量 122 MB。
- 规模：8.1 万目录 × 6 字段 × N 份快照。
- PM 的硬约束（原文）：「重写时绝不允许把 ndjson 换成 SQLite/关系库」，理由是 schema / 写放大 / migration 会让历史停止积累，而历史是本产品唯一不可再生的资产。
- 评审裁决：担忧的前提（有 schema 必然导致历史停积累）不成立，但意图（历史必须持续累积）成立。本 ADR 据此把意图写成不变量。

## Decision

### 一、先正面回应 PM 的担忧：为什么「有 schema」不等于「历史会停」

PM 的因果链是：`schema → migration → 写放大 → 历史停止积累`。这条链每一环都不是必然的。

「历史停止积累」在真实项目里只有三种成因：

| 成因 | 真凶 | 是否由「有 schema」导致 |
|---|---|---|
| (a) 旧数据读不出来或被就地重写 | **破坏性 schema 变更**（删列、改语义、重写历史行） | 否。是「允许破坏性操作」导致的 |
| (b) 迁移失败/中断导致数据丢失 | **迁移器就地改写原文件** + 无回滚 | 否。是「迁移器设计」导致的 |
| (c) 单次采集变慢到用户不愿跑 | **无索引的全量重扫 / 逐行 autocommit** | 否。是「查询与写入实现」导致的；SQLite 有索引反而更不容易撞这条 |

三种成因的共性是「**允许破坏性操作**」，不是「有 schema」。SQLite 完全可以在拥有 schema 的同时，禁止一切破坏性操作——下面五条不变量就是这么做的，逐条对应堵死 (a)(b)(c)。

同时必须说清另一半：**纯文本只追加也有它自己的失效模式**，它不是「更安全」，只是「失败方式不同」：
- 无索引 → 每次读取要全量解析 → 首帧随历史线性变慢。25 MB 现在还好，一年 4.4 GB 时首帧就不可接受。
- 无 schema 不等于无格式：ndjson 的行结构本身就是一个隐式 schema，改字段语义一样会读错，而且**因为没有版本号，读错了都不知道**。

所以真正的分野不是「有 schema vs 无 schema」，而是「**破坏性变更是否被禁止**」。本 ADR 选择：要 schema（换来对账能力与查询性能），同时把破坏性变更列为禁止项。

### 二、只追加不变量（Insert-Only Invariant）—— 五条硬约束

以下五条是**硬约束，不是建议**。任何一条被违反，该次变更视为不合格。

#### 不变量 1：快照指标行 INSERT-only

- `dir_metrics` / `dir_attribution` / `hardlinks` / `snapshots` 中属于历史快照的行，**永不 `UPDATE`、永不 `DELETE`**。
- 唯一的例外是 `snapshots.status`（`running` → `done` / `cancelled` / `failed`）：这是同一份快照的状态机推进，不是历史改写。为把它与「历史改写」区分开，该字段的变更**只允许沿 `running → 终态` 单向迁移一次**，且必须由写入者（helper）发起。
- SQLite 的 WAL + 纯 INSERT 完全支撑这个语义；纯 INSERT 也正是写入吞吐最高的形态，不存在写放大。
- **历史保留策略：程序永不自动删除历史。** 超过阈值（默认 2 GB）时在 UI 提示用户手动导出归档，程序不删、不压缩、不重写。

#### 不变量 2：schema 迁移只允许 additive

- **常规（无需审批）**：加表、加可空列、加索引、加视图。
- **禁止（必须另开 ADR 并经用户确认）**：删列、改列语义、改列类型、重写历史行、合并/拆分表。
- 落地机制：
  - `PRAGMA user_version` 记录 schema 版本，配套 `schema_version` 表记 `{version, applied_at, description}`。
  - 启动时校验：**若库里的 `user_version` 高于程序支持的最高版本 → 拒绝启动并提示升级**，绝不「猜着读」。这一条防的是用户装回旧版本程序把新库读坏。
  - 若 `user_version` 低于程序版本 → 只执行 additive 迁移脚本，逐个版本顺序应用，每个脚本在一个事务里。
  - additive 迁移脚本命名 `migrations/00N_<desc>.sql`，**每个脚本只允许 `CREATE TABLE` / `ALTER TABLE ADD COLUMN`（可空、有默认值）/ `CREATE INDEX`**。CI 里加一条静态检查：迁移脚本里出现 `DROP`、`ALTER TABLE ... DROP COLUMN`、`UPDATE`、`DELETE` 直接判失败。

#### 不变量 3：格式可逆

- `Panz.Cli export-ndjson --snapshot <id|--all>` 必须能把任意快照导出为**与现有 `snapshots.ndjson` 同构**的文本行（同样的字段顺序、同样的键名、同样的数值语义）。
- 用户既有工作流（脚本、手抄、比对）不能因换存储而断。
- 验收方式：对同一份快照，**导出结果与原 ndjson 中对应记录做逐行比对，必须字节一致**（忽略 `generatedAt` 一类元数据字段）。
- 反向也必须有：`Panz.Cli import-ndjson` 能把导出的文本灌回库，形成闭环。

#### 不变量 4：迁移器只读原文件

- 从现有 25 MB `snapshots.ndjson` 灌库时：`Panz.Cli migrate --from snapshots.ndjson` 对原文件**只读**。
- 原文件**不删、不 rewrite、不 rename、不改 mtime**。迁移完成后保留在原位。
- 迁移器写入的是一个**新的** `panz.db`。迁移失败时删掉新库重来即可，原 ndjson 从未被动过——这就是 (b) 类风险的兜底。

#### 不变量 5：灌库必须过对账，且是常驻回归用例

- 迁移后与原 ndjson 做**逐目录**比对（六字段全比），差异必须为 0，或落在 ADR-001「内嵌已知坑」第 5 条声明的预期差内（`LinkAlloc` 因硬链接去重语义差异产生的差）。
- **精度说明（必须写清，否则会被低估）**：现有的 `tools\cmp_outputs.js` 比对的是**派生产物**（`dashboard-data.js` / `snapshots/*.js`），不是 `snapshots.ndjson` 的目录记录行。它的**逐字节比对思路**可以复用（先 `stripMeta` 抹掉时间戳类字段，再找第一个差异字节并打印上下文），但**比对对象不同，需要新写一个 `tools\cmp_snapshots.js`**，不能直接拿 `cmp_outputs.js` 跑。
- 该对账作为**回归集的一条常驻用例**，不是一次性动作：每次 schema 变更、每次采集器改动都要跑。
- **新增一条免费自检（2026-10-28）**：对每一条 `dir_metrics` 校验恒等式 `alloc == self_alloc + child_alloc`。硬链接去重按 FileId 全局判定、每条路径只属于唯一目录，所以这个划分**精确可加**，不是近似。恒等式不成立即说明去重或逆先序累加有 bug —— 这条比任何 UI 表现都早暴露问题，且不需要额外的参考实现。

### 三、Schema（additive 基线，即 v1）

```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous  = NORMAL;

CREATE TABLE schema_version (
  version     INTEGER PRIMARY KEY,
  applied_at  TEXT NOT NULL,
  description TEXT NOT NULL
);

CREATE TABLE dirs (
  id        INTEGER PRIMARY KEY,
  path      TEXT NOT NULL UNIQUE,
  parent_id INTEGER REFERENCES dirs(id),
  depth     INTEGER NOT NULL
);
CREATE INDEX idx_dirs_parent ON dirs(parent_id);

CREATE TABLE snapshots (
  id          INTEGER PRIMARY KEY,
  started_at  TEXT NOT NULL,
  finished_at TEXT,
  root        TEXT NOT NULL,
  mode        TEXT NOT NULL,   -- elevated | degraded
  engine      TEXT NOT NULL,   -- ntquery | mft
                               -- ⚠️ engine 只标识「采集口径」= 数据源 + 取值规则。
                               --    并发度不是 engine 标识：串行→并行枚举仍是 ntquery，历史不断。
                               --    判定口诀：两个实现对同一棵静止目录树会产出不同数字，才是新 engine。
  concurrency INTEGER,         -- 实现参数（并发度），与 engine 正交
  engine_rev  TEXT,            -- 实现版本（调度/缓冲区/IO 优先级等），与 engine 正交
  status      TEXT NOT NULL,   -- running | done | cancelled | failed
  duration_ms INTEGER,
  totals_json TEXT NOT NULL
);
CREATE INDEX idx_snapshots_time ON snapshots(started_at DESC);
-- 同卷权限一致性的查询入口：按 (root, mode) 找最近一次 done 快照
CREATE INDEX idx_snapshots_root_mode ON snapshots(root, mode, started_at DESC);

CREATE TABLE dir_metrics (
  row_id      INTEGER PRIMARY KEY,   -- 单调递增，供上层做 watermark 增量读
  snapshot_id INTEGER NOT NULL REFERENCES snapshots(id),
  dir_id      INTEGER NOT NULL REFERENCES dirs(id),
  alloc       INTEGER NOT NULL,
  link        INTEGER NOT NULL,
  self_alloc  INTEGER NOT NULL,
  file_count  INTEGER NOT NULL,
  cloud_count INTEGER NOT NULL,
  delta       INTEGER,               -- 跨 mode 时为 NULL，见不变量 6
  -- 以下两列 2026-10-28 新增（additive，符合不变量 2）：目录树懒加载的可预测性依赖
  child_dirs  INTEGER,               -- 直接子目录数（不含孙）
  child_alloc INTEGER                -- Σ 直接子目录 alloc + Σ 直接文件 alloc（去重后占用）
  -- 恒等式：alloc == self_alloc + child_alloc（写进不变量 5 常驻对账用例）
);
CREATE INDEX idx_metrics_snap ON dir_metrics(snapshot_id);
CREATE INDEX idx_metrics_dir  ON dir_metrics(dir_id, snapshot_id);

-- A-B 对账结果（Spec §5.2 用户可触发对账；状态栏读此表，不读内存）
-- 注意：字段名是 scope 不是 mode —— snapshots.mode 已是「权限级别」，撞名会出事
CREATE TABLE reconciliation_runs (
  id           INTEGER PRIMARY KEY,
  snapshot_id  INTEGER NOT NULL REFERENCES snapshots(id),
  scope        TEXT    NOT NULL,   -- sample | full
  coverage_pct REAL,               -- 分母是「可比子集」的占用，不是快照总占用（见 Spec §5.2.2 坑 1）
  diff_bytes   INTEGER NOT NULL,   -- 只含真 bug：已排除 snapshot_stale
  dirs_checked INTEGER NOT NULL,
  diff_dirs    INTEGER NOT NULL,
  excluded_dirs  INTEGER,          -- 参考实现也读不到的目录数
  excluded_bytes INTEGER,          -- 上者占用；UI 必须一并显示，否则 coverage 会被读成「漏测」
  stale_dirs     INTEGER,          -- 快照后文件有变动、不计入 diff 的目录数（Spec §5.2.2 坑 2）
  mode          TEXT,              -- 本次对账进程的权限级别，必须与被测快照 mode 一致（坑 3）
  started_at   TEXT    NOT NULL,
  finished_at  TEXT
);
CREATE INDEX idx_recon_snap ON reconciliation_runs(snapshot_id, started_at DESC);

-- 提权差额归因结果（Spec §5.3；残差存一行 bucket='residual'）
CREATE TABLE elevation_delta (
  snapshot_id INTEGER NOT NULL REFERENCES snapshots(id),
  bucket      TEXT    NOT NULL,   -- restore_point | service_profile | protected_system | other_user | residual
  bytes       INTEGER NOT NULL,
  dirs        INTEGER NOT NULL,
  err_tag     TEXT                -- 实测 NTSTATUS 名，如 ACCESS_DENIED
);
CREATE INDEX idx_elev_snap ON elevation_delta(snapshot_id);

CREATE TABLE dir_attribution (
  snapshot_id INTEGER NOT NULL,
  dir_id      INTEGER NOT NULL,
  app_id      TEXT,
  category_id TEXT NOT NULL,
  form        TEXT NOT NULL,   -- app_cat | wide | nonapp
  confidence  TEXT NOT NULL,   -- rule | llm | manual
  PRIMARY KEY (snapshot_id, dir_id)
) WITHOUT ROWID;

CREATE TABLE hardlinks (
  snapshot_id INTEGER NOT NULL,
  file_id     INTEGER NOT NULL,
  owner_path  TEXT NOT NULL,
  link_path   TEXT NOT NULL,
  alloc       INTEGER NOT NULL,
  PRIMARY KEY (snapshot_id, file_id, link_path)
) WITHOUT ROWID;
```

### 不变量 6（新增，评审要求）：同卷权限级别与 delta 可比性

项目既有铁律：**同卷不得混跑管理员 / 普通权限**（混跑会让差异一次性补全，`deniedCount` 跨引擎对比失真过一次）。落地为两条：

1. `snapshots` 每行记录 `mode`（`elevated` / `degraded`）与 `engine`。
2. **计算 `delta` 时，只与「同 `root`、同 `mode`、同 `engine`」的最近一次 `done` 快照比对。若最近一次快照的 `mode` 或 `engine` 不同 → `delta` 一律写 `NULL`，并在 UI 上明确提示「本次未提权 / 上次未提权，本次变化量不可比」。**
3. 这条规则在**写入 `dir_metrics` 时**落定，不是 UI 层提示。
4. **`engine` 变更的桥接**：引擎切换时不直接写 delta，而是走 ADR-001「引擎冻结门禁」定义的台阶法——新旧各扫一次，差额逐目录落进 `engine_shift_events`（独立记录，不进 delta），残差不可归因则判定桥接失败并标断点。详见 ADR-001。

### 四、读写与流式（满足 PM 的流式 P0）

- **单写者**：`Panz.Helper` 是唯一写者；主程序只读。WAL 下读者不阻塞写者。
- **流式读**：主程序用 `row_id` watermark 增量读（`WHERE snapshot_id = ? AND row_id > ?`），每 200 ms 拉一批 → 进度递增、Top 榜重排，无需等扫描结束。
- **批量写**：81k 行在一个事务里提交，禁止逐行 autocommit（这条同时是不变量 1 的性能侧保障）。
- **崩溃恢复**：helper 死掉时该快照仍是 `status='running'`；按不变量 1，`running` 的快照不进趋势图、不参与 `delta`。

### 五、文件完整性标签（跨 IL 数据面，与 ADR-003 联动）

- `panz.db` **由中 IL 的主程序创建**，提权 helper 只打开已存在的文件写入，绝不新建。
- 风险点：WAL 模式下写者会额外创建 `-wal` / `-shm` 文件。若这两个文件带上高于 Medium 的完整性标签，中 IL 主程序可能读不到未 checkpoint 的数据。**S2 spike 必须实测。**
- 兜底：若 IL 实测不通，退回 `PRAGMA journal_mode = TRUNCATE`（回滚日志模式，读者不依赖 journal 文件），代价是读写并发变差；由于本设计是单写者 + 一个读者，TRUNCATE 仍可工作。

## Consequences

### 正面

- 有索引 → 首帧与历史总量解耦，一年 4.4 GB 也不影响。
- 五条不变量把「历史停止积累」的三种成因分别堵死，回应了 PM 的担忧且可被 CI 机械校验（不变量 2 的迁移脚本静态检查、不变量 3 的导出字节比对、不变量 5 的常驻对账）。
- `export-ndjson` 闭环让用户既有工作流不断，也让"换存储"这件事本身可逆。
- `engine` 字段为 S4 之后 MFT 与 NtQuery 双实现长期共存预留了位置。

### 负面 / 代价

- 引入原生依赖 `e_sqlite3.dll`（**实测 1,972,224 B**，此前记「约 1 MB」偏小 2 倍）；AOT 下必须手动 `SQLitePCL.Batteries_V2.Init()` —— **实测确认模块初始化器会被裁掉**。**`TrimmerRootAssembly` 实测不需要**：`Microsoft.Data.Sqlite` 10.0.14 + `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5 组合下 provider 未被裁剪。**版本已由 S3 spike 锁定**（sqlite 3.53.4，2000 行插入 10 ms）。`IncludeNativeLibrariesForSelfExtract` 嵌不进这个 dll（只管 `NativeLibrary` 项），要单文件须走 `EmbeddedResource` + 运行期释放。→ ADR-001 S-28
- 多了一个需要维护一致性的 schema（虽然 additive 迁移把成本压到很低）。
- WAL 副文件的完整性标签是新的未知项（S2 实测）。
- 不做 EF Core（反射重，与 AOT 冲突），手写 SQL。

### 不做

- 不做破坏性 schema 变更（不变量 2 禁止）。
- 不做程序自动删除历史（不变量 1 禁止）。
- 不做云端同步、不做多机共享库（单用户本地单文件）。

## 迁移 013：additive 的一处例外（2026-11-05）

`dirs` 的 `UNIQUE(path)` 和 `dir_attribution` 的文本列**必须重建表**才能改，
所以 013 是本项目唯一一条做 `DROP TABLE` 的迁移。约束与保障：

- **只改表示，不改语义**：迁移前后 `dir_attribution`（现在是视图）逐行相同 ——
  实测本机 92,357 行零差异，重建流程（`reclassify --all`）产出的归属也与迁移前逐行相同
- 四个重复短串（app / 类别 / 形态 / 置信度）改成 `dir_attr_dict` 的整数引用，
  物理表改名 `dir_attr`，对外仍用**视图** `dir_attribution` 还原原形状 ——
  所有读归属的 SQL 一行没改
- 路径唯一性从 `UNIQUE(path)` 换成 `(path_hash, path)` 双条件查找：
  索引从「整条路径再来一份」缩成 8 字节整数，哈希撞了也不会串行
- 迁移逐个版本执行，**每个版本在自己的事务里**（失败只回滚当前版本，已应用的版本不回滚）；
  整个迁移期间关外键，全部版本跑完后重开外键并用 `PRAGMA foreign_key_check` 兜底，有孤儿行
  直接抛异常拒绝启动（外键由 `Store.Configure` 在连接上开）
- 迁移后一次性 `VACUUM`：不 VACUUM 的话 SQLite 只会复用空闲页，文件不会变小。
  实测 1 KB 门槛本机库 31.4 MB → 19.8 MB（−37%）

## 迁移 014：归属按规则版本共享（2026-11-05）

归属（app / 类别 / 形态）是**规则的函数**，不是扫描的函数：同一套规则下两次扫描，
9,788 个共同目录里 9,446 个的行一字不差（96.5%）。每份快照各存 8 万行等于抄同一份结论。

- `attr_set` + `dir_attr_base`：一份「规则版本」算出来的完整归属，**规则变了才新建**
- `dir_attr`：每份快照相对 base 的**差异**（新目录、形态变了的目录），通常几百行
- `snapshots.attr_set_id`：这份快照引用哪份 base
- `rules_rev` = 规则条数 + 最大 `updated_at` + 分类数；三者任一变化就换 base

视图 `dir_attribution` 保持老形状（`snapshot_id, dir_id, app_id, category_id, form, confidence`），
内部 `COALESCE(overlay, base)` 合并，**并用 `dir_metrics` 限定到这份快照真实存在的目录** ——
不限定的话，base 里有、这份快照里已删的目录会从上一份漏出来。

不做的：没有走「完整 diff 链」那种方案。补丁相对**固定的 base**（不是相对上一份），
所以读取是固定的两级合并，不会随快照份数变慢；删快照也不破坏别人的基线。

实测：3 份快照共 1 份 base（82,302 行）、overlay 3 行；改规则后新建 base，旧的无引用即清。
## Related ADRs

- ADR-001（技术栈；S3/S4 spike；采集层抽象与 `engine` 字段来源）
- ADR-003（helper 是唯一写者；文件完整性标签规则）
- ADR-004（结果写入 `dir_attribution.confidence`）

## 端到端验证步骤

1. `Panz.Cli migrate --from snapshots.ndjson` 完成；`snapshots.ndjson` 的**大小、mtime、内容哈希**与迁移前完全一致（证明只读）。
2. `tools\cmp_snapshots.js` 逐目录比对六字段：差异为 0 或落在 ADR-001 坑 5 的预期差内。**该用例进回归集常驻。**
3. `Panz.Cli export-ndjson --snapshot <id>` 产出的行与原 ndjson 对应记录**字节一致**（忽略元数据字段）。
4. `Panz.Cli import-ndjson` 能把第 3 步的导出灌回库，形成闭环，再次对账仍为 0。
5. AOT 发布的 exe 在**未装 .NET 的机器**上打开，能读到迁移后的库（证明 SQLite native 已打进产物、provider 未被裁剪）。
6. 扫描进行中：主程序每 200 ms 能拉到新增 `row_id` 行，UI 主线程阻塞 <= 16 ms。
7. 同一卷先跑一次提权扫描、再跑一次降级扫描 → 第二次的 `delta` 全为 `NULL`，UI 明确提示不可比。
8. 连续写入 52 份 81k 行快照后，三视图首屏渲染 < 1.5 s。
9. 造一个 `user_version` 高于程序版本的库 → 程序拒绝启动并提示升级，不猜着读。
