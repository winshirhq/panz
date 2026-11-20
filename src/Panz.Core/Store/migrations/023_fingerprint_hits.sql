-- 023: 指纹命中表 —— 「本卷哪些出厂指纹落到了目录上」
--
-- 规则页的「指纹库」那一栏原来每次打开都要读本卷最新快照的 8 万个目录路径、
-- 排序、再逐条比对（实测 192 ms）。但这件事**每次扫描的结果几乎一样**：
-- 指纹库是出厂知识，目录集合在两次扫描之间基本不变。所以算一次存下来。
--
-- 两个字段够了：
--   volume            卷分开算。同一条指纹可能在 C 和 D 都命中
--   key               指纹条目键（卷内相对，小写，可能带 *）—— **只存键**
--   last_snapshot_id  最近一次命中的快照。等于本卷最新快照 = 本次命中，否则是历史命中
--
-- **不存 form / app / cat / note / score 的副本**：那些是出厂知识，永远从当前
-- fingerprints.json 读。存副本的话，库改了 app 名或分类，页面会一直显示旧值；
-- 库删了条目，表里留一条查不到内容的孤儿。只存键，读的时候用当前库查，两个问题一起消失。
--
-- fingerprint_hits_meta 存「这份命中是照着哪一版库算的」（条目数 + 键的哈希）。
-- 对不上说明程序升级换了指纹库，那一次回退到实时算，等下次扫描重新回填。
--
-- 行数上限 = 指纹库条目数（278）× 卷数，不用担心膨胀。历史行不删：
-- 目录这次不在了，那条仍然是「这台机器上曾经有过的东西」，用户要看得见。
--
-- schema 单向（ADR-002）：旧版客户端读到 v23 会拒绝启动。

CREATE TABLE fingerprint_hits (
  volume           TEXT    NOT NULL,
  key              TEXT    NOT NULL,   -- 指纹条目键，小写，卷内相对
  last_snapshot_id INTEGER NOT NULL,
  last_seen_at     TEXT    NOT NULL,
  PRIMARY KEY (volume, key)
);

CREATE TABLE fingerprint_hits_meta (
  volume  TEXT NOT NULL PRIMARY KEY,
  lib_sig TEXT NOT NULL
);
