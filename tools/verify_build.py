#!/usr/bin/env python3
"""verify_build.py —— build 步骤的独立对账（Python 重推导，不复用 C# 迁移器/构建代码）。

输入：
  --ndjson <snapshots.ndjson>   原始 7 元素目录行
  --dump <build-dump.tsv>       dwcli store dump 的输出（16 列）
  --cur <行号>                  本次快照在 ndjson 里的行号（0 起）
  --prev <行号>                 上一次快照行号（算 delta；不传则 delta 全 NULL）

对比 13 字段：alloc/link/self_alloc/file_count/cloud_count/child_dirs/child_alloc/size/denied
             + own_link/own_files/own_cloud/own_delta + 恒等式 alloc==self_alloc+child_alloc。
"""
import json, sys

def parent_of(p):
    if len(p) <= 3: return None
    s = p.rfind('\\')
    if s == 2: return p[:3]
    if s > 2: return p[:s]
    return None

def derive(dirs, before):
    by = {}
    child = {}  # path -> [alloc, link, files, cloud, delta]
    for d in dirs:
        path, size, alloc_raw, files, cloud, denied, link = d[0], d[1], d[2], d[3], d[4], d[5], d[6]
        dedup = alloc_raw - link
        delta = (dedup - before.get(path, 0)) if before is not None else None
        by[path] = dict(size=size, dedup=dedup, link=link, files=files, cloud=cloud, denied=denied, delta=delta)
        par = parent_of(path)
        if par is not None and par in by:
            c = child.setdefault(par, [0, 0, 0, 0, 0])
            c[0] += dedup
            c[1] += link
            c[2] += files
            c[3] += cloud
            if delta is not None:
                c[4] += delta

    out = {}
    for path, r in by.items():
        ca, cl, cf, cc, cd = child.get(path, [0, 0, 0, 0, 0])
        self_alloc = r['dedup'] - ca
        if self_alloc < 0: self_alloc = 0
        out[path] = dict(
            alloc=r['dedup'], link=r['link'], self_alloc=self_alloc,
            files=r['files'], cloud=r['cloud'], size=r['size'], denied=r['denied'],
            child_dirs=len([1 for dd in dirs if parent_of(dd[0]) == path]),
            child_alloc=ca,
            own_link=r['link'] - cl,
            own_files=r['files'] - cf,
            own_cloud=r['cloud'] - cc,
            own_delta=(r['delta'] - cd) if r['delta'] is not None else None)
    return out

def main():
    args = {}
    i = 1
    while i < len(sys.argv):
        if sys.argv[i].startswith('--'):
            args[sys.argv[i]] = sys.argv[i+1]; i += 2
        else:
            i += 1
    ndjson_lines = [l for l in open(args['--ndjson'], encoding='utf-8') if l.strip()]
    cur_idx = int(args['--cur'])
    prev_idx = int(args.get('--prev', -1))

    cur_dirs = json.loads(ndjson_lines[cur_idx])['dirs']
    before = None
    if prev_idx >= 0:
        prev_dirs = json.loads(ndjson_lines[prev_idx])['dirs']
        before = {d[0]: d[2] - d[6] for d in prev_dirs}
    derived = derive(cur_dirs, before)

    # dump 列（16）：snapshot_id, path, alloc, link, self_alloc, file_count, cloud_count, delta, child_dirs, child_alloc, size, denied, own_link, own_files, own_cloud, own_delta
    db = {}
    for line in open(args['--dump'], encoding='utf-8'):
        c = line.rstrip('\n').split('\t')
        if len(c) < 16: continue
        db[c[1]] = dict(
            alloc=int(c[2]), link=int(c[3]), self_alloc=int(c[4]), files=int(c[5]),
            cloud=int(c[6]), delta=int(c[7]), child_dirs=int(c[8]), child_alloc=int(c[9]),
            size=int(c[10]), denied=int(c[11]), own_link=int(c[12]), own_files=int(c[13]),
            own_cloud=int(c[14]), own_delta=int(c[15]))

    fields = ['alloc','link','self_alloc','files','cloud','child_dirs','child_alloc','size','denied',
              'own_link','own_files','own_cloud']
    total = 0; diff = 0; ident = 0; ddiff = 0
    for path, exp in derived.items():
        total += 1
        got = db.get(path)
        if got is None:
            diff += 1
            if diff <= 5: print(f'  缺目录: {path}')
            continue
        for f in fields:
            if exp[f] != got[f]:
                diff += 1
                if diff <= 12: print(f'  {path} {f}: 期望={exp[f]} 库={got[f]}')
                break
        if got['alloc'] != got['self_alloc'] + got['child_alloc']:
            ident += 1
            if ident <= 5: print(f'  恒等式违反: {path}')
        # own_delta 单独比（可空）
        if before is not None and exp['own_delta'] != got['own_delta']:
            ddiff += 1
            if ddiff <= 10: print(f'  {path} own_delta: 期望={exp["own_delta"]} 库={got["own_delta"]}')

    print(f'目录数     = {total}')
    print(f'字段差异   = {diff}')
    print(f'恒等式违反 = {ident}')
    print(f'own_delta 差异 = {ddiff}')
    ok = diff == 0 and ident == 0 and ddiff == 0
    print('RESULT: BUILD_VERIFY_OK' if ok else 'RESULT: FAIL')
    sys.exit(0 if ok else 1)

main()
