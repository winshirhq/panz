#!/usr/bin/env node
// peek_db.js —— panz.db 只读体检
//
// 用途：手上只有一份别人的 panz.db（本地拷来的、或共享目录里的），不启动客户端，
// 直接回答：这份库是什么版本、里面有几份快照、快照的规模、规则表是什么状态、
// 时间字段自不自洽。
//
// 为什么要先复制再打开：
//   panz.db 是 WAL 库，WAL 依赖 -shm 共享内存，SQLite 明确不支持网络文件系统上的多主机访问。
//   直接 new DatabaseSync('\\HOST\share\panz.db', {readOnly:true}) 会拿到
//   "unable to open database file"（同机不同进程也不行，副本才是唯一稳的路）。
//   所以本地库无 -wal 时直开、否则一律复制到 %TEMP% 再开（--no-copy 可强制直开，仅供实验）。
//
// 只读保证：open 一律 readOnly，且不开任何写事务；副本用完即删（--keep 保留）。
//
// 用法：
//   node tools/peek_db.js --db \\LEEVEC\Panz\panz.db
//   node tools/peek_db.js --db <数据目录>            // 目录会自动接 panz.db
//   node tools/peek_db.js --db panz.db --json       // 机器可读
//   node tools/peek_db.js --db panz.db --keep       // 保留临时副本
//
// 退出码：0 正常 / 1 完整性检查失败 / 2 参数错 / 3 打不开

'use strict';

const fs = require('fs');
const os = require('os');
const path = require('path');
const crypto = require('crypto');

// node:sqlite 在 Node 22.x 需要 --experimental-sqlite。缺开关就带开关重启自己一次，
// 免得每个调用方都记这个参数。
function loadSqlite() {
  try {
    return require('node:sqlite');
  } catch (e) {
    if (!process.execArgv.includes('--experimental-sqlite')) {
      const { spawnSync } = require('child_process');
      const r = spawnSync(process.execPath, ['--experimental-sqlite', __filename, ...process.argv.slice(2)], {
        stdio: 'inherit',
      });
      process.exit(r.status === null ? 3 : r.status);
    }
    console.error(`需要 Node >= 22.5 的 node:sqlite（当前 ${process.version}）：${e.message}`);
    process.exit(3);
  }
}

function parseArgs() {
  const a = { json: false, keep: false, copy: true, forceCopy: false };
  for (let i = 2; i < process.argv.length; i++) {
    const k = process.argv[i];
    if (k === '--db') a.db = process.argv[++i];
    else if (k === '--json') a.json = true;
    else if (k === '--keep') a.keep = true;
    else if (k === '--copy') a.forceCopy = true;
    else if (k === '--no-copy') a.copy = false;
    else if (!a.db) a.db = k;
  }
  if (!a.db) {
    console.error('用法: node tools/peek_db.js --db <panz.db 或数据目录> [--json] [--keep] [--copy] [--no-copy]');
    process.exit(2);
  }
  return a;
}

const fmtBytes = (n) => {
  if (n === null || n === undefined || Number.isNaN(n)) return '—';
  const u = ['B', 'KB', 'MB', 'GB', 'TB'];
  let v = Number(n);
  let i = 0;
  while (Math.abs(v) >= 1024 && i < u.length - 1) {
    v /= 1024;
    i++;
  }
  return `${v.toFixed(i === 0 ? 0 : 1)} ${u[i]}`;
};

const fmtMs = (ms) => {
  if (ms === null || ms === undefined) return '—';
  const s = Number(ms) / 1000;
  if (s < 1) return `${ms} ms`;
  if (s < 60) return `${s.toFixed(1)} s`;
  const m = Math.floor(s / 60);
  return `${m} min ${(s - m * 60).toFixed(0)} s`;
};

// 「2026-12-03T16:26:20.4609247+00:00」→ 本地时间，用于人读
function fmtStamp(s) {
  if (!s) return '—';
  const d = new Date(s);
  if (Number.isNaN(d.getTime())) return s;
  const p = (n) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
}

function md5Of(file) {
  const h = crypto.createHash('md5');
  h.update(fs.readFileSync(file));
  return h.digest('hex');
}

function main() {
  const args = parseArgs();
  const { DatabaseSync } = loadSqlite();

  // 传目录就接 panz.db，省得每次记文件名
  let src = path.resolve(args.db);
  if (fs.existsSync(src) && fs.statSync(src).isDirectory()) src = path.join(src, 'panz.db');
  if (!fs.existsSync(src)) {
    console.error(`找不到文件: ${src}`);
    process.exit(3);
  }

  const isUnc = /^[\\/]{2}/.test(src);
  const walPath = src + '-wal';
  const shmPath = src + '-shm';
  const hasWal = fs.existsSync(walPath);

  // 直读只在「本地 + 没有 -wal」时才成立；其余一律复制。
  // --copy 强制复制：本地库正被客户端写着时，想拿一份不会被锁打扰的副本。
  const mustCopy = args.copy && (isUnc || hasWal || args.forceCopy);
  let workDir = null;
  let target = src;
  const sidecars = [];

  if (mustCopy) {
    workDir = path.join(os.tmpdir(), `panz-dbpeek-${Date.now()}`);
    fs.mkdirSync(workDir, { recursive: true });
    target = path.join(workDir, 'panz.db');
    // -wal / -shm 必须跟着一起走：只拷主文件会丢掉最近未 checkpoint 的事务。
    for (const f of [src, walPath, shmPath]) {
      if (!fs.existsSync(f)) continue;
      fs.copyFileSync(f, path.join(workDir, path.basename(f)));
      sidecars.push(path.basename(f));
    }
  }

  const out = {
    source: src,
    isUnc,
    copied: mustCopy,
    workDir,
    sidecars,
    sizeBytes: fs.statSync(src).size,
    modifiedAt: fs.statSync(src).mtime.toISOString(),
    md5: null,
    quickCheck: null,
    userVersion: null,
    schemaVersion: [],
    snapshots: [],
    totals: null,
    rules: [],
    categories: [],
    pending: null,
    metrics: null,
    timeChecks: [],
  };

  let db;
  try {
    db = new DatabaseSync(target, { readOnly: true });
    out.md5 = md5Of(target);
    out.quickCheck = db.prepare('PRAGMA quick_check').all().map((r) => r.quick_check).join(';');
    out.userVersion = db.prepare('PRAGMA user_version').get().user_version;
    out.journalMode = db.prepare('PRAGMA journal_mode').get().journal_mode;

    out.schemaVersion = db
      .prepare('SELECT version, applied_at, description FROM schema_version ORDER BY version')
      .all();

    out.categories = db.prepare('SELECT idx, name FROM appmap_categories ORDER BY idx').all();
    out.rules = db.prepare('SELECT volume, form, COUNT(*) n FROM appmap_rules GROUP BY volume, form ORDER BY volume, form').all();

    try {
      out.pending = db.prepare('SELECT COUNT(*) n, SUM(alloc) bytes FROM pending_items').get();
    } catch (e) {
      out.pending = { note: 'pending_items 读取失败: ' + e.message };
    }

    try {
      const dirs = db.prepare('SELECT COUNT(*) n FROM dirs').get().n;
      const m = db.prepare('SELECT COUNT(*) n FROM dir_metrics').get().n;
      out.metrics = { dirs, metricRows: m };
    } catch (e) {
      out.metrics = { note: '目录表读取失败: ' + e.message };
    }

    const snaps = db.prepare(
      'SELECT id, started_at, finished_at, root, mode, engine, status, duration_ms, totals_json FROM snapshots ORDER BY id'
    ).all();

    for (const s of snaps) {
      let t = null;
      try {
        t = JSON.parse(s.totals_json || 'null');
      } catch (e) {
        t = null;
      }
      const startedMs = s.started_at ? Date.parse(s.started_at) : NaN;
      const finishedMs = s.finished_at ? Date.parse(s.finished_at) : NaN;
      const spanMs = Number.isFinite(startedMs) && Number.isFinite(finishedMs) ? finishedMs - startedMs : null;
      const durationMs = s.duration_ms === null || s.duration_ms === undefined ? null : Number(s.duration_ms);
      const scanSec = t && typeof t.scanSec === 'number' ? t.scanSec : null;

      out.snapshots.push({
        id: s.id,
        startedAt: s.started_at,
        finishedAt: s.finished_at,
        spanMs,
        durationMs,
        scanSec,
        root: s.root,
        mode: s.mode,
        engine: s.engine,
        status: s.status,
        totals: t,
      });

      // 时间自检：库里的 started_at 与 duration_ms 是不是同一条时间线上。
      // BuildStep 现状：started_at 在 INSERT（扫描结束后、build 开始时）取 UtcNow，
      // duration_ms 只包住扫描枚举那一段 —— 于是 duration 覆盖的是 started_at 之前的时间，
      // finished−started 只剩 build 的几秒。
      const checks = [];
      if (s.status === 'running') checks.push('status=running（未收尾，finished_at 为空是正常的）');
      if (durationMs !== null && spanMs !== null) {
        const gap = durationMs - spanMs;
        if (gap > 5000) {
          checks.push(
            `duration_ms(${fmtMs(durationMs)}) 比 finished−started(${fmtMs(spanMs)}) 多 ${fmtMs(gap)}：` +
              'started_at 记的是 build 开始的时刻，不是扫描开始'
          );
        }
        if (spanMs > durationMs + 5000) {
          checks.push(`finished−started(${fmtMs(spanMs)}) 明显大于 duration_ms(${fmtMs(durationMs)})：build 与扫描之外还有别的时间花掉了`);
        }
      }
      if (durationMs === 0 || durationMs === null) checks.push('duration_ms 没有值（老库或 0 口径）');
      if (scanSec === null) checks.push('totals.scanSec 缺字段');
      else if (durationMs !== null && Math.round(scanSec * 1000) !== durationMs) {
        checks.push(`totals.scanSec(${scanSec}s) 与 duration_ms(${fmtMs(durationMs)}) 不一致`);
      }
      out.timeChecks.push({ id: s.id, issues: checks });
    }
  } catch (e) {
    console.error(`打不开数据库: ${target}\n${e.message}`);
    if (workDir && !args.keep) fs.rmSync(workDir, { recursive: true, force: true });
    process.exit(3);
  }

  db.close();

  if (args.json) {
    process.stdout.write(JSON.stringify(out, null, 2) + '\n');
  } else {
    printReport(out, args);
  }

  const bad = out.quickCheck !== 'ok';
  if (workDir && !args.keep) fs.rmSync(workDir, { recursive: true, force: true });
  process.exit(bad ? 1 : 0);
}

function printReport(o, args) {
  const L = [];
  const kv = (k, v) => L.push(`  ${k.padEnd(12)} ${v}`);

  L.push('文件');
  kv('路径', o.source);
  kv('大小', `${o.sizeBytes.toLocaleString()} B (${fmtBytes(o.sizeBytes)})`);
  kv('修改时间', fmtStamp(o.modifiedAt));
  kv('MD5', o.md5);
  if (o.copied) {
    kv('读取方式', `已复制到 ${o.workDir}（${o.sidecars.join(' + ')}）`);
    if (o.isUnc) L.push('               └ 网络路径 + WAL 不能直读，副本是唯一可靠的路');
  } else {
    kv('读取方式', '本地直读（无 -wal 旁路文件）');
  }
  kv('完整性', o.quickCheck === 'ok' ? 'quick_check ok' : `quick_check ${o.quickCheck}`);
  kv('journal', o.journalMode);
  kv('user_version', o.userVersion);
  const last = o.schemaVersion[o.schemaVersion.length - 1];
  kv('schema', last ? `${last.version} / ${last.description}` : '—');

  L.push('');
  L.push(`快照（${o.snapshots.length} 份）`);
  if (o.snapshots.length === 0) L.push('  （空）');
  for (const s of o.snapshots) {
    L.push(`  #${s.id}  ${fmtStamp(s.startedAt)} → ${s.finishedAt ? fmtStamp(s.finishedAt) : '未收尾'}  [${s.status}]`);
    L.push(
      `       ${s.root}  ${s.mode}/${s.engine}  墙钟 ${fmtMs(s.spanMs)}  duration ${fmtMs(s.durationMs)}` +
        `  scanSec ${s.scanSec === null ? '—' : s.scanSec + 's'}`
    );
    const t = s.totals;
    if (t) {
      L.push(
        `       目录 ${Number(t.dirCount || 0).toLocaleString()} / 文件 ${Number(t.fileCount || 0).toLocaleString()}` +
          ` / 去重占用 ${fmtBytes(t.dirAlloc)} / 卷 ${fmtBytes(t.total)} 已用 ${fmtBytes(t.used)} 可用 ${fmtBytes(t.avail)}`
      );
      const extras = [];
      if (t.deniedCount !== undefined) extras.push(`读不到 ${t.deniedCount} 目录`);
      if (t.vssCount > 0) extras.push(`卷影 ${t.vssCount} 个 ${fmtBytes(t.vssUsed)}`);
      if (t.minKB) extras.push(`门槛 ${t.minKB} KB`);
      if (extras.length) L.push(`       ${extras.join(' · ')}`);
    }
    const issues = (o.timeChecks.find((c) => c.id === s.id) || {}).issues || [];
    for (const i of issues) L.push(`       WARN ${i}`);
  }

  L.push('');
  L.push('规则 / 归属');
  const ruleParts = o.rules.map((r) => `${r.volume} ${r.form} ${r.n}`);
  kv('规则', ruleParts.length ? ruleParts.join(' / ') : '（空）');
  kv('类别', `${o.categories.length} 个：${o.categories.map((c) => c.name).join('、')}`);
  if (o.pending && o.pending.n !== undefined) kv('待复核', `${o.pending.n} 条 / ${fmtBytes(o.pending.bytes || 0)}`);
  else if (o.pending) kv('待复核', o.pending.note);
  if (o.metrics && o.metrics.dirs !== undefined) kv('目录行', `${o.metrics.dirs.toLocaleString()}（指标 ${o.metrics.metricRows.toLocaleString()}）`);
  else if (o.metrics) kv('目录行', o.metrics.note);

  const warns = o.timeChecks.reduce((n, c) => n + c.issues.length, 0);
  L.push('');
  L.push(`RESULT: ${o.quickCheck !== 'ok' ? 'FAIL' : warns ? 'OK_WITH_WARNINGS' : 'OK'}`);

  console.log(L.join('\n'));
}

main();
