-- 021: 首扫自动归类 —— 规则来源 + 待复核的判定依据
--
-- source：这条规则是谁写的。'manual' = 人确认 / 编辑过，'auto' = 首扫自动归类落的。
--   默认 'manual' 正好表达「历史上都是人确认的」，不需要回填。只给自动归档页和撤销用，
--   **不参与任何判定**。
--
-- 后面四列都是「自动归类按阈值判」需要的依据。SPEC 原文只写了 confidence 一列，
-- 但 FR-1 的 app 档判据是 `conf >= 88 && !CatInferred && !NameReview`，而这三项
-- 当时只活在给人看的 note 文本里（"[conf 96 · 卸载项/精确]"）和内存中的候选对象上。
-- 从 note 里解析等于把判据绑在标点上；不带出来就只能重跑一遍推导。
--
--   confidence   推导给的置信度（0 = 没有候选）
--   cand_pattern 候选的通配规则（空串 = 精确路径）。AppX 层产的是 pattern，
--                pending 表的 path 是样本目录 —— 不存这个，自动归类只能给单个包建精确规则
--   cat_inferred 类别是推断出来的（候选没给出确定类别，按名字猜的）
--   name_review  名称有真冲突（快捷方式名与卸载项名互不包含），需要人看一眼
--
-- 只加列，不改既有行语义，也不加表 —— 自动归档不是独立实体，就是一条规则加个来源标记。
-- schema 单向（ADR-002）：旧版客户端读到 v21 会拒绝启动。

ALTER TABLE appmap_rules ADD COLUMN source TEXT NOT NULL DEFAULT 'manual';

ALTER TABLE pending_items ADD COLUMN confidence INTEGER NOT NULL DEFAULT 0;
ALTER TABLE pending_items ADD COLUMN cand_pattern TEXT NOT NULL DEFAULT '';
ALTER TABLE pending_items ADD COLUMN cat_inferred INTEGER NOT NULL DEFAULT 0;
ALTER TABLE pending_items ADD COLUMN name_review INTEGER NOT NULL DEFAULT 0;
