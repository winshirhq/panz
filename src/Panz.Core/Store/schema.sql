-- Panz 存储层初始 schema（基线 v20）。
--
-- 2026-11-09 由 001~020 二十个增量迁移合并而来。合并的依据：v15 之后没有再动过 DDL，
-- 017~020 全是数据迁移（删类别 / 改名 / 修 idx / 展开规则占位符），空库不需要重放。
--
-- 以后加表或加列，**新写 021_xxx.sql**，不要改这个文件 —— 已经建好的库靠增量升级，
-- 改这里只影响新库，两边会分叉。
--
-- 生成方式：从 v20 的库里 select sqlite_master 原样导出（含列上的注释），
-- 不是手写的，所以跟实际库逐字一致。
--
-- 外键由 Store.Configure 在连接上开（PRAGMA 在事务里是空操作，写在这里没用）；迁移期间
-- MigrationRunner 临时关闭，完成后开回并跑 foreign_key_check。


-- ---------- table: appmap_categories ----------
CREATE TABLE appmap_categories (
  idx  INTEGER PRIMARY KEY,      -- 顺序即类别下标，第一项固定「非应用目录」
  name TEXT NOT NULL UNIQUE
);

-- ---------- table: appmap_rules ----------
CREATE TABLE appmap_rules (
  volume     TEXT    NOT NULL,   -- 'C' / 'D'；'*' 留给全卷共享（目前没有这种规则）
  key        TEXT    NOT NULL,   -- 归一化后的 path 或 pattern（小写 + 去尾反斜杠）
  is_pattern INTEGER NOT NULL,   -- 0 = 精确路径，1 = glob
  seq        INTEGER NOT NULL,   -- 同卷内的书写顺序。pattern 是「第一个命中生效」，顺序会改变结果
  form       TEXT    NOT NULL,   -- app | wide | nonapp
  app        TEXT,
  cat        TEXT,
  note       TEXT,
  updated_at TEXT    NOT NULL,
  PRIMARY KEY (volume, key, is_pattern)
);

-- ---------- table: attr_set ----------
CREATE TABLE attr_set (
  id         INTEGER PRIMARY KEY,
  rules_rev  TEXT    NOT NULL,   -- 规则表指纹：条数 + 最大 updated_at + 分类数
  created_at TEXT    NOT NULL
);

-- ---------- table: dir_attr ----------
CREATE TABLE dir_attr (
  snapshot_id INTEGER NOT NULL,
  dir_id      INTEGER NOT NULL,
  app_ref     INTEGER,     -- NULL = 无应用（跟原来的 app_id IS NULL 同义）
  cat_ref     INTEGER,
  form_ref    INTEGER,
  conf_ref    INTEGER,
  PRIMARY KEY (snapshot_id, dir_id)
) WITHOUT ROWID;

-- ---------- table: dir_attr_base ----------
CREATE TABLE dir_attr_base (
  set_id   INTEGER NOT NULL,
  dir_id   INTEGER NOT NULL,
  app_ref  INTEGER,
  cat_ref  INTEGER,
  form_ref INTEGER,
  conf_ref INTEGER,
  PRIMARY KEY (set_id, dir_id)
) WITHOUT ROWID;

-- ---------- table: dir_attr_dict ----------
CREATE TABLE dir_attr_dict (
  kind INTEGER NOT NULL,   -- 1 应用 / 2 类别 / 3 形态 / 4 置信度
  id   INTEGER NOT NULL,
  name TEXT    NOT NULL,
  PRIMARY KEY (kind, id)
);

-- ---------- table: dir_metrics ----------
CREATE TABLE dir_metrics (
  row_id      INTEGER PRIMARY KEY,
  snapshot_id INTEGER NOT NULL REFERENCES snapshots(id),
  dir_id      INTEGER NOT NULL REFERENCES dirs(id),
  alloc       INTEGER NOT NULL,
  link        INTEGER NOT NULL,
  self_alloc  INTEGER NOT NULL,
  file_count  INTEGER NOT NULL,
  cloud_count INTEGER NOT NULL,
  delta       INTEGER,
  child_dirs  INTEGER,
  child_alloc INTEGER
, size INTEGER, denied INTEGER, own_link INTEGER, own_files INTEGER, own_cloud INTEGER, own_delta INTEGER);

-- ---------- table: dirs ----------
CREATE TABLE "dirs" (
  id        INTEGER PRIMARY KEY,
  path      TEXT    NOT NULL,
  path_hash INTEGER,
  parent_id INTEGER,
  depth     INTEGER NOT NULL
);

-- ---------- table: elevation_delta ----------
CREATE TABLE elevation_delta (
  snapshot_id INTEGER NOT NULL REFERENCES snapshots(id),
  bucket      TEXT    NOT NULL,   -- restore_point | service_profile | protected_system | other_user | residual
  bytes       INTEGER NOT NULL,
  dirs        INTEGER NOT NULL,
  err_tag     TEXT
);

-- ---------- table: hardlinks ----------
CREATE TABLE hardlinks (
  snapshot_id INTEGER NOT NULL,
  file_id     INTEGER NOT NULL,
  owner_path  TEXT NOT NULL,
  link_path   TEXT NOT NULL,
  alloc       INTEGER NOT NULL,
  PRIMARY KEY (snapshot_id, file_id, link_path)
) WITHOUT ROWID;

-- ---------- table: pending_items ----------
CREATE TABLE "pending_items" (
  path        TEXT PRIMARY KEY,
  path_raw    TEXT NOT NULL,
  alloc       INTEGER NOT NULL,
  raw_alloc   INTEGER NOT NULL,
  own_alloc   INTEGER NOT NULL,
  files       INTEGER NOT NULL,
  guess_cat   TEXT NOT NULL,
  sub_cat     TEXT NOT NULL,
  wide_parent TEXT NOT NULL,
  reason      TEXT NOT NULL,
  form        TEXT,
  app         TEXT,
  cat         TEXT,
  note        TEXT,
  seen_at     TEXT NOT NULL
);

-- ---------- table: reconciliation_runs ----------
CREATE TABLE reconciliation_runs (
  id           INTEGER PRIMARY KEY,
  snapshot_id  INTEGER NOT NULL REFERENCES snapshots(id),
  scope        TEXT    NOT NULL,   -- sample | full
  coverage_pct REAL,
  diff_bytes   INTEGER NOT NULL,
  dirs_checked INTEGER NOT NULL,
  diff_dirs    INTEGER NOT NULL,
  excluded_dirs  INTEGER,
  excluded_bytes INTEGER,
  stale_dirs     INTEGER,
  mode          TEXT,
  started_at   TEXT    NOT NULL,
  finished_at  TEXT
);

-- ---------- table: review_calls ----------
CREATE TABLE review_calls (
  session_id TEXT    NOT NULL,
  seq        INTEGER NOT NULL,   -- 会话内顺序，从 1 开始
  at         TEXT    NOT NULL,   -- ISO 8601，本地时区
  tool       TEXT    NOT NULL,
  args       TEXT    NOT NULL,   -- 原始参数 JSON（模型给什么记什么）
  ok         INTEGER NOT NULL,   -- 0 = 被拒 / 出错 / 超预算
  bytes      INTEGER NOT NULL,   -- 返回体字节数（截断后）
  ms         INTEGER NOT NULL,
  note       TEXT    NOT NULL,
  PRIMARY KEY (session_id, seq)
) WITHOUT ROWID;

-- ---------- table: schema_version ----------
CREATE TABLE schema_version (
  version     INTEGER PRIMARY KEY,
  applied_at  TEXT NOT NULL,
  description TEXT NOT NULL
);

-- ---------- table: snapshots ----------
CREATE TABLE snapshots (
  id          INTEGER PRIMARY KEY,
  started_at  TEXT NOT NULL,
  finished_at TEXT,
  root        TEXT NOT NULL,
  mode        TEXT NOT NULL,   -- elevated | degraded
  engine      TEXT NOT NULL,   -- ntquery | mft
  concurrency INTEGER,
  engine_rev  TEXT,
  status      TEXT NOT NULL,   -- running | done | cancelled | failed
  duration_ms INTEGER,
  totals_json TEXT NOT NULL
, raw_json TEXT, attr_set_id INTEGER, note TEXT NOT NULL DEFAULT '');

-- ---------- index: idx_appmap_rules_volume ----------
CREATE INDEX idx_appmap_rules_volume ON appmap_rules(volume);

-- ---------- index: idx_dirs_hash ----------
CREATE INDEX idx_dirs_hash ON dirs(path_hash);

-- ---------- index: idx_dirs_parent ----------
CREATE INDEX idx_dirs_parent ON dirs(parent_id);

-- ---------- index: idx_elev_snap ----------
CREATE INDEX idx_elev_snap ON elevation_delta(snapshot_id);

-- ---------- index: idx_metrics_dir ----------
CREATE INDEX idx_metrics_dir  ON dir_metrics(dir_id, snapshot_id);

-- ---------- index: idx_metrics_snap ----------
CREATE INDEX idx_metrics_snap ON dir_metrics(snapshot_id);

-- ---------- index: idx_recon_snap ----------
CREATE INDEX idx_recon_snap ON reconciliation_runs(snapshot_id, started_at DESC);

-- ---------- index: idx_snapshots_root_mode ----------
CREATE INDEX idx_snapshots_root_mode ON snapshots(root, mode, started_at DESC);

-- ---------- index: idx_snapshots_time ----------
CREATE INDEX idx_snapshots_time ON snapshots(started_at DESC);

-- ---------- index: ix_review_calls_at ----------
CREATE INDEX ix_review_calls_at ON review_calls(at);

-- ---------- index: ux_dir_attr_dict_name ----------
CREATE UNIQUE INDEX ux_dir_attr_dict_name ON dir_attr_dict(kind, name);

-- ---------- view: dir_attribution ----------
CREATE VIEW dir_attribution AS
SELECT s.id AS snapshot_id,
       m.dir_id AS dir_id,
       pa.name AS app_id,
       pc.name AS category_id,
       pf.name AS form,
       pk.name AS confidence
  FROM snapshots s
  JOIN dir_metrics m ON m.snapshot_id = s.id
  LEFT JOIN dir_attr_base b ON b.set_id = s.attr_set_id AND b.dir_id = m.dir_id
  LEFT JOIN dir_attr o      ON o.snapshot_id = s.id     AND o.dir_id = m.dir_id
  LEFT JOIN dir_attr_dict pa ON pa.kind = 1 AND pa.id = COALESCE(o.app_ref, b.app_ref)
  LEFT JOIN dir_attr_dict pc ON pc.kind = 2 AND pc.id = COALESCE(o.cat_ref, b.cat_ref)
  LEFT JOIN dir_attr_dict pf ON pf.kind = 3 AND pf.id = COALESCE(o.form_ref, b.form_ref)
  LEFT JOIN dir_attr_dict pk ON pk.kind = 4 AND pk.id = COALESCE(o.conf_ref, b.conf_ref)
 WHERE o.dir_id IS NOT NULL OR b.dir_id IS NOT NULL;
