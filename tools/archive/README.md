# tools/archive —— 需要 PS 仓库才能跑的工具

2026-11-03 起，客户端与 PS 版（`../diskwatch`）**完全独立维护**：日常构建、发布、测试、扫描都不再碰 PS 仓库。
这里放的是当时依赖 PS 仓库、但仍有历史用途的工具，已从日常流程里摘出去。

日常流程只用 `tools/` 下这几个：`publish_all.bat`、`envfix.bat`、
`cmp_snapshots.js`、`fake_llm.py`、`make_icon.py` —— 它们都不依赖 PS 仓库。
（原 `scan_c_worker.bat` / `scan_c_elevated.bat` 两个开发脚本已删。）

## 这里的三个

### `ps_baseline.ps1`

历史上在原位置（`tools/`）时，`scan_c_worker.bat` 会在 C# 扫描之后接着跑它，产出 `benchmark/scan-C-ps.txt`，
和 `benchmark/scan-C-csharp.txt` 做 A/B 对比。**那段调用已删除**（`scan_c_worker.bat` 与旧 `scan` 命令均已删）。

依赖：`../diskwatch/lib/Dw.Scan2.ps1`（需要用管理员权限跑）。

要恢复对比能力：把脚本拷回 `tools/`（此时要把 `$repoRoot` 改回只往上推一级），再自行调用
`tools\archive\ps_baseline.ps1`（脚本内的相对路径已经按新位置改好）。

### `make_derive_fixture.py` / `make_r4_fixture.py`

从 PS 仓库的 `data/vol_C/appmap.json` 生成推导测试夹具（`benchmark/derive-test*/`）。
夹具本身已经在仓库里，**这两个脚本只在需要重新生成时才用**。

依赖：`../../diskwatch/data/vol_C/appmap.json`（已按新位置改成三级 `..`）。

## 为什么不再日常使用

- PS 版已冻结成对账基准，不再跟着改；两边的类别词表从 2026-11-03 起各自演进（`rule-tables.json` 归客户端维护）。
- 每次扫描都跑两遍（C# + PS）要十几分钟，A/B 结论在开发期已经拿到，不需要每轮复现。
- PS 版的扫描器只认 NTFS + 需要管理员，换个环境就跑不了。

## 历史结论

A/B 对账的最终数据在 `benchmark/scan-C-csharp.txt` / `scan-C-ps.txt` 和 `README.md` 的「已验证」一节。
那些是**记录**，不是依赖 —— 删掉这里的脚本不影响它们。
