-- 024: 快照备注（snapshots.note）
--
-- 用户给某份快照写一句说明（例如「安装某某软件前」），跟随快照行存在 snapshots 表，
-- 不另建表、不写独立文件；空串 = 没有备注。快照整行删掉时备注随行消失，不需要额外清理。
-- 老库升级后历史快照自动为空串（不回填、不改既有数据）。
-- 新库 schema.sql 同步含该列，MigrationRunner 对已存在的列会跳过这条 ADD COLUMN。
--
-- schema 单向（ADR-002）：旧版客户端读到 v24 会拒绝启动。

ALTER TABLE snapshots ADD COLUMN note TEXT NOT NULL DEFAULT '';
