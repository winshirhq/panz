"""验证 dir_metrics.delta 的算法：delta 必须等于「本次 alloc − 同 root/mode/engine 的上一次 alloc」。

用法：python tools/check_delta.py <db> <prev_snap_id> <cur_snap_id>（从仓库根运行）

只做一件事：抽一批目录，手工算差值和落库的 delta 比对。不猜，不近似。
反斜杠用 chr(92) 拼 —— bash -> python -> SQL 三层转义会吃掉路径。
"""
import sqlite3
import sys

SEP = chr(92)
DB = sys.argv[1] if len(sys.argv) > 1 else "benchmark/smoke/panz.db"
PREV = int(sys.argv[2]) if len(sys.argv) > 2 else 2
CUR = int(sys.argv[3]) if len(sys.argv) > 3 else 3

con = sqlite3.connect(DB)
con.row_factory = sqlite3.Row

# 取相邻两个快照里都出现的目录，直接对账
q = """
select d.path, m.snapshot_id sid, m.alloc, m.delta
from dir_metrics m
join dirs d on d.id = m.dir_id
where m.snapshot_id in (?, ?)
order by d.path, m.snapshot_id
"""
rows = list(con.execute(q, (PREV, CUR)))

prev_alloc = {}
cur_rows = []
for r in rows:
    if r["sid"] == PREV:
        prev_alloc[r["path"]] = r["alloc"]
    else:
        cur_rows.append(r)

ok = bad = missing_prev = null_delta = 0
samples = []
for r in cur_rows:
    p = r["path"]
    if p not in prev_alloc:
        missing_prev += 1
        continue
    expected = r["alloc"] - prev_alloc[p]
    got = r["delta"]
    if got is None:
        null_delta += 1
        continue
    if expected == got:
        ok += 1
        if len(samples) < 5:
            samples.append((p, prev_alloc[p], r["alloc"], expected, got))
    else:
        bad += 1
        if len(samples) < 8:
            samples.append((p, prev_alloc[p], r["alloc"], expected, got))

for s in samples:
    print("  %-40s prev=%d cur=%d expect=%d db=%s" % s)

print("--- prev=snap%d cur=snap%d" % (PREV, CUR))
print("matched=%d mismatch=%d no_prev=%d delta_null=%d" % (ok, bad, missing_prev, null_delta))
print("VERDICT:", "OK" if bad == 0 else "MISMATCH")
