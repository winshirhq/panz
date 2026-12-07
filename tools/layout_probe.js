#!/usr/bin/env node
'use strict';

/* 快照列表「表头 vs 表体」列对齐探针。
 *
 * 为什么不启 Panz.exe：agent 环境里 GUI 进程会被安全策略 SIGTERM 掉（起得来、
 * 活不长、窗口留在屏幕上），拿不到任何数字。这里改用本机 Edge 的 headless 模式
 * 渲染真实样式，量列右边界。不读生产库，不写数据目录。
 *
 * 它守的是什么：表头和表体是两张 <table>，列宽只靠 table-layout:fixed 对齐。
 * fixed 布局按「第一行单元格」分列 —— 表体第一行是多权限组时的分组带
 * `<td colspan="4">`，跨列那格给不出宽度就把四列平分，写在 th:nth-child 上的
 * 列宽全部落空，表头与数字整列错开（2026-12-05「剩余可用」错位）。列宽必须
 * 落在 <col> 上。这类错位编译查不出、截图也可能像巧合对齐，只能量。
 *
 * CSS 与表结构都从 web/dashboard.html 现抽（不是手抄的副本），所以改了页面
 * 这里跟着变；只有表体的样本行是固定的，分组行必须在，否则触发不了这个 bug。
 *
 * 用法：
 *   node tools/layout_probe.js               # 校验，非零退出码 = 有列错位
 *   node tools/layout_probe.js --keep        # 保留生成的 html 便于肉眼看
 *   set MSEDGE_PATH=...                      # Edge 不在默认路径时指过去
 *
 * 退出码：0 对齐 / 1 列错位 / 2 环境问题（找不到 Edge、页面没跑完）
 */

const fs = require('fs');
const os = require('os');
const path = require('path');
const { execFileSync } = require('child_process');

const ROOT = path.resolve(__dirname, '..');
const HTML_PATH = path.join(ROOT, 'web', 'dashboard.html');
const KEEP = process.argv.includes('--keep');
/* 下拉宽度取实测值：主窗 1440 CSS 宽时按钮约 992。列宽是固定 px + 剩余均分，
   换宽度只改变「剩余」那部分的比例，不影响两条表对不对得上。 */
const MENU_WIDTH = 992;

function findEdge() {
  const cands = [
    process.env.MSEDGE_PATH,
    'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
    'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe',
  ].filter(Boolean);
  for (const c of cands) if (fs.existsSync(c)) return c;
  throw new Error('找不到 msedge.exe，用 MSEDGE_PATH 指过去');
}

/* 从页面里抽三个东西：
   - <style> 整块（真实样式，含 token 变量）
   - snapColsHtml 的字面量（列定义）
   - menu.innerHTML 的表达式（真实的表头 / 表体结构）
   表达式用 new Function 求值，只喂字符串，没有副作用 —— 那段本来就只有拼接。 */
function extract(src) {
  const css = (src.match(/<style>([\s\S]*?)<\/style>/) || [])[1];
  if (!css) throw new Error('dashboard.html 里找不到 <style> 块');

  const colsMatch = src.match(/var snapColsHtml = ('[^']*');/);
  const exprMatch = src.match(/menu\.innerHTML\s*=\s*([\s\S]*?);\r?\n/);
  if (!exprMatch) throw new Error('找不到 menu.innerHTML 的赋值表达式');

  const cols = colsMatch ? colsMatch[1] : '';
  const expr = exprMatch[1];

  return { css, cols, expr };
}

/* 表体的样本行：分组行必须留（它才是触发条件），数据行给两份不同的数字，
   顺带看右对齐是「按列右边界」还是「按文字长度」。
   列数要跟 renderSnapshots 生成的一致（现在是 快照时间 / 已用 / 可用 /
   较上次 / 引擎·耗时）；加了列就跟着加，否则量的是错位的列。 */
const SAMPLE_ROWS =
  '<tr class="grp"><td colspan="5">' +
    '<i class="g-dot" aria-hidden="true"></i><b>管理员权限</b><span class="g-n">69 份</span>' +
  '</td></tr>' +
  '<tr><td class="path">2026-12-07 17:52</td>' +
    '<td class="sz">128.27 GB</td><td class="sz">289.77 GB</td>' +
    '<td class="sz">-33.4 MB<span class="delta-span"> · 18 分钟</span></td>' +
    '<td class="snap-eng">MFT · 11 秒</td></tr>' +
  '<tr><td class="path">2026-12-07 17:34</td>' +
    '<td class="sz">128.31 GB</td><td class="sz">289.73 GB</td>' +
    '<td class="sz">+0.42 GB<span class="delta-span"> · 1.7 时</span></td>' +
    '<td class="snap-eng">枚举 · 1 分 20 秒</td></tr>';

function buildPage(css, cols, expr) {
  const snapColsHtml = Function('return ' + (cols || "''"))();
  const body = Function('snapColsHtml', 'rows', 'return (' + expr + ');')(snapColsHtml, SAMPLE_ROWS);

  return [
    '<!DOCTYPE html><html><head><meta charset="utf-8">',
    '<style>', css, '</style>',
    '<style>',
    '  /* 探针兜底：把悬浮下拉钉成固定宽度的静态盒子，不靠按钮定位 */',
    '  #probe{position:relative;width:' + MENU_WIDTH + 'px}',
    '  body{margin:0}',
    '</style></head><body>',
    '<div id="probe"><div class="snap-menu">', body, '</div></div>',
    '<pre id="out">pending</pre>',
    '<script>',
    'function edges(el){',
    '  return [].slice.call(el.children).map(function(e){return Math.round(e.getBoundingClientRect().right)});',
    '}',
    'var headRow = document.querySelector(".snap-thead tr");',
    'var dataRow = [].slice.call(document.querySelectorAll(".diff-scroll tbody tr"))',
    '  .filter(function(r){return !r.classList.contains("grp")})[0];',
    'var labels = [].slice.call(document.querySelectorAll(".snap-thead th"))',
    '  .map(function(t){return t.textContent.trim()});',
    'document.getElementById("out").textContent = JSON.stringify({',
    '  labels: labels,',
    '  head: headRow ? edges(headRow) : null,',
    '  body: dataRow ? edges(dataRow) : null,',
    '  grp: !!document.querySelector(".diff-scroll tbody tr.grp"),',
    '  cols: document.querySelectorAll(".snap-menu col").length',
    '});',
    '</script></body></html>',
  ].join('\n');
}

function run(edge, pagePath, userDataDir, workDir) {
  const url = 'file:///' + pagePath.replace(/\\/g, '/').replace(/^\//, '');
  const stdout = execFileSync(edge, [
    '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
    '--user-data-dir=' + userDataDir,
    '--virtual-time-budget=3000',
    '--dump-dom', url,
  ], { encoding: 'utf8', timeout: 60000, maxBuffer: 32 * 1024 * 1024 });

  const m = stdout.match(/<pre id="out">([\s\S]*?)<\/pre>/);
  if (!m) throw new Error('页面没有产出 #out（headless 输出里找不到）');
  const text = m[1].replace(/&quot;/g, '"').replace(/&amp;/g, '&')
    .replace(/&lt;/g, '<').replace(/&gt;/g, '>');
  if (text.trim() === 'pending') throw new Error('页面脚本没跑完（--virtual-time-budget 不够？）');
  return JSON.parse(text);
}

function main() {
  const edge = findEdge();
  const src = fs.readFileSync(HTML_PATH, 'utf8');
  const { css, cols, expr } = extract(src);

  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'panz-layout-'));
  const pagePath = path.join(dir, 'probe.html');
  fs.writeFileSync(pagePath, buildPage(css, cols, expr), 'utf8');

  const res = run(edge, pagePath, path.join(dir, 'ud'), dir);

  if (!res.head || !res.body) throw new Error('页面上没找到表头行或数据行（结构变了？）');

  const diffs = res.head.map((v, i) => (res.body[i] === undefined ? null : res.body[i] - v));
  const bad = diffs.map((d, i) => ({ i, d })).filter(x => x.d !== 0);

  console.log('快照列表列对齐探针   ' + path.relative(ROOT, HTML_PATH));
  console.log('  col 元素 ' + res.cols + ' 个 / 分组行 ' + (res.grp ? '有' : '无'));
  console.log('');
  console.log('  列       ' + res.labels.map((s, i) => pad(s, i)).join(' '));
  console.log('  表头右界 ' + res.head.map(v => String(v).padStart(8)).join(' '));
  console.log('  表体右界 ' + res.body.map(v => String(v).padStart(8)).join(' '));
  console.log('  差值     ' + diffs.map(d => (d === null ? '    null' : String(d).padStart(8))).join(' '));
  console.log('');

  if (bad.length === 0) {
    console.log('PASS  ' + res.head.length + ' 列全部对齐');
    if (!KEEP) fs.rmSync(dir, { recursive: true, force: true });
    return 0;
  }

  for (const { i, d } of bad) {
    console.log('FAIL  第 ' + (i + 1) + ' 列「' + (res.labels[i] || '?') + '」错位 ' + d + 'px'
      + '（表头 ' + res.head[i] + ' / 表体 ' + res.body[i] + '）');
  }
  const width = Math.round((res.head[res.head.length - 1] - res.head[0]) / Math.max(res.head.length - 1, 1));
  if (!res.cols) {
    console.log('      页面里没有 <col>：列宽只能落在第一行单元格上，表体第一行是 colspan 分组带时会被平分。');
  }
  console.log('      参考列宽 ≈ ' + width + 'px；错位量接近它 = 列宽没生效，先查 <col> 和 table-layout:fixed。');
  if (KEEP) console.log('      探针页面：' + pagePath);
  else fs.rmSync(dir, { recursive: true, force: true });
  return 1;
}

/* 列名按中日韩宽度两倍算，纯 ASCII 的一行才对齐得上 —— 只影响肉眼，不影响判据。 */
function pad(s, i) {
  const w = [...s].reduce((n, c) => n + (c.charCodeAt(0) > 0x2e7f ? 2 : 1), 0);
  return s + ' '.repeat(Math.max(0, 8 - w));
}

try {
  process.exit(main());
} catch (err) {
  console.error('探针没能跑起来：' + err.message);
  process.exit(2);
}
