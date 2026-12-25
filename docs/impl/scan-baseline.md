# 扫描口径基准（scan-baseline）

改动扫描逻辑前后，用它做逐字节对账。**只比对 alloc**，其它字段顺手看。

## 为什么有这个目录

2026-11-15 那次「客户端 452 KB vs 资源管理器 472 KB」排查了整整一个下午，
根因是目录枚举快路径不读命名流。当时没有可复现的旧产物，只能靠翻代码 + 临时编译对比。
存一份能直接跑的基线，下次改 `NtScan` / `FileAllocator` / 并行分配时，
先跑一遍基线、再跑新版本，差在哪个目录一眼能看出来。

## 版本

产物在 `benchmark/scan-baseline/` 下，不进版本库；下面「文件」节有重建命令。路径只是标识，数字才是基准。

| 目录 | commit | 口径 |
|---|---|---|
| `17bd159-20261115/` | `17bd159` | 全句柄（每文件读全部流）+ 并行分配 + HDD 降并发 |

`17bd159` 的口径定义：

- 占用 = 默认流 + 每个命名流（ADS）**各自取整到簇**后求和，与资源管理器逐字节一致
- 没有目录枚举快路径 —— `DirectoryAllocationSize` 只覆盖主数据流，会漏掉非常驻 ADS 的簇
- 分配阶段并行：SSD `min(核数, 16)`，机械盘 `min(核数, 4)`
- 硬链接：同一 FileId 按路径排序取第一条算占用，其余记 `Link`

## 文件

| 文件 | 大小 | 说明 |
|---|---|---|
| `panzcli.exe` | 8,890,880 B | NativeAOT 单文件，md5 `f259c6d9130e3b89f27d8c2f1459f189` |
| `e_sqlite3.dll` | 1,972,224 B | SQLite 原生库，必须与 exe 同目录，md5 `69c328fa39ea2c7fb76f924420b81fc0` |

整个 `benchmark/` 不进版本库（`.gitignore` 里 `/benchmark/`），产物在本地按需重建。
换机器或仓库重 clone 后要按下面的命令重新生成：

```bash
# 注（2026-12-16）：CLI 已迁至私有仓库 Panz.Pro，公开仓库不再包含该工程；
# 注（2026-12-25）：CLI 已随客户端迁回本仓库 src/Panz.Cli/，随安装包分发，不再产生独立发布产物。
# 下面是当时的发布口径，路径用 <panzcli 项目> 代指。
tools/envfix.bat publish <panzcli 项目> -c Release -r win-x64 \
  -p:StripSymbols=true -o benchmark/scan-baseline/17bd159-20261115
```

`envfix.bat` 不能省：agent shell 的 `INCLUDE` / `LIB` / `OS` 是空的，
直接 `dotnet publish` 会 `LNK1181: 无法打开输入文件 advapi32.lib`。

## 用法

```bash
# 单目录对账（alloc 必须逐字节相等）
benchmark/scan-baseline/17bd159-20261115/panzcli.exe scan "<目录>" --top 1

# 逐目录明细（7 列 TSV：path size alloc files cloud denied link）
benchmark/scan-baseline/17bd159-20261115/panzcli.exe scan "C:\" --dump old.tsv
<新版本> scan "C:\" --dump new.tsv
node tools/cmp_snapshots.js  # 或按 7 列格式自己 diff
```

## 基准数字

稳定目录（内容不变时 alloc 必须**完全相同**）：

| 目录 | 目录数 | 文件数 | alloc | size |
|---|---:|---:|---:|---:|
| `C:\Program Files (x86)\Steam\config\stplug-in` | 1 | 113 | **483,328** | 202,219 |
| `C:\Program Files (x86)\Steam` | 2,580 | 13,078 | **2,190,594,048** | 2,166,703,769 |
| `F:\<开发目录>` | 43,771 | 199,948 | **10,715,471,872** | 10,441,740,082 |

`stplug-in` 是那份「5 簇 ADS」的现场：86 个 lua 带 `:Zone.Identifier`，
其中 5 个各占 1 簇。任何退回快路径的改动都会让它变成 462,848 —— 这一条最灵敏。

C 盘总量会变，只作量级参考：2026-11-15 12:30 实测 97,305 目录 / 45.04 万文件 /
124,048,953,344 B（普通权限，denied 127）。

## 加新版本时

1. 新目录 `benchmark/scan-baseline/<commit>-<yyyymmdd>/`
2. 上面那条 publish 命令，`-o` 指到新目录
3. 补这张表：版本 / 口径差异一句话
4. `md5` 记进「文件」表

旧版本别删 —— 对账时要能三方比（旧基线 / 新基线 / 资源管理器）。
