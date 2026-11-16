#!/usr/bin/env python3
"""verify_attribution.py —— build 步骤的归属写库对账（Python 重读 PS 快照，不复用 C#）。

输入：
  --snapshot <2026-10-28_1202.js>   PS 侧 build 产物（latest.dirs 含 appIdx/catIdx + apps/cats）
  --attribution <build-attribution.tsv>  dwcli store dump-attribution 的输出（6 列）

对比：逐目录 app_id（= apps[appIdx] 名字）/ category_id（= cats[catIdx] 名字）/ form（appIdx 三态）。
"""
import json, sys

def parse_snapshot(path):
    raw = open(path, encoding='utf-8').read()
    s = raw.index('{', raw.index('window.SNAP_DATA["'))
    return json.JSONDecoder().raw_decode(raw[s:])[0]['latest']

def main():
    args = {}
    i = 1
    while i < len(sys.argv):
        if sys.argv[i].startswith('--'):
            args[sys.argv[i]] = sys.argv[i+1]; i += 2
        else:
            i += 1

    lat = parse_snapshot(args['--snapshot'])
    apps = [a['n'] for a in lat['apps']]
    cats = [c['n'] for c in lat['cats']]

    exp = {}
    for d in lat['dirs']:
        p, ai, ci = d[0], d[6], d[7]
        exp[p] = (apps[ai] if ai >= 0 else '', cats[ci] if ci >= 0 else '', ai)

    got = {}
    for line in open(args['--attribution'], encoding='utf-8'):
        c = line.rstrip('\n').split('\t')
        if len(c) < 6: continue
        got[c[1]] = (c[2], c[3], c[4])

    ba = bc = bf = miss = 0
    from collections import Counter
    forms = Counter()
    for p, (ea, ec, ai) in exp.items():
        g = got.get(p)
        if g is None:
            miss += 1; continue
        ga, gc, gf = g
        if ga != ea: ba += 1
        if gc != ec: bc += 1
        wantf = 'app_cat' if ai >= 0 else ('wide' if ai == -2 else 'nonapp')
        if gf != wantf: bf += 1
        forms[gf] += 1

    print(f'目录数    = {len(exp)}')
    print(f'缺失      = {miss}')
    print(f'app 差异  = {ba}')
    print(f'cat 差异  = {bc}')
    print(f'form 差异 = {bf}')
    print(f'form 分布 = {dict(forms)}')
    ok = miss == 0 and ba == 0 and bc == 0 and bf == 0
    print('RESULT: ATTRIBUTION_OK' if ok else 'RESULT: FAIL')
    sys.exit(0 if ok else 1)

main()
