# 文档

规格说做了什么，决策记录说为什么这么做。两者分开：改代码前看规格，推翻设计前看决策。

## 从哪读起

| 目的 | 读什么 |
|---|---|
| 第一次接触这个项目 | `decisions/ADR-005` → `decisions/ADR-001` |
| 想确认「占用」怎么算 | `impl/scan-baseline.md`（口径定义 + 可复现基准） |
| 想改界面 | `design/DESIGN.md` → `design/pages/` |
| 想知道哪些还没定 | `decisions/OPEN-DECISIONS.md` |
| 想知道技术选型的实测依据 | `impl/SPIKE-RESULTS-2026-10-28.md` |
| 想跑一遍完整回归 | `TEST-CASES.md` |

## 规格

| 文件 | 内容 |
|---|---|
| `SPEC-desktop-client.md` | v1.0 总规格：功能边界、P0 清单、性能与体验指标、对外表述红线 |
| `SPEC-derive-layering.md` | 规则层核心。目录归属怎么推导：`族/判据` 分层、五态（主体 / 容器 / 杂项 / 未归类 / 零散，规则表只声明前三种）、单一出处 |
| `SPEC-derive-criteria.md` | 判据与分数的单一出处：29 个判据各多少分、在哪段代码、自动归档要满足什么 |
| `SPEC-path-fingerprint.md` | 路径指纹库：把形如 `C:\Users\<user>\AppData` 的路径归一成模式，解决同类目录的批量识别 |
| `SPEC-firstscan-autoclassify.md` | 首次扫描的自动归类收敛循环：判据、阈值、人工复核怎么减少 |
| `PLAN-rule-layer.md` | 规则层的实施顺序与进度台账 |
| `CLI.md` | 命令行工具 `panzcli`（`src/Panz.Cli/`）的开发纪律：单测入口、必须覆盖的分支、激活码规格与密钥红线 |

## 决策记录

| ADR | 结论 |
|---|---|
| `ADR-001-desktop-stack.md` | .NET 10 + NativeAOT + 纯 Win32 窗口 + WebView2。为什么不是 WPF、不是 Tauri、不是 Electron |
| `ADR-002-storage-insert-only-sqlite.md` | SQLite，只追加不变量。快照不可变、迁移单向 |
| `ADR-003-uac-helper-ipc.md` | 权限模型：主程序 `asInvoker`，提权 Helper 做存储的唯一写者 |
| `ADR-004-llm-integration.md` | AI 复核两档：纯本地手工 / BYOK。脱敏单一入口、结果校验、网络出口 |
| `ADR-005-license-and-open-source.md` | 全量开源，Apache-2.0。为什么是它而不是 MIT 或 AGPL |
| `OPEN-DECISIONS.md` | 未决清单。每条带 slug 和解除条件 |

## 设计

`design/DESIGN.md` 是总纲，`design/pages/` 是逐页说明，`design/shell/` 讲窗口与托盘，`design/states/` 讲交互状态，`design/design-tokens.*` 是颜色与间距的实际取值。

设计稿锁了几条硬约束：图标只锁 Lucide 一套、主视觉零渐变、不写「欢迎使用」这类空洞占位。改界面之前先确认这些。

## 实测

`impl/` 是写给怀疑者的部分：

| 文件 | 内容 |
|---|---|
| `SPIKE-RESULTS-2026-10-28.md` | NativeAOT / WebView2 / SQLite 三个技术门禁的实测结论 |
| `ctfmon-crash.md` | ctfmon 累积崩溃：30+ 轮已否路线、判据纪律、为什么最后是换成 composition controller |
| `S4-full-disk-ab.md` | 全盘 A/B 对账：与脚本版逐字段比对的差异说明 |
| `S4-scan-first-round.md` | 首次扫描的第一轮实测记录 |
| `rules/windows-common.md` | 常见系统目录与官方应用的识别规则 |

WebView2 在 NativeAOT 下跑通的最小代码不是摘录，是完整可构建的项目：`spike/S1b-WebView2/`。

## 测试

| 文件 | 内容 |
|---|---|
| `TEST-CASES.md` | 功能与界面样式的用例库：14 个模块 110 条，写清怎么跑、临时数据目录、哪个用例要先问人再弹 UAC |
| `TEST-REPORT-2026-11-18.md` | 第一轮全量测试的结果与问题清单（3 个 P1：按主体视图「展开 3 层」失效、冒烟恒 `SMOKE_OK`、冒烟往库里写假快照） |

## 约定

- 规格里的数字都来自实测，不是估算。引用前先看 `impl/` 里对应的记录
- 决策记录只追加。推翻了就写新的一份并标明取代关系，不改旧的
- **早期文档里的「按应用」就是现在的「按主体」**。2026-11 改的名，历史文档不改词，读的时候替一下
- **文档里的提交号（`d2de82a` 这种）来自开发期的内部仓库**，本仓库 2026-11-16 从跟踪文件重建了全新历史，那些号在这里查不到。它们只是进度留痕，不是能 `git show` 的引用
- 形态桶是四个：未归类 / 容器 / 杂项 / 零散目录。`主体 + 四桶 = 已统计总量`，不是「总占用」——后者还要加上无权限目录、NTFS 元数据、卷上的预留存储（系统更新预留 + NTFS 满盘保护）
