#!/usr/bin/env node
// cmp_snapshots.js —— 迁移对账（ADR-002 不变量 5）
//
// 从 ndjson 原始 7 元素目录行**独立重推导** dir_metrics，与 `dwcli store dump` 的导出逐目录比对。
// 关键：这里不调用迁移器任何代码，而是用另一种语言（JS）重新实现一遍派生逻辑，
// 所以「两边一致」是真的一致，不是同一段代码自证。
//
// 原始 7 元素（与 build.ps1 一致）：
//   [0]path [1]size(逻辑大小) [2]alloc(含硬链接) [3]files(子树) [4]cloud(子树) [5]denied [6]link
// 派生：
//   dedup     = alloc - link
//   childAlloc= Σ 直接子目录 dedup
//   selfAlloc = dedup - childAlloc（clamp ≥0）
//   恒等式    alloc == self_alloc + child_alloc
//
// 用法：node cmp_snapshots.js --ndjson <snapshots.ndjson> --dump <dump.tsv>

'use strict';
const fs = require('fs');

function parseArgs() {
  const a = {};
  for (let i = 2; i < process.argv.length; i++) {
    if (process.argv[i] === '--ndjson') a.ndjson = process.argv[++i];
    else if (process.argv[i] === '--dump') a.dump = process.argv[++i];
  }
  if (!a.ndjson || !a.dump) {
    console.error('用法: node cmp_snapshots.js --ndjson <snapshots.ndjson> --dump <dump.tsv>');
    process.exit(2);
  }
  return a;
}

function parentOf(path) {
  if (path.length <= 3) return null;
  const slash = path.lastIndexOf('\\');
  if (slash === 2) return path.slice(0, 3);
  if (slash > 2) return path.slice(0, slash);
  return null;
}

// 从原始 dirs 独立重推导：返回 Map<path, 派生指标>。
function deriveDirs(dirs) {
  const byPath = new Map();
  const childAlloc = new Map();
  const childDirs = new Map();

  for (const d of dirs) {
    const path = d[0], size = d[1], allocRaw = d[2], files = d[3], cloud = d[4], denied = d[5], link = d[6];
    const dedup = allocRaw - link;
    byPath.set(path, { size, dedup, link, files, cloud, denied });

    const parent = parentOf(path);
    if (parent !== null && byPath.has(parent)) {
      childAlloc.set(parent, (childAlloc.get(parent) || 0) + dedup);
      childDirs.set(parent, (childDirs.get(parent) || 0) + 1);
    }
  }

  const out = new Map();
  for (const [path, rec] of byPath) {
    const childSum = childAlloc.get(path) || 0;
    let self = rec.dedup - childSum;
    if (self < 0) self = 0;
    out.set(path, {
      alloc: rec.dedup,
      link: rec.link,
      selfAlloc: self,
      files: rec.files,
      cloud: rec.cloud,
      childDirs: childDirs.get(path) || 0,
      childAlloc: childSum,
      size: rec.size,
      denied: rec.denied,
    });
  }
  return out;
}

function main() {
  const args = parseArgs();
  const ndjsonLines = fs.readFileSync(args.ndjson, 'utf8').split('\n').filter((l) => l.length > 0);
  const dumpLines = fs.readFileSync(args.dump, 'utf8').split('\n').filter((l) => l.length > 0);

  // dump 列：snapshot_id, path, alloc, link, self_alloc, file_count, cloud_count, delta, child_dirs, child_alloc, size, denied
  const dbBySnap = new Map();
  for (const line of dumpLines) {
    const cols = line.split('\t');
    if (cols.length < 12) continue;
    const snap = Number(cols[0]);
    if (!dbBySnap.has(snap)) dbBySnap.set(snap, new Map());
    dbBySnap.get(snap).set(cols[1], {
      alloc: Number(cols[2]),
      link: Number(cols[3]),
      selfAlloc: Number(cols[4]),
      files: Number(cols[5]),
      cloud: Number(cols[6]),
      delta: cols[7] === '' ? null : Number(cols[7]),
      childDirs: Number(cols[8]),
      childAlloc: Number(cols[9]),
      size: Number(cols[10]),
      denied: Number(cols[11]),
    });
  }

  const fields = ['alloc', 'link', 'selfAlloc', 'files', 'cloud', 'childDirs', 'childAlloc', 'size', 'denied'];
  let totalDirs = 0;
  let diffDirs = 0;
  let identityViolations = 0;

  ndjsonLines.forEach((line, idx) => {
    const snap = idx + 1; // 迁移按行序灌入，snapshot_id = 行号 + 1
    const doc = JSON.parse(line);
    const derived = deriveDirs(doc.dirs);
    const db = dbBySnap.get(snap);
    if (!db) {
      console.error(`snapshot ${snap} 在 dump 里缺失`);
      diffDirs++;
      return;
    }

    for (const [path, exp] of derived) {
      totalDirs++;
      const got = db.get(path);
      if (!got) {
        diffDirs++;
        if (diffDirs <= 5) console.error(`  [${snap}] 缺目录: ${path}`);
        continue;
      }
      for (const f of fields) {
        if (exp[f] !== got[f]) {
          diffDirs++;
          if (diffDirs <= 10) console.error(`  [${snap}] ${path} ${f}: ndjson=${exp[f]} db=${got[f]}`);
          break;
        }
      }
      if (got.alloc !== got.selfAlloc + got.childAlloc) {
        identityViolations++;
        if (identityViolations <= 5)
          console.error(`  [${snap}] 恒等式违反: ${path} alloc=${got.alloc} self=${got.selfAlloc} child=${got.childAlloc}`);
      }
    }

    for (const path of db.keys()) {
      if (!derived.has(path)) {
        diffDirs++;
        if (diffDirs <= 5) console.error(`  [${snap}] 多余目录: ${path}`);
      }
    }
  });

  console.log(`快照数       = ${ndjsonLines.length}`);
  console.log(`比对目录     = ${totalDirs}`);
  console.log(`字段差异目录 = ${diffDirs}`);
  console.log(`恒等式违反   = ${identityViolations}`);
  const ok = diffDirs === 0 && identityViolations === 0;
  console.log(ok ? 'RESULT: RECONCILE_OK' : 'RESULT: FAIL');
  process.exit(ok ? 0 : 1);
}

main();
