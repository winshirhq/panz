# ADR-001: 桌面客户端技术栈选型（.NET 10 NativeAOT + 纯 Win32 窗口 + WebView2）

## Status

Accepted（2026-10-27 初版，2026-10-29 第五次修订），生效于 Phase 2 起。

**S1 与 S3 已于 2026-10-28 实测通过**，余下唯一阻塞门禁是 S2（跨完整性级别数据面）。S1 的通过改变了技术栈的实现细节（官方 WebView2 包换成 `WebView2Aot`），但**没有改变技术栈本身**。

**阻塞 Phase 2 的前置门禁（未通过则本 ADR 降级为 Provisional）**

| 编号 | 内容 | 状态 |
|---|---|---|
| ~~S0~~ | ~~装 VS 2022「使用 C++ 的桌面开发」工作负载~~ | **已解除**（用户 2026-10-27 确认安装） |
| S1 | `.NET 10` + `PublishAot` + WebView2（HWND 宿主）产出可运行单文件 exe | **已通过**（2026-10-28 实测，见下「S1 / S3 实测结论」） |
| S2 | 跨完整性级别数据面连通（含 db 文件与 WAL 副文件的完整性标签实测，见 ADR-003 / ADR-002 §五） | 待验 |
| S3 | SQLite 在 AOT 下可用（显式 `SQLitePCL.Batteries_V2.Init()` + provider 未被裁剪） | **已通过**（2026-10-28 实测，见下「S1 / S3 实测结论」） |

**非阻塞评估（不通过不影响 Phase 2 开工，产出是 P1 的决策输入）**

| 编号 | 内容 |
|---|---|
| S4 | MFT 直读重评估（**只评估不实现**，结论见下文「采集层抽象」）。不阻塞 Phase 2，**但引擎选型是 v1.0 发布前的门禁** |
| S5 | 计划任务配「最高权限」的 UAC 行为实测：弹不弹窗、要不要存凭据、是否每日重复。**结论决定 ADR-003 §3.1 的方案 (a) 是否翻案为默认**（见 ADR-003 验证步骤 10） |
| S6 | 单份快照**按需 build（归属打标 + 差异 + 分组序列化）**的耗时实测；**外加 HDD 上每日计划任务在低优先级 IO 下的实际时长**。**结论决定每日计划任务是否只做采集不打标、以及 HDD 卷上是否要把频率降到每 3 天**（见下文「打标是派生的」与 Spec §10） |
| S7 | 装了 Docker Desktop（WSL2 后端）的机器上量 `ext4.vhdx` / `docker_data.vhdx` 的 `Length` vs `AllocationSize` 与稀疏标志。**结论决定「属性里看到的 256 GB vs 我们报的 70 GB」这句话怎么解释**。**不阻塞开工，但阻塞 Docker 相关文案**（见下文「Docker / WSL2 虚拟磁盘」）。本机无 WSL 发行版，未实测 |

修订记录：
- 2026-10-27 一次修订：ADR-002 改为「ndjson 只追加 + tail 读」，撤销 S3。
- 2026-10-27 二次修订：**评审裁决 ADR-002 回到 SQLite 并配「只追加不变量」，S3 恢复**；新增 S4 与「非功能硬约束」一节；采集层接口补 `CanHandle` 与双实现共存结论。本 ADR 的技术栈结论与进程切分**未变**。
- 2026-10-28 三次修订（本轮）：答复设计侧 R-2 / R-3（新增「`childCount`/`childAlloc` 的宿主能力」与「差额归因器的归因项」两节）；**A-B 对账从开发侧回归集升级为用户可主动触发的功能**（新增一节 + `+4` 人天）；`dir_metrics` 增两列 + 新增 `reconciliation_runs` / `elevation_delta` 两表；WBS 70 → 82.5 / 92 → 102.5；新增 S7；补 S-19 ~ S-24 数据来源。**技术栈结论与进程切分仍未变。**
- 2026-10-28 四次修订（同日晚）：定死对账的**命令面**（CLI `reconcile` / JS 桥 `reconcile.run` / 状态栏 `reconcile.last`）、**子进程执行形态**，以及**三个实现前必处理的坑**（coverage 分母 / stale 分离 / 权限一致性）；字段名 `scope` 与 `snapshots.mode` 的撞名修正；对账 +3 → +4。**技术栈结论、进程切分、三个阻塞门禁均未变。**
- 2026-10-29 五次修订：**S1 与 S3 门禁实测通过**。两处实质变更：① **官方 `Microsoft.Web.WebView2` 在 NativeAOT 下实测不可用**（`ComWrappers.ComInterfaceForObject` 抛 `NotSupportedException`，两个 feature switch 均无效），降级链第 1 条划掉，改用 `WebView2Aot` 1.7.0；② 该包 **License 实读为 MIT**，此前「字段缺失、采用前须书面确认」的顾虑作废。体积从「估算 8–15 MB」修正为 **实测 3.20 MB**。版本锚定全部落到具体号。技术栈结论、进程切分未变。
- 2026-10-29 六次修订（同日午间）：**推翻上一版关于消息泵的错误结论**。前一轮记「自写 `SynchronizationContext` 的 `Post` 收不到、根因未定位、生产代码只能退回事件回调里干活」——**这个结论是错的**，根因是把窗口建在主线程、消息循环跑在另一条线程（消息队列按线程划分）。改成同一线程后 `Post` 正常，`await` + `ExecuteScriptAsync` 全在 UI 线程跑通（`tid` 全程为 2）。**消息泵不再是技术债**，也不必退回「不要 await」的写法；坑位从 5 条扩到 11 条，其中坑 6 / 8 是这次的正面结论。

### S1 / S3 实测结论（2026-10-28）

完整报告：`docs/impl/SPIKE-RESULTS-2026-10-28.md`。执行目录 `spike/`，SDK 10.0.403 / MSVC 14.44.35207 / WinSDK 10.0.26100.0。

| 门禁 | 产出 | 体积 | 结论 |
|---|---|---|---|
| S1a AOT 基础 | `S1HelloAot.exe` | 932,864 B | 通过，单文件零依赖 |
| S1b Win32 + WebView2 | `PanzS1bWebViewAot.exe` | **3,386,368 B**（2026-11-16 重测；初版 3,355,648 B） | 通过，单文件（loader 已嵌入） |
| S3 SQLite | `PanzS3SqliteAot.exe` | 2,577,408 B + `e_sqlite3.dll` 1,972,224 B | 通过，数字与手算一致 |

S1b 运行实据（`document.title` 从渲染后的 DOM 读回，非硬编码）：

```
WebView2 runtime = 156.0.4314.50
controller ok / webview ok
[event] NavigationCompleted success=True
document.title = [S1B_OK]
```

**官方包为什么不行（已堵死，不要再试）**：编译与 publish 都过，运行在 `CoreWebView2Environment.CreateCoreWebView2EnvironmentWithOptions` 内抛 `NotSupportedException: COM Interop requires ComWrapper instance registered for marshalling`，堆栈落 `ComWrappers.ComInterfaceForObject(Object, Guid)`。`BuiltInComInteropSupport=true` 与 `EnableGeneratedComInterfaceComImportInterop=true` 均已确认写入 `runtimeconfig.json`，**仍失败**。这不是配置问题。

**`WebView2Aot` 1.7.0 的可接受性**：MIT（包内 `LICENSE` 实读）；作者 Simon Mourier（DirectN 系列），非微软官方；依赖 `DirectNAot` 1.7.1 + `DirectNAot.Extensions` 1.7.1；TFM 是 `net10.0`（不是 `net10.0-windows`，不需要 WinRT 投影）。风险点是**单人维护的第三方绑定**，缓解措施见下「负面 / 代价」。

**S3 的两个硬约束**：`SQLitePCL.Batteries_V2.Init()` 必须显式调用（模块初始化器在 AOT 下被裁）；`IncludeNativeLibrariesForSelfExtract=true` **嵌不进** `e_sqlite3.dll`（它只管 `NativeLibrary` 项，不管 NuGet 包的 native asset），要真单文件得照 WebView2 的做法走 `EmbeddedResource` + 运行期释放。


## Background

现有版本是 PowerShell 5.1 脚本集合，四个已拍板的前提构成选型的硬约束：

1. 不在乎复用现有代码，只在乎成品客户端的性能与体验；UI 层用 WebView2 + HTML。
2. 13,081 行 PowerShell 逻辑层全部用 C# 重写，彻底去掉 PowerShell 依赖。
3. UAC：主程序普通权限 + 提权 helper 子进程，点扫描时只弹一次。
4. pending 复核接云端 LLM API，用户自填 key。

项目实测基线（评审提供，采信）：NVMe C 盘 8.1 万目录 / 43.4 万文件 = 17 秒（枚举 9.5s + 分配 7.5s）；HDD 冷态为 SSD 的 9.4–11.8 倍，低配 5400 rpm 全盘 2.5–4 分钟。

需要回答的核心冲突：用户问「Tauri 是不是性能更好」，但逻辑层必须用 C#。

## Decision

**采用 .NET 10（LTS）+ NativeAOT + 纯 Win32 窗口（不套 WPF / WinUI3 的 XAML 框架）+ WebView2。**

进程划分为三个 AOT 单文件 exe：

```
Panz.exe          asInvoker             Win32 窗口 + WebView2 + SQLite 只读 + AI 调用
Panz.Helper.exe   requireAdministrator  NtQueryDirectoryFile 枚举 + 流式打标 + SQLite 唯一写者
Panz.Cli.exe      asInvoker             collect（计划任务用的 headless 采集）/ A-B 对账 / 基准
```

### 关于 Tauri 之问的结论（明确结论，不留两可）

**在「逻辑层必须 C#」+「只在乎成品性能与体验」这两个前提下，Tauri v2 不合适，选 .NET 10 NativeAOT。**

理由是三条，按权重排序：

1. **性能差异不可测量。** Windows 上 Tauri v2 与 .NET 都使用同一个系统组件 WebView2 渲染（Tauri 官方平台矩阵：Windows = WebView2；微软文档：WebView2 使用 Microsoft Edge/Chromium 作为绘制引擎）。本项目三条性能敏感路径——扫描（内核态 `NtQueryDirectoryFile` + 磁盘 IO）、渲染（Chromium）、8.1 万行表格滚动（取决于前端虚拟滚动写法，与宿主语言无关）——在两种壳下逐字节相同。Tauri 相对 Electron 的全部优势（包体 3–10 MB vs 150–200 MB、idle 内存 20–100 MB vs 200–400 MB、冷启动约 1/4）都来自「不自带 Chromium」，而 .NET AOT 同样不自带 Chromium，因此这些优势对 .NET 不成立。
2. **组合代价是净损失。** 逻辑层坚持 C# 时，Tauri 只有两条路：sidecar（Rust 壳 + C# AOT 扫描器 + IPC），或 `netcorehost` 在 Rust 进程内托管 CLR。前者包体 = Tauri 壳 3–5 MB + C# AOT 扫描器 6–10 MB，反而大于纯 .NET AOT 单文件；且本机没有 Rust 工具链（`rustc: NOT FOUND`），需额外安装。后者必须自带完整 .NET 运行时（约 80 MB 级，见 S-1 行实测），且是极冷门路径，出问题无社区可问。
3. **开发成本只增不减。** 13,081 行逻辑的 C# 重写成本在任何方案下都要付。Tauri 方案要额外付：Rust 侧 IPC 客户端、前端 invoke 桥、两套构建链、两套崩溃诊断。换不回任何用户可感知的收益。

### 三方案对比矩阵

数据来源标注：`实测` = 本机或项目内实测；`官方` = 微软 / Tauri 官方文档；`第三方` = 独立基准或社区实测，已标注出处；`估算` = 由上述数据外推，**未经本项目实测**。

| 维度 | A. .NET 10 + NativeAOT + 纯 Win32 窗口 + WebView2 | B. .NET 10 + WPF/WinUI3 + WebView2（不 AOT） | C. Tauri v2（Rust 壳） |
|---|---|---|---|
| 能否 AOT | 能。AOT 是本项目目标形态 | **不能。** WPF 与 WinForms 的 trimming 支持已在 .NET SDK 侧关闭（微软 Known trimming incompatibilities：WPF 强依赖反射与运行期代码检查，trim 后基本无法运行；WinForms 强依赖 built-in COM marshalling）。WinForms 存在 `_SuppressWinformsTrimError` 内部逃逸通道可产出 AOT exe，但微软未公开支持，中度复杂度项目实测 10–18 MB | 能（Rust 本就 AOT） |
| 产物体积（exe） | **已实测**（SDK 10.0.403，2026-10-28）：Hello World **911 KB**；+SQLite **2.46 MB**（另有 `e_sqlite3.dll` 1.88 MB 须单独分发）；+WebView2 **3.20 MB 单文件**（loader 已嵌入）。原「估算 8–15 MB」**已作废**，高估了 2.5–4.7 倍。前端资源（原生 JS + Lucide）尚未计入 | 自包含多文件 **76.6 MB**；自包含单文件 **70.1 MB**；单文件+裁剪 **12.3 MB**；单文件+裁剪+压缩 **10.2 MB**（同一组实测） | 安装器 **3–10 MB**，macOS hello world 618 KB；Windows .msi 1.8 MB / NSIS 1.2 MB（第三方基准） |
| 冷启动（进程启动到退出） | **7 ms**（AOT，21 次中位数） | 框架依赖 39 ms；自包含 40 ms；**单文件+裁剪 132 ms**（同一组实测） | Windows 11 i7-13700 **220 ms**（到首次有效绘制；第三方基准，口径与上面不同，不可直接横比） |
| 常驻内存 | NativeAOT Hello World 启动工作集约 10 MB（第三方基准，2026-05）；加 WebView2 子进程后与 C 方案同量级 | 同左，JIT 元数据更高 | idle 48 MB / 渲染中 82 MB / 大数据集 145 MB（第三方基准，含 WebView2） |
| 能否去掉 PowerShell 依赖 | 能，逻辑层全 C# | 能 | 能，但 C# 逻辑要挂 sidecar |
| 13,081 行逻辑重写路径 | 直接重写为 `Panz.Core`，同一进程内调用，无跨语言边界 | 同 A | 重写为 C# sidecar，另加 Rust IPC 客户端 |
| UAC 实现难度 | 中。主程序 `asInvoker` + helper `requireAdministrator` + `ShellExecuteEx(runas)`；数据面走 SQLite（helper 唯一写者、App 只读），绕开跨 IL IPC（见 ADR-003 / ADR-002） | 同 A | 同 A（难度与宿主语言无关） |
| WebView2 集成成熟度 | **已定案，走第三方。** S1 实测（2026-10-28）：官方 `Microsoft.Web.WebView2` 1.0.4314.35 在 NativeAOT 下**不可用** —— `CreateAsync` 第一步抛 `NotSupportedException: COM Interop requires ComWrapper instance registered for marshalling`，堆栈落 `ComWrappers.ComInterfaceForObject`；`BuiltInComInteropSupport` 与 `EnableGeneratedComInterfaceComImportInterop` 两个开关均已写入 runtimeconfig 仍无效。改用 **`WebView2Aot` 1.7.0**（MIT，依赖 DirectNAot 1.7.1）：裸 HWND 上 Environment / Controller / WebView 全部创建成功，页面渲染成功、`DocumentTitle` 读回，产物 3.20 MB 单文件 | **高。** WPF / WinForms 官方控件，文档与样例完整 | 高（Tauri 内建 WebView2 集成） |
| 本机工具链现状 | **已就绪**（2026-10-28）：.NET SDK **10.0.403**、MSVC 14.44.35207（BuildTools）、Windows SDK 10.0.26100.0；原有 .NET 8 运行时未被移除（side-by-side）。S1/S3 已在此环境跑通 | 同 A（不 AOT 则不需要 C++ 工作负载） | 需装 Rust 工具链（本机 `rustc: NOT FOUND`）+ MSVC 或 MinGW |
| 开发成本（人天，自下而上估算） | **约 70 人天**（含 30% 缓冲约 91），明细见下 | A + 约 5 人天（XAML 布局与控件适配）− 约 3 人天（Win32 窗口自写）≈ 净 +2 | A + 约 15 人天（Rust IPC 客户端 + sidecar 打包 + 双构建链 + Rust 学习成本） |

**开发成本明细（方案 A，人天；已按 ADR-002 二次修订与 PM 六条约束调整）**

| 模块 | 人天 | 变化 |
|---|---|---|
| 环境与 spike（S1/S2/S3） | 3 | S3 随 ADR-002 恢复 |
| Core.Scan（NtQuery 枚举 + 硬链接去重 + 云占位 + ADS/WOF 回退 + 逆先序累加 + `IFileSystemScanner` 抽象） | 9 | +1 采集层接口 |
| Core.Rules（18 大类 + appmap 三形态 + pending 三层推导 + 流式打标） | 12 | 持平 |
| Core.Store（SQLite schema + additive 迁移框架 + ndjson 迁移器 + `export/import-ndjson` + 只追加不变量的 CI 检查） | 6 | +2（导出器/导入器/迁移 CI 是不变量 2/3 的代价） |
| Core.Llm（**档 1 脱敏取证包导出/导回**，两档共用脱敏入口与校验器） | 2 | −3 |
| App 外壳（Win32 窗口 + WebView2 + 托盘 + DPI + JS 消息桥） | 8 | 持平 |
| Helper 提权子进程（manifest + ShellExecuteEx + 流式进度 + 取消 + **单卷 mutex/串行 + 低优先级 IO**） | 6 | +1 |
| 前端三视图（六字段对账 + 懒加载虚拟滚动 + 图标 + 主题 + **流式进度与 Top 榜重排 + delta 不可比提示**） | 16 | +1 |
| **多卷支持（评审已裁定进 P0）**：卷切换器置于首屏 + 卷信息条 + 规则按卷隔离 | +2 | 数据层已按 `root` 设计（索引、delta 三元组、按卷 mutex 均就绪），**只有 UI 层是新增**。见下方说明 |
| **大文件视图（PM 决定四视图全要）**：新增 `big_files` 表（每目录 Top 20 + 全局 Top 5000）+ 采集筛选 + 视图渲染 | +2 | additive 新增表，符合 ADR-002 不变量 2，无需审批 |
| **双口径 + 硬链接归集解释层（PM P0-4，核心差异化）** | +3 | **我原 WBS 未含此项**——原 16 人天的前端行只含"六字段对账渲染"，不含"把两个口径的差异解释成人话"。这是新增 |
| A/B 对账与基准回归集（含不变量 5 的常驻对账用例） | 8 | 持平 |
| **差额归因器（NFR-7 提权差额 + §5.1 引擎台阶共用，一次实现两处复用）** | +1.5 | 原 WBS 把它隐含在 Helper 6 人天里，没单列。含归因规则表、错误码分桶、残差计算、Δhidden 交叉校验。见下「差额归因器的归因项」 |
| **用户可触发的 A-B 对账（WizTree 也在宣称「对得上」之后的新增，见下）** | +4 | 原 8 人天只做**开发侧**回归集。做成用户可见功能需：参考实现打进产品 exe 1.0 + 子进程执行形态 0.5 + **三个坑 1.0**（见 Spec §5.2.2：coverage 分母 / stale 分离 / 权限一致性）+ 落库 0.5 + UI 1.0。可砍到 +2（只留抽样模式）。**2026-10-28 晚修正：原报 +3 未含「必须跑子进程」与三个坑，补 1 人天** |
| **合计（MVP，仅档 1）** | **82.5** | |
| 非阻塞 S4：MFT 重评估 + 并行枚举评估（只评估不实现） | +2 | 不阻塞 Phase 2，但属 v1.0 发布前门禁 |
| **合计（上表小计 + S4）** | **84.5** | |
| **—— 以下为「对外免费发布」新增，前一版数字完全不含 ——** | | |
| 档 2 客户端侧（BYOK provider + DPAPI + 重试熔断 + 「不保证质量」明示） | +3 | 用户裁决两档并存后新增 |
| 安装器（Win10 WebView2 引导 + 管理员/用户级双模式 + 计划任务 + 快捷方式） | +5 | |
| 卸载程序（含历史数据三选一保留策略） | +1 | |
| 更新检查器（manifest + 下载 + 签名/哈希校验后替换） | +3 | |
| 崩溃上报（本地落盘 + 显式同意后上传） | +2 | |
| 代码签名接入 CI | +1 | 证书采购成本另计，非人天 |
| **合计（含对外发布）** | **99.5** | |
| **含 30% 缓冲** | **约 129** | |

**本次增项（+5.5）全都是 2026-10-28 之后的新裁定带来的新范围，不是原估算算错。** 砍的顺序（真要砍时按此执行）：
1. 用户可触发的 A-B 对账 +4 → 可砍到 +2（只留抽样模式，不做全量）
2. 用户可触发的 A-B 对账 +2 → 可整体推 v1.1，**但开发侧 8 人天回归集一天都不能砍**（它是「绝对不能砍的四项」之一）
3. 差额归因器 +1.5 → **不可砍**（NFR-7 是 P0 正式功能，§5.1 台阶法也依赖它）

> 2026-10-28 晚修正：对账行由 +3 改 +4（81.5 → 82.5 / 98.5 → 99.5）。原因是确认「必须跑子进程」并识别出三个实现前必须处理的坑（Spec §5.2.2），原 +3 的分解里没算这些。**差额落在 30% 缓冲内，用户可见的「约 128」不变（精算 129）。**

量级校验：与知识库「桌面端工具类 2–3 人月」一致，略高，增量来自 13,081 行口径资产的逐目录对账。

### WBS → Spec §2 八项 P0 的精确映射（评审 2026-10-28 裁定以八项为基准）

拆分规则：一行 WBS 服务多项时**按职责切开**，切分比例写在备注里；不四舍五入凑整。**81.5 人天全部分配完毕，无隐藏余量。**

| Spec §2 P0 项 | RICE | 人天 | 占比 | 由哪些 WBS 行构成 | 备注 |
|---|---:|---:|---:|---|---|
| **1 双口径 + 硬链接归集解释层** | 16.0 | **8** | 9.9% | 双口径解释层 3 + Core.Scan 2 + 前端 3 | Core.Scan 里切出的是「硬链接去重 + ADS/WOF 回退」；前端切出的是「六字段对账渲染」 |
| **2 多卷** | 14.4 | **3** | 3.7% | 多卷支持 2 + Core.Scan 0.5 + Core.Store 0.5 | 数据层本就按 `root` 设计（索引 / delta 三元组 / 按卷 mutex 均已就绪），**只有 UI 层是新增** |
| **3 A-B 对账回归集** | 13.8 | **12** | 14.9% | A/B 对账与基准回归集 8 + 用户可触发对账 4 | 后者可砍到 2；**前者一天都不能砍** |
| **4 骨架 + 单卷全量扫描 + 卷总览** | 13.6 | **19.5** | 24.2% | 环境与 spike 3 + App 外壳 8 + Core.Scan 6.5 + 前端 2 | Core.Scan 剩余部分（枚举 / 逆先序累加 / 采集层抽象）；前端切出的是「卷总览」 |
| **5 流式边扫边出** | 11.1 | **12** | 14.9% | Helper 提权子进程 6 + Core.Rules 3 + 前端 3 | Helper 整行都服务它（流式进度 / 取消 / 单卷串行 / 低优先级 IO）；Core.Rules 切出「流式打标」，前端切出「流式进度 + Top 榜重排」 |
| **6 快照只追加 + 环比对比** | 10.7 | **8** | 9.9% | Core.Store 5.5 + 前端 1 + **差额归因器 1.5** | 归因器跨项：也服务 §5.1 引擎台阶（不在八项内） |
| **7 按应用归类 Top 榜 + 18 大类 + 下钻** | 9.6 | **16** | 19.9% | Core.Rules 9 + 前端 7 | **本项目最重的一块**，见下方说明 |
| **8 导出脱敏取证包** | 4.0 | **2** | 2.5% | Core.Llm 2（档 1） | 两档共用脱敏入口与校验器 |
| **（不在八项内）大文件视图** | — | **2** | — | 大文件视图 2 | PM 中途口径把它算进 P0；评审裁定以 Spec §2 八项为准，故单列 |
| **合计** | | **82.5** | 100% | | （八项小计 80.5，占比以 80.5 为分母） |

**两条读数（不用漂亮话粉饰）：**

1. **P0-4 骨架占 24.5%（RICE 只排第 4 / 14.6%）—— 这是正常的，不要据此砍它。** RICE 打分时把骨架当成与其他七项并列的功能，而它实际是**载体**：没有它，另外七项无处安放。RICE 的分母 Effort 在这里系统性低估。
2. **P0-7 按应用归类占 20.1%，却在 RICE 里排第 7（10.3%）—— 这个背离是真的，但砍不得。** 原因是它**不是新增功能，是把既有 13,081 行口径资产搬到 C#**。RICE 的 Impact 衡量「能不能打动新用户」，而重写存量资产的收益不体现在 Impact 里。它属「绝对不能砍的四项」之一。**如实报给用户：我们 20% 的工作量花在 RICE 排第 7 的项上，因为那是重写不是新增。**

**⚠️ 一条必须指出的自相矛盾：我们把差异化第 1、2 条降级了，但 RICE 表没跟着改。**

P0-1（双口径 + 硬链接归集）的 RICE 16.0 是**在「它是核心差异化」这个前提下**打出来的。Spec §1.1 已将其降级为「入场券，非差异」，那么它的 Impact 分数不再成立。若 Impact 由 3 降为 2（**具体给几分是 PM / 用户的判断，我不代打**），RICE 变为 **10.7**，排名从第 1 掉到第 5–6 位。重排后：

| 新排位 | 项 | RICE |
|---:|---|---:|
| 1 | 多卷 | 14.4 |
| 2 | A-B 对账 | 13.8 |
| 3 | 骨架 + 扫描 + 卷总览 | 13.6 |
| 4 | 流式边扫边出 | 11.1 |
| 5–6 | 快照只追加 + 环比对比 | 10.7 |
| 5–6 | 双口径 + 硬链接归集 | 10.7 |
| 7 | 按应用归类 | 9.6 |
| 8 | 导出脱敏取证包 | 4.0 |

→ **RICE 表与 Spec §1.1 现在互相打架，必须重算其一。这项不在架构职责内，转 PM / 用户。**

**顺带一条开工建议（人天视角，非 RICE 视角）**：**多卷应排进第一梯队。** RICE 第 1 或第 2、成本仅 3 人天、且数据层已按 `root` 就绪（无需返工）—— 它是全表**投入产出比最高的一项**，3 人天买一个 RICE 14.4。

### 版本锚定（Phase 2 起按此写，不得按通用印象）

- .NET SDK **10.0.403**（LTS，支持至 2028-11-10；.NET 8/9 支持至 2026-11-10，已不可选）。`global.json` 已钉死，`rollForward: latestFeature`
- **`WebView2Aot` 1.7.0**（MIT）+ **`DirectNAot` 1.7.1** + **`DirectNAot.Extensions` 1.7.1**。TFM 必须是 **`net10.0`**，不是 `net10.0-windows`（后者会拉 WinRT 投影，不必要）
  - ~~`Microsoft.Web.WebView2` 1.0.4314.35 首选~~ —— **S1 实测 AOT 下不可用，已排除**，见上文「S1 / S3 实测结论」
  - **保持 `net10.0` 的代价与补法（2026-12-02 补记）**：TFM 不带 `-windows`，SDK 就不会生成程序集级 `SupportedOSPlatform`，CA1416 于是给每一处 Windows-only 调用报「可在所有平台上访问此调用站点」——发布时 147 条警告全是这类，真信号（某个 API 在 1809 上不存在）被淹没。补法是四个项目各一份 `Properties/PlatformSupport.cs`，内容一行 `[assembly: SupportedOSPlatform("windows10.0.17763.0")]`。**版本号写死的用处**：17763 = 产品最低支持的 Win10 1809，要求更高版本的 API 仍会被报出来；改成不带版本号的 `"windows"` 就丢掉这层检查。实测全仓 CA1416 由 404 条归零，`net10.0` 与 `net10.0-windows` 的取舍不变。
- **`Microsoft.Data.Sqlite` 10.0.14** + **`SQLitePCLRaw.bundle_e_sqlite3` 3.0.5**（S3 实测锁定；sqlite 3.53.4）
  - AOT 下必须显式 `SQLitePCL.Batteries_V2.Init()`。**实测不需要 `TrimmerRootAssembly`** —— provider 未被裁剪，原来的担心不成立
- 目标 RID：`win-x64`（后续加 `win-arm64`）
- 目标机 WebView2 Runtime：本机实测 **156.0.4314.50**（原记 155.0.4283.62，已被 Edge 自动更新）
- 构建工具链：MSVC **14.44.35207**（VS 2022 BuildTools）+ Windows SDK **10.0.26100.0**

### 目录结构约束（可执行）

```
src/
  Panz.Core/          纯逻辑，不引用任何 UI/Win32 窗口类型，可被 App / Helper / Cli / 测试共同引用
    Scan/                  IFileSystemScanner 接口 + DirRec + 扫描契约；NtQueryDirectoryFile 实现（MFT 留给 P1）
    Rules/                 18 大类、appmap 三形态、pending 三层推导
    Store/                 SQLite 仓储（只追加不变量）、迁移器、导出器
    Llm/                   脱敏、provider、并发与回退
    Diagnostics/           ErrorLog —— App 与 Helper 共用（两者都是 WinExe，没有控制台）
  Panz.App/           Win32 窗口 + WebView2 宿主 + JS 桥（AOT 入口，asInvoker）
    Platform/              Win32Native（P/Invoke 全集）/ AppWindow / UiSynchronizationContext
    WebView/               WebViewHost —— 唯一允许 using WebView2 的文件
  Panz.Helper/        提权子进程（AOT 入口，requireAdministrator）
  Panz.Cli/           迁移 / 对账 / 基准（控制台）
web/                       前端原生 JS，`..\..\web\**\*` 经 EmbeddedResource 打进 exe，离线零 CDN
docs/decisions/
```

硬规则：单文件 <= 300 行；单一职责；入口只做装配；按资源分包而非按技术分层分包。

两条额外的封口规矩（否则第三方依赖会漏到整个工程里）：

1. **`using WebView2` 只允许出现在 `App/WebView/WebViewHost.cs`。** WebView2Aot 是单人维护的第三方绑定，是本工程最大的单点风险；封在一层后面，将来换绑定只改一个文件。业务代码只看到 `Task` 和 `int`，不许出现 `IComObject<T>` / `RECT` / `ICoreWebView2*`。
2. **`app.manifest` 的权限级别是架构，不是配置。** App 必须 `asInvoker`、Helper 必须 `requireAdministrator`。改这两个字符串等于推翻 ADR-003 的权限模型，不是「调一下试试」的事。

### 采集层抽象（战略门，PM 第 2 条 + S4 结论）

#### 接口边界：划在「给定卷根，产出目录级 DirRec 流」

评审倾向「给定卷根，产出 `DirRec[]`」——**方向对，语义要改一处、补一处**：

```csharp
// Panz.Core/Scan/IFileSystemScanner.cs
public interface IFileSystemScanner
{
    // 该实现能否处理这个卷（NTFS? ReFS? 网络盘? 当前权限够不够?）
    bool CanHandle(VolumeTarget volume, ScanMode mode);

    // 流式产出"目录级"聚合结果
    IAsyncEnumerable<DirRec> ScanAsync(ScanRequest request, CancellationToken ct);
}
// DirRec: Path / ParentPath / Alloc / Link / SelfAlloc / FileCount / CloudCount / Denied
```

三处必须如此，不能按 `DirRec[]` 写：

1. **必须流式（`IAsyncEnumerable`），不能是 `DirRec[]`。** `DirRec[]` 是批式语义，会直接杀死 PM 的流式扫描 P0（要求边扫边出）。MFT 实现天然是批式的（一次顺序读 787 MB + 解析 80 万记录），它可以在内部批产出后**按子树分批 yield** 来适配流式接口，但接口本身不能降格。
2. **必须加 `CanHandle`。** 见下文「双实现长期共存」——上 MFT 之后不是替换，是并存，上层需要按卷选实现。
3. **产出必须是"目录级"而非"文件级"。** 两种实现产出的都是文件级原始记录，都要做路径重建 + 逆先序累加才能得到目录级。把累加放进扫描器内部，上层的规则层（18 类 / appmap）挂在流上就不用改。

约束：UI / 规则 / 存储三层**只允许依赖 `IFileSystemScanner`，代码里不得出现 `NtQueryDirectoryFile` 或任何 P/Invoke 细节**。

#### S4 结论：MVP 仍用 `NtQueryDirectoryFile`，MFT 不进 MVP

先说清楚一个被普遍忽略的事实：**上 MFT 之后，`NtQueryDirectoryFile` 实现不能删，两者长期共存。** 因为：

- MFT 需要管理员才能打开 `\\.\C:`；UAC 被拒的降级路径（`mode='degraded'`）下 MFT 根本不可用，必须回退到 NtQuery。
- MFT 只认 NTFS；ReFS / FAT32 / exFAT / 网络盘必须回退。
- 所以 MFT 是**增量**，不是**替换**。「以后换 MFT 就删掉枚举实现」这个假设是错的，接口抽象的价值因此更高（它要撑住两个实现，不是一个）。

重评估 2026-10-22 定案的四条不接理由（数据来源：当时的 MFT 阶段 0 探针记录，2026-10-22 提权实测）：

| 原理由 | 现状 | 剩余权重 |
|---|---|---|
| ① 读 `\\.\C:` 必须管理员，每轮弹 UAC 是产品级倒退 | **已失效。** `Panz.Helper` 本来就是 `requireAdministrator`，UAC 只在用户点扫描时弹一次 | **0** |
| ② 要自写 NTFS 解析器（溢出记录 / 扩展记录 / fixup / runlist / 稀疏 / WOF） | **下降但不为零。** 读文件后重估：`Dw.Mft.ps1` 已实现 USA fixup、属性遍历、`$FILE_NAME` 解析、父号去重判硬链接；**且 runlist 解码其实不需要**（只要非常驻属性头 `0x28` 的 `allocatedSize`，不需要读文件内容，探针里 runlist 只用于读 `$MFT` 自己）。真正缺的硬骨头只剩三块：`$ATTRIBUTE_LIST` 溢出跟随（C 盘 11816 条记录受影响，实测漏 7696 条路径）、扩展记录（`baseRef != 0`）跳过、活卷一致性（8 个洞带走 93882 条路径）。**但真正拦路的是口径不是工作量：WOF / 压缩 / 稀疏文件的 `$DATA.allocatedSize` 是否等于资源管理器「占用空间」这一刀没验**，而项目当初否决 `FileIdBothDirectoryInformation` 正是因为 WOF 让 `PF(x86)` 少算 215 MB——MFT 走同一条路，风险同源。本项目一贯是口径优先（阶段 0 里「AllocationSize 快路径」就是因为对 11 个文件给错值而被否掉的） | **中偏高**（口径风险 > 工作量风险；工作量估 5–8 人天） |
| ③ 只认 NTFS | **不变。** 且多卷是既定方向（计划文档 `docs/multi-volume-plan.md` 不在本仓库），多卷下必须按卷判文件系统类型并回退 → 又回到双实现共存 | **高** |
| ④ 19s→2.4s 对「一天采一次」没价值 | **已由 PM 裁定（2026-10-27）**：产品定位是**答案型工具，不追即时性**——不进入「扫得快」这个维度（那是对 WizTree 的条件反射式推荐，我们没有进入权）。但**首次启动是例外**：对外免费发布后，冷启动 17 秒（HDD 2.5–4 分钟）是唯一一次也是最贵的展示机会，稳态再快也救不回首次流失。所以速度的正确诉求是「**别在第一次打开时显得慢**」，不是「比 WizTree 快」 | **降为：只服务于首次启动体感** |

**PM 的产品定位裁定带来的直接后果**：17s 里真正要压的不是评测排名，是**首次启动那一次**。因此并行 `NtQueryDirectoryFile` 枚举这条中间路线的**优先级高于 MFT**——它不改口径、不需提权、通用，买的是首次印象。MFT 仍不进 MVP（口径风险未解除）。

**明确结论：MVP 用 `NtQueryDirectoryFile` + 采集层接口抽象，仍是正确选择。** 依据是②的口径风险未解除、③导致 MFT 只能作为增量并存（等于 MVP 多写一个采集器）、④已由 PM 裁定为「只服务于首次启动体感」。

**更便宜的中间路线（PM 强烈支持，优先级高于 MFT）**：现在 17 s 里枚举 9.5 s + 分配 7.5 s。**并行 `NtQueryDirectoryFile` 枚举**（多目录并发，IO 队列深度打满）在 NVMe 上可能把 9.5 s 压到 3–4 s，成本远低于 MFT，且通用、不需提权、**不改口径**。它买的是首次印象，不是评测排名。

#### 2026-12-07 变更：MFT 直读已接入（本节结论被推翻，理由是风险已验完）

上面「MFT 不进 MVP」的三条依据，有两条在这天被数据推翻：

- **WOF / 压缩 / 稀疏的 `allocatedSize`** —— 这一刀验完了，但结论是**不用它，改用 runlist 数簇**。
  稀疏文件（`$BadClus`、Steam 的 `data.N`）那个字段报的是卷大小或 0：C 盘实测虚报 448 GB，
  F 盘虚报 4 TB。按簇数算，稀疏 run（偏移字节数为 0）不计入，两种文件同时正确。
- **口径风险本身** —— WizTree 导出的 F 盘全量 CSV 与快照 #100 逐目录对账：111,057 个目录里
  111,055 个 `alloc` 与 `size` **字节级相等**（ADS 那一格 `stplug-in` 483,328 B 也相等），
  说明「MFT 的簇数 + 占位识别 + 路径排序去重硬链接」能完全复现现役口径。
- **「只服务于首次启动体感」** —— 这条仍然成立，但适用场景变了：HDD 上 `NtQueryDirectoryFile`
  是物理天花板（F 盘 144 万文件 / 355 s / 4 线程，磁头抖动压不下去），MFT 顺序读 1.66 GB
  是 11.25 s。并行 NtQuery 那条中间路线在 2026-11-15 已经用掉了，没有第二次提速机会。

实测结果（`src/Panz.Core/Scan/Mft/`，engine 名 `mft`）：

| 卷 | 指标 | MFT | 现役 NtQuery |
|---|---|---:|---:|
| F: | 占用(去重) | 2,661,220,515,840 | 2,661,220,515,840（相等） |
| F: | 逻辑大小 | 2,658,853,049,965 | 2,658,853,049,965（相等） |
| F: | 文件数 | 1,444,838 | 1,444,838（相等） |
| F: | 耗时 | **11.25 s** | 355 s |
| C: | 逐目录相等 | 67,265 / 68,911（97.6%） | — |

**路由仍然按卷能力，不是按用户的提权选项**：提权 + NTFS → MFT，其余（普通权限 / ReFS / exFAT /
网络盘 / 文件系统读不出来的卷）→ `NtQueryScanner`。判断全在 `CanHandle`。

**但不许静默回退**（2026-12-07 用户定）：`CanHandle` 说能走 MFT、结果卷打不开（BitLocker 锁、
句柄被独占、`FSCTL_GET_NTFS_VOLUME_DATA` 失败），**直接报错，不换引擎**。理由两条 ——
① 换引擎等于让用户面对一次慢 20 倍的扫描，而界面上没有任何地方显示「换过」；
② 同一个卷忽快忽慢、快照的 engine 又变了，事后谁也说不清「为什么这次数字不一样」
（engine 自 2026-12-07 起不再切断 delta，面板上「引擎 / 耗时」那一列是唯一线索）。所以
`MftScanner.Engine` 恒为 `mft`，`MftUnavailableException` 是
硬错误：Helper 捕获 → 记日志 → 退出码 8，App 提示「这次没扫成：<原因>」。
engine 名仍然必须写实际用上的那个 —— 它不进 delta 判据，但用户靠它解释跳变。

**2026-12-07 修订：engine 退出可比性判据。** 用户裁定「跨引擎可以对比，只有跨权限不可对比」。
`FindLatestComparable` / `PreviousInChain` / `NullChainHeadDelta` / `delta-backfill` 的链定义
从 `(root, mode, engine)` 收窄到 `(root, mode)`。理由是路由本身决定的：NTFS + 管理员 → mft，
其余 → ntquery，所以同一个卷上 engine 是 mode 的函数，唯一会变的情况是**版本升级**
（老快照 elevated+ntquery，新快照 elevated+mft）。按旧判据，升级那一刻历史直接断开，
用户看到一列「—」—— 而趋势连续性是这个产品最该保住的东西。

代价写清楚：跨越升级点的那一份 delta 会掺进引擎差异（MFT 能直读 SVI 内部，本机约 +470 MB；
`metaBytes` 口径也不同），表现为一次跳变。面板上「引擎 / 耗时」列就是为了让用户自己解释它。
**权限（mode）仍不可比** —— 那是「看得见 / 看不见」的差别，不是测量精度的差别。

**NTFS 元数据不进目录树**（`$MFT` / `$LogFile` / `$Bitmap` / `$Secure` … 加 `$Extend` 整棵子树、
以及所有目录的 `$INDEX_ALLOCATION`）：目录枚举看不见它们，一直算在 hidden 里。MFT 量得到全集
（普通权限也能量到其中 85%，见下），但为了两条引擎结果可比，只单独报 `totals.metaBytes`
给面板出卡片，不并进 `dirAlloc`。

`$Extend`（记录 11）里是 `$UsnJrnl` / `$Quota` / `$Reparse` / `$RmMetadata` / `$Repair` / `$Tops`，
F 盘合计 78,381,056 B —— 靠父链记忆化标记（`MarkMetaRecords`），判断必须排在 `IsDirectory`
之前，否则 `$RmMetadata` 这些目录会被先跳过。目录索引块（属性 `0xA0`）是每个目录自己的 B 树，
既不属于任何文件、资源管理器的「大小」也不含它，F 盘 145,950 个目录共 276,963,328 B。

两块加起来：F 盘 `metaBytes` 1.85 GB → 2.29 GB，`hidden` 2.2 GiB → 48.8 MiB。剩下那点在 MFT 里
没有主人（2026-12-07 用 `panzcli mft --audit` 逐条记录验过：未进树的记录为 0），是卷级账
（可用值取整 / boot 副本 / 压缩单元边角），占 3.7 TB 的 0.0013%。

**普通权限也能量到一部分**（2026-12-07 补，用户定「只报量出来的，不推算」）：NtQuery 拿不到
卷句柄 —— `\\.\X:` 的 `GENERIC_READ` 直接 `ACCESS_DENIED`(5)；0 访问 / `FILE_READ_ATTRIBUTES`
能打开句柄，但 `FSCTL_GET_NTFS_VOLUME_DATA` / `GET_VOLUME_BITMAP` / `QUERY_USN_JOURNAL` /
`GET_NTFS_FILE_RECORD` 全部返回 `ERROR_INVALID_FUNCTION`(1)，内核在卷设备上按访问权筛 IOCTL。
能拿的是两条侧门：

- `GetFileAttributesEx` 按名字读根目录下的元数据文件（不需要文件句柄）：C 盘 `$MFT` 825,753,600 /
  `$MFTMirr` 4,096 / `$AttrDef` 2,560 / `$UpCase` 131,072。`$LogFile` / `$Bitmap` / `$Boot` /
  `$BadClus` / `$Volume` 报 ACCESS_DENIED，`$Secure` 与 `$Extend` 子树报「找不到文件」（NTFS
  对元数据名的路径伪装）。
- 目录句柄的 `FILE_STANDARD_INFO.AllocationSize` 就是该目录的 `$INDEX_ALLOCATION`。**枚举条目里
  的 AllocationSize 对目录恒为 0**（NTFS 按 `$DATA` 报，目录的 `$DATA` 是空的），必须问句柄；
  句柄在 `DirectoryEnumerator.TryOpen` 里已经打开、也带了 `FILE_READ_ATTRIBUTES`，只多一次
  `NtQueryInformationFile`，实测全盘 10 万目录 +0.2 s（噪声内）。

C 盘实测：普通权限 `metaBytes` 1,109,092,864 B，提权 MFT 1,298,042,880 B，前者是后者的 **85.4%**。
差的 189 MB 是 `$LogFile` / `$Bitmap` / `$Secure` / `$Extend` 子树 / `$Boot`，仍留在 hidden。
`$Bitmap` 虽然能按 `clusters/8` 推（C 盘 13,701,120 B）、`$LogFile` 默认固定 64 MB，但那是推算
不是测量，**不进卡片**。同一个卷换个 mode 扫，这张卡和 hidden 会变 —— mode 是 delta 判据，
不会跨权限相减（engine 不参与，见上文修订）。

**SVI 也一并直读**（2026-12-07 补充）：原先两个引擎都跳过 `System Volume Information`、
改用 WMI 的 `Win32_ShadowStorage.UsedSpace` 补一行。MFT 不需要 ACL，能直接把里面 14 个文件
扫成真目录（C 盘 7.26 GB），所以 MFT 路径**不再注入** —— 两者同时做就是同一份字节算两遍。
`UsedSpace` 只有 6.79 GB，差 470 MB 是因为差异区不含 `Indexing` / `tracking.log` 这些文件。
`SviCoveredByVss` 从此只对 NtQuery 有效（MftScanner 已不回退，走 MFT 就不会再有这个开关）。

孤儿记录已查清（2026-12-07）：C 盘那 11,486 条不是断链，是 `C://Users//<user>//.workbuddy`
那一棵 —— 巨型目录的 `$FILE_NAME` 被 NTFS 挪进 `$ATTRIBUTE_LIST` 指向的扩展记录，而建树只读
`e.NameCount`，整棵子树（11,425 个目录 / 8.9 GB）因此消失。修好后 C 盘孤儿 91 条，其中 86 条
是 junction、5 条是 `$Extend` 子树，真断链为 0。

本 ADR 上文「17 s」「9.5 s + 7.5 s」这些数字是 2026-10 的实测，现役版本已不同。

#### S4 定义（非阻塞，只评估不实现）

- **交付物**：一份评估结论（更新 MFT 阶段 0 的结论记录，或新开一份 ADR）。不实现任何生产代码，只跑探针。
- **执行顺序（评审调整，已定）**：
  1. **先验证并行 `NtQueryDirectoryFile` 枚举**（NVMe 与 HDD 各能到多少秒）。**它是唯一不切断历史的提速路线**（并发度不是 engine 标识，历史零代价），且直接解决「首次印象」问题。这条路通了，17 s → 6–8 s，MFT 的必要性大幅下降。
  2. **MFT 排在其后，且不进 MVP**（PM 意见 + 我的口径风险论证）：WOF 口径风险与当初否决 `FileIdBothDirectoryInformation` 同源，**任何动到口径的提速都不值得在 MVP 赌**。
- **必须回答的三件事**：
  1. **（第一优先）并行 `NtQueryDirectoryFile` 枚举**在 NVMe 与 HDD 上各能到多少秒；且必须验证它与串行版对同一棵静止目录树**逐目录六字段差异为 0**（这是判定「并发度非 engine 标识」的实证依据，不能只靠推理）。
  2. WOF / 压缩 / 稀疏文件的 `$DATA.allocatedSize` 是否等于资源管理器「占用空间」。**这一刀不验，MFT 永远不能进生产**（与当初否决 `FileIdBothDirectoryInformation` 同源）。
  3. 活卷一致性兜底策略：8 个洞带走 9.4 万条路径，生产上是重扫、标记还是丢弃。
- **成本**：2 人天。
- **明确：S4 不阻塞 Phase 2，但见下节——它是 v1.0 发布前的门禁。**

#### 2026-10-29 实测补充：C# 串行 `NtQueryDirectoryFile` 已跑通全盘

`Panz.Core.Scan.NtQueryScanner` 与脚本版在**同一会话、同一时刻**对 C 盘做 A/B：

| 指标 | C# | 脚本版 |
|---|---|---|
| 目录 / 文件 | 91,550 / 475,628 | 91,550 / 475,628 |
| `Alloc`（含硬链接重复） | 111,541,493,760 | 111,541,497,856（差 1 簇，属扫描间变化） |
| `Link` | 15,542,407,168 | 15,542,407,168 |
| denied（原始路径） | 23 | 23 |
| 枚举 / 分配 | 7,143 / 328 ms | 7,528 / 112 ms |

**`engine` 值不变（`ntquery`）。** 换语言没换 API、没换口径，`(root, mode, engine)` 三元组不受影响，
用户历史趋势不会断 —— 这正是「修正一」要保护的场景，现在有了实证。
（2026-12-07：engine 已退出可比性判据，跨引擎不再切断历史，见 §MFT 修订。）

**口径与卷实际占用自洽**：去重后 91.55 GB，卷已用 98.7 GB，缺口 7.15 GB ≈ 卷影副本 6.851 GB + NTFS 元数据 + denied 目录内含。不是「算出一个更大的数没法解释」。

**性能不要误读**：7.5 s 是热缓存，ADR 里那个 17 s 是冷缓存，不可横比。
同一会话内 C# vs 脚本版是持平（枚举快 5%，分配慢 216 ms 因为没并行，总时间快 2%）。
「并行枚举把 17 s 压到 6–8 s」这个目标**尚未用冷缓存基线验证**，不能宣称达成。

详见 `docs/impl/S4-full-disk-ab.md`。

#### 引擎冻结门禁：引擎选型必须在对外发布前定死（PM 提出，架构采纳并修正两处）

PM 提出的约束（原文精神）：可比性三元组是 `(root, mode, engine)`，**换引擎会切断每个已有用户的历史趋势，而历史无法重扫、断点不可修复**。历史连续性是本产品唯一的护城河（趋势对比是这个品类公认唯一值得付费的理由）。因此**引擎决策是发布前的门禁项，不是发布后的优化项**——不能带着「以后再优化」的想法发布。

> **2026-12-07 作废**：用户裁定「跨引擎可以对比，只有跨权限不可对比」。判据收窄为 `(root, mode)`，
> 换引擎不再切断历史，跳变由面板「引擎 / 耗时」列解释。下面「修正一 / 修正二」保留作为当时口径边界
> 的推导记录（`engine` 值的定义仍然有效，只是不再参与可比性）。

**我接受这条约束，但必须修正两处，否则它会不必要地锁死我们自己：**

**修正一：`engine` 标识的是「口径实现」，不是「性能实现」。**

这是关键区分：

| 变更 | 是否改变口径 | `engine` 值是否变 | 是否切断历史 |
|---|---|---|---|
| 串行枚举 → **并行枚举**（同一 `NtQueryDirectoryFile` API，只改调度） | **否**（取数路径与语义完全不变） | **否**（仍为 `ntquery`） | **否** |
| 枚举实现 → **MFT 直读**（改了取值路径，$DATA.allocatedSize 语义可能与资源管理器不同） | **是**（这正是口径风险所在） | **是**（`mft`） | **是** |

→ **PM 最担心的场景（发布后上并行枚举）实际上不会切断历史**，因为并行化不改口径。真正会切断历史的只有换到 MFT 这类改了取值语义的实现。字段命名上建议用 `engine` 表示口径实现，`concurrency` / `engine_rev` 单独记性能实现与版本。

**修正二：可比性的判定门是「A-B 对账结果」，不是引擎名本身。**

引擎名不同 ≠ 数据不可比。若新引擎通过了逐目录六字段 A-B 对账（差异为 0，或全部可归因于 ADR-001 坑 5 声明的预期差），**则两个引擎产出的数字相同，跨引擎 delta 有效，不需要断点**。这条正好复用 PM 自己排 RICE 第 2、已升为 P0 第 7 项的那套对账资产。

**因此落地为三条：**

1. **引擎选型在 v1.0 发布前定稿并冻结。** S4 的评估必须在发布前完成；若并行枚举可行且通过 A-B 对账 → **发布前落地**；若不可行 → 接受 `NtQueryDirectoryFile` 并冻结，**不带「以后再优化」的前提发布**。
2. **跨 engine 的 delta 是否允许，由切换时的 A-B 对账结果决定**：对账通过 → delta 连续，并在快照元数据里留一条 `engine_switch_verified` 事件（审计可追溯）；对账不通过 → 按 PM 要求标断点 + 明确说明原因，**绝不静默把两种引擎的数据算成一个 delta**。
   **2026-12-07 用户裁定作废这道门禁**：跨引擎一律连续，不做 A-B 对账前置条件；那次跳变由面板「引擎 / 耗时」列解释。见 §MFT 那节的修订。
3. **换引擎时对新旧实现各跑一份快照并做 A-B 对账，把可归因差值公开出来**（PM 的第 3 条建议，采纳）。这样即使出现断点，也是可解释的断点，不是神秘的断点。

**唯一允许的例外**：发现口径 bug 必须修。此时按第 2 条的「不通过」分支处理（标断点 + 说明），而不是静默切换。

**`engine` 取值边界的硬定义（评审要求精确化，防止将来误判）：**

> **`engine` 只标识「采集口径」= 数据源 + 取值规则。并发度是实现参数，不是 engine 标识。**

- 属于 `engine` 的变更：数据源变了（目录枚举 → MFT 直读）、取值规则变了（AllocationSize 快路径的开关、WOF 自证判据的改动、硬链接去重规则的改动）。
- **不属于** `engine` 的变更：并发度、缓冲区大小、IO 优先级、调度策略、批量大小——这些记在 `concurrency` / `engine_rev` / 采集参数里。
- 判定口诀：**如果两个实现对同一棵静止的目录树会产出不同的数字，那才是新 engine。**

#### 退路：如果将来真的必须换引擎，有没有桥接方案（评审问，已答）

评审给了两个方向，我评估后给出**改良版**，因为它比两个原方案都更能保住产品真正值钱的那部分。

**① 锚点法（评审方案 A）——可行，但它是标注不是桥接。**
切换时用旧引擎扫最后一次作为锚点。机械上毫无难度，但 delta 跨越锚点仍然是 `NULL`，历史并没有接上。它的价值是**把「神秘断点」变成「可解释断点」**，仅此而已。

**② 双跑对账法（评审方案 B）——可行，且是唯一真能保住连续性的路径。**
即本 ADR 修正二已经写进去的那条：新旧各跑一份，逐目录六字段对账，差异为空 → 跨 engine delta 有效，无需断点。

**③ 台阶法（我建议采用，是 ② 在工程上的完整形态）**

②只回答了「差异为空怎么办」。差异**不为空**时（例如 MFT 能看见 `System Volume Information` 内部而枚举看不见），直接允许跨 engine delta 会造成一个假的增长尖峰——用户会以为磁盘一夜之间涨了 6.851 GB。正确做法是把这次跳跃从「变化」里剥离出来：

1. 切换时**新旧引擎各扫一次**，两次尽量贴近（间隔 < 1 分钟，降低真实变化混入）。
2. 计算 `engine_shift = S_new − S_old`，**逐目录**落库为一条独立记录（`engine_shift_events`），**不写进 delta**。
3. 差额必须**可归因**：按目录拆开，能说清每一块是什么（还原点 Y GB、受保护目录 N 项）。**残差（无法归因的部分）不为零 → 判定桥接失败**，退回断点。
4. 趋势图在切换点画一个**显式标注的台阶**：「引擎切换：新增可见 X GB（还原点 Y GB、受保护目录 N 项）」。台阶之后的 delta 走新基准。

**这样保住的是斜率的连续性，只有水平面跳一次，而且跳多少是明说的。** 趋势（本产品的价值所在）不受影响，水平面的跳跃也不骗人。

**④ 可行性前提（这条让方案③确实可做）**：旧引擎实现必须长期保留——而它**必然**保留，因为 UAC 降级路径与非 NTFS 卷都依赖 `NtQueryDirectoryFile`（见上文「MFT 是增量不是替换」）。所以**双跑对账在任何时候都跑得起来**，不存在「旧实现已删、无法对账」的情况。

**⑤ 与 NFR-7 是同一套代码路径（复用，不重复造）**：引擎切换差额解释与提权差额解释是同一件事的两个实例——**两个口径的差额必须显式解释**。实现上共用「差额归因器」，输入是两份快照 + 一组归因规则，输出是「X GB，其中还原点 Y GB、受保护目录 N 项」。一次实现，两处复用。

**⑥ 如果连台阶法都不可行**（差异无法归因、残差过大）→ 明确写死：**换引擎 = 接受断点 + 必须在发布说明中提前告知用户**。让这个代价在决策时是可见的，而不是上线后才发现。

### 非功能硬约束（PM 给，验收项不是建议）

以下六条写进 Spec 作为**验收项**，每条都要有对应用例：

| 编号 | 约束 | 落地位置 |
|---|---|---|
| NFR-1 | 首帧 <= 1.5 s | UI 首帧在扫描**开始前**就渲染（先显示上次快照 + 进度骨架），不等第一条数据。注意：MFT 实现（若 P1 上）首批数据延迟是 2.4 s 量级，但这不违反 NFR-1，因为 UI 首帧不依赖它 |
| NFR-2 | 扫描全程 UI 主线程阻塞 <= 16 ms | 采集/打标/落库全部在工作线程；UI 只接收批量增量（每 200 ms 一批） |
| NFR-3 | 扫描进程空闲优先级 IO | `PROCESS_MODE_BACKGROUND_BEGIN` + `FileIoPriorityHint`（**不需要管理员权限**） |
| NFR-4 | 不得并行扫多卷（SSD 与 HDD 互抢 IO） | 全局串行 + 同卷 mutex（见 ADR-003 §2.2） |
| NFR-5 | 不自提权；单次 UAC 显式询问；**拒绝后降级为「部分可见」并在 UI 明确标注不可见范围** | ADR-003 §4；降级快照的 `denied` 目录清单必须在 UI 可展开查看 |
| NFR-6 | **同卷不得混跑管理员 / 普通权限**（混跑会让差异一次性补全，delta 全是假的；`deniedCount` 跨引擎对比已失真过一次） | ADR-002「不变量 6」：`snapshots` 记 `mode` + `engine`，`delta` 只在同 `root` + 同 `mode` 之间算（**engine 自 2026-12-07 起退出判据**，见 §MFT 那节修订），否则写 `NULL` 并在 UI 明确提示「本次变化量不可比」 |
| NFR-7 | **提权差额必须显式解释**（**P0 正式功能，不是提示文案**） | 用户做了一次提权扫描后必须给出「本次提权比日常系列多看到 X GB（其中还原点 Y GB、无权限目录 N 项）」，X / Y / N 均为动态计算值。**禁止出现两个未解释的相差数字。** 这条把权限缺口从缺陷变成功能点——它是用户第一次真正看懂「资源管理器口径 vs 磁盘分析工具口径」差在哪的地方 |

NFR-6 的防护机制（评审要求的两部分，都已落）：
1. **卷级记录采集时的权限级别** —— `snapshots.mode`（`elevated` / `degraded`）+ `snapshots.engine`。
2. **权限级别变了就在 UI 明确提示本次 delta 不可比** —— `delta` 落库时就写 `NULL`，UI 读到 `NULL` 即显示提示，不是靠 UI 自己判断。

### 交付约束：对外免费发布（新增）

之前所有设计默认自用，现改为对外免费发布。**PM 扒到的付费边界（系统盘扫描 % / 删除清位）不适用，不得设计任何付费分层。**

| 项 | 约束 | 落地 |
|---|---|---|
| **最低 OS** | **评审已拍板** | **支持**：Win11（全版本）、**Win10 1809+ 的 LTSC 与 Enterprise**。**不支持**：Win10 消费版（2025-10-14 已 EOL）、Win8.1 / Win7、以及任何 .NET 10 不覆盖的分支。安装器检测到不支持的 OS 时**必须明确提示原因并中止**，不许静默失败或装完才报错。**对外表述写「Windows 11 / Windows 10 LTSC·Enterprise（1809+）」，不得笼统写「支持 Win10」**。此条已进安装器验收用例 |
| **WebView2 Runtime** | Win10 不自带（Win11 自带） | 安装器必须引导安装：**Evergreen Bootstrapper 优先**（约 150 KB 引导器，需联网），失败则提示手动安装；另提供 Fixed Version 离线包作为独立下载项。代码侧必须处理 `CoreWebView2Environment.CreateAsync` 失败（Runtime 缺失）→ **明确报错，绝不白屏** |
| **无管理员环境** | 公司机器可能无管理员 | 安装器分两种模式：**(A) 管理员安装** → Program Files + 计划任务；**(B) 用户级安装** → `%LOCALAPPDATA%\Programs\`，不写 Program Files。注意此处 (A)/(B) 与 ADR-003 §3.1 的权限方案 (a)/(b) **不是同一组概念**——权限方案已裁定为 (b)（计划任务默认当前用户权限），因此在安装模式 (A) 下计划任务同样以当前用户权限创建；只有用户在设置里主动开启「日常采集也提权」（可选项）时才申请 `highest privileges`，且该选项在非管理员组成员环境下不可用 → 明确提示不可用，安装不中断 |
| **UAC 被策略禁止** | 不只是"用户点否" | 某些环境 UAC 提权根本不可用。`ShellExecuteEx` 返回失败时统一走降级路径，与"用户点否"同一处理 |
| **崩溃上报** | 独立开关，默认关闭；**载荷必须剥离路径** | **实现形态必须改（见下）：只发「崩溃签名」，不发 minidump。** 禁止包含：文件路径、文件名、命令行参数、用户名、机器名、磁盘内容。同意前零外发，dump 只落本地 |
| **更新检查** | **无开关，手动点击才请求**（2026-11-16 改） | 不做后台自动检查，不做静默版本检查。**原定「独立开关、默认关闭」已撤销**：唯一触发点是用户点「检查更新」，不点就零请求 —— 加一个默认关的开关等于让这个功能默认不可用，而它本来就不违反「零联网」 |
| **卸载** | 干净卸载 | **评审已拍板**：三选（**保留历史 / 一并删除 / 导出后删除**），**默认保留**。注册表项、日志、临时文件一律清干净。理由：历史快照是不可再生资产（PM 非功能 P0），默认静默删除在语义上是灾难 |
| **代码签名** | **必须做，已进 MVP** | 第三方实测：某未签名桌面应用 Windows 安装完成率 **~62%**（近四成用户在安装这一步流失）。路径优先级：**SignPath Foundation（开源免费，OV 级，需审批且有 star/下载量门槛）优先，不通则买 OV（约 $70–300/年）**。**EV 不划算**：**2024 年起 EV 已不再有 SmartScreen 即时豁免**——EV 与 OV 都要走声誉积累，EV 只是数周 vs 数月，却贵 3–5 倍。这条认知要写进 ADR 是因为很多人还停留在「EV 能立即免警告」的旧印象。Azure Trusted Signing $9.99/月虽最便宜，但**限 US/CA/EU/UK 主体，国内不可用** |
| **更新机制** | 要有自动更新或至少更新检查 | **不做后台自动检查**（会与"默认零联网"冲突）。只在「关于」页提供用户主动点击的「检查更新」。发布物就是一个 exe，实现 = 拉 JSON manifest → 下载 → **校验签名/哈希后替换**（不校验就替换是供应链风险）。Delta 更新不做（8–15 MB 全量可接受）。约 2–3 人天。<br>**2026-11-16 实现进度**：只做了「拉 manifest + 比版本 + 打开下载页」（`Platform/UpdateChecker`，清单地址 `https://winshir.com/panz/latest.json`，官网未上线时必然失败）。**下载 / 校验 / 替换一段没做**——安装包还没签名，静默下载并运行未签名 exe 是供应链风险，签名到位后再补。开关已按 2026-11-16 的决定取消（见上表「更新检查」行）。<br>**2026-11-23 变更**：Panz 站独立到子域名，清单地址改为 `https://panz.winshir.com/latest.json`、下载页 `https://panz.winshir.com/`。理由是清单的 `no-cache` 与页面的长缓存各落在自己域名下，不跟公司站共用按路径的缓存规则。地址编进 exe，发布后不可改。<br>**2026-12-06 变更（双源）**：`panz.winshir.com` 尚未备案，单源等于检查更新永远失败，因此改成「主源失败回退 GitHub」。主源仍是 `https://panz.winshir.com/latest.json` —— 备案后把文件放上去即自动启用，**客户端不发版**，这是双源唯一的目的。备源是 GitHub Releases API `https://api.github.com/repos/winshirhq/panz/releases/latest`，下载页兜底改为 `https://github.com/winshirhq/panz/releases/latest`。主源连接超时单独压到 2 秒，因为未备案域名是**连接挂起**而不是快速拒绝（实测直连无响应），沿用默认 10 秒会让用户每次干等；主源失败一次后本次进程内不再重试。下载地址白名单不变，仍只允许 `winshir.com` / `github.com` / `objects.githubusercontent.com`。**GitHub 的 `body` 不当更新摘要用**：它是整段发布说明（两个产物的区别、安装路径、未签名提示），塞进「关于」那一行会把弹窗撑成四行，而且没有一句是「这次改了什么」；想读全文点「打开下载页」即可。主源的 `notes` 字段是专门为这一行准备的短句，仍然显示。<br>**2026-12-06 变更（备源改道）**：备源从 `api.github.com` 换成 `https://github.com/winshirhq/panz/releases/latest` 的 302。原因是那个接口未认证限速 **60 次/小时/IP**，共用出口 IP 的几个人一起点就打满 —— 当天实测 `rate_limit` 返回 `remaining: 0`，检查更新稳定报「查询太频繁」。改法是不读 JSON、只要响应头里的 `Location`（`/releases/tag/v0.2.0`），从中取版本号；语义与接口的 `releases/latest` 相同（跳过 draft 和 prerelease），不消耗配额，也不需要另外维护一份清单。发布页地址顺手当「打开下载页」的目标。代价是依赖 GitHub 的 URL 形状 —— 解析不出来就报 `bad-manifest`，绝不报「已是最新」。 |
| **所有网络出口** | **各自独立开关，默认全部关闭** | 见下节「网络出口：三分而非一分」 |

### 网络出口：三分而非一分（PM 裁定）

PM 要求：网络出口必须**各自独立、各自默认关闭，不得合并成一个总开关**。理由是具体的——一个愿意开崩溃上报帮我们改进的用户，不一定愿意让 AI 看到他的目录名；反之亦然。合并开关逼用户做「全开或全关」的选择，而按主画像（开发者）他大概率选全关，那两个能力都拿不到。

| 开关 | 默认 | 关闭时行为 |
|---|---|---|
| ① 档 2 BYOK（发往用户自选 provider） | 关 | 零请求 |
| ② 崩溃上报 | 关 | 零请求；未同意时 dump 只落本地 |
| ③ 更新检查 | **无开关**（2026-11-16 改） | 不点即零请求。原定的开关已撤销，理由见上表「更新检查」行 |

### 崩溃上报的载荷形态：AOT 下必须只发「崩溃签名」，不能发 minidump

PM 的约束是「载荷必须剥离路径，栈帧含路径字符串必须剥离或整体丢弃」。**这条在 AOT 下比想象中更难，也更重要，必须把实现形态一起定死：**

- 本客户端是 NativeAOT 单文件 exe。**AOT 下的崩溃是本机崩溃（native crash），不是托管异常**——默认的托管栈信息本来就很少，要靠 `StackTraceSupport` 与 PDB 才有可用栈帧。
- 若采用常规做法上传 **minidump**，那是一份**内存快照**，天然可能包含路径字符串、甚至文件内容片段。**minidump 无法在发送前可靠地脱敏**——这与 PM 的载荷约束直接冲突。

**因此定死：只发「崩溃签名」，不发 minidump。** 载荷构成为：

| 字段 | 是否发送 | 说明 |
|---|---|---|
| 产品版本 / OS 版本 / 架构 | 是 | 定位必需 |
| 崩溃模块名 + 崩溃地址（RVA） | 是 | **本地符号化**为函数名后再发，只发函数名 |
| 异常类型名 | 是 | 只发类型名 |
| 异常消息（message） | **否** | **消息里最可能夹带用户路径，一律不发** |
| 栈帧的函数名序列 | 是 | 函数名不含用户数据 |
| 文件路径 / 文件名 / 命令行 / 用户名 / 机器名 / 磁盘内容 | **否** | 硬禁止 |
| minidump | **否** | 硬禁止（无法可靠脱敏） |

代价要写明：**诊断信息弱于完整 dump**，现场某些崩溃只能定位到函数级。这个代价是隐私约束换来的，接受。若将来确需 dump，必须另开 ADR 并解决"内存快照可脱敏"这个前置问题（目前无解）。

### 流式约束（PM 第 3 条落地）

- 扫描全程 UI 主线程阻塞 <= 16 ms；首帧 <= 1.5 s。
- 「边扫边打标」意味着规则层挂在采集流上，与枚举**分线程**（有界队列），避免打标 CPU 占用拖慢枚举。
- **进度条走枚举进度**（评审已裁决，采纳架构侧建议）：枚举进度更平滑；Top 应用榜单独标注「基于已打标 X%」，两个进度分开呈现，不混成一个数。
- **进度条不得在打标未完成时显示「100% / 完成」**（PM AC-19）：枚举结束而打标 < 100% 时，必须停在显式标注的「正在归类」态并显示已打标百分比；**「完成」只在两者都结束时出现**。Top 榜那句「基于已打标 X%」是给 Top 榜的标注，进度条本身不得靠它免责。

### 打标是派生的：每日计划任务可以只做采集（评审要我验的数，已验）

**结论：成立，但必须靠 S6 实测收口，不能靠估算拍板。**

现存项目的实测数据（PowerShell 5.1，优化后，来源 `docs/archive/REFACTOR.md` §7.2 L2 埋点（该文件不在本仓库））：

| 构建阶段（单份快照，稳态） | 耗时 | 是否属于「打标」 |
|---|---:|---|
| 启动 + 读 ndjson + 过滤（14 MB `ConvertFrom-Json`） | 1 277 ms | 否（I/O，换 SQLite 后会大幅下降） |
| **最新：归属 + 分组（第 1 遍）** | **831 ms** | **是** |
| 差异 `New-DiffPayload` | 927 ms | 否（派生计算） |
| 分组变化量 `New-GroupDelta` | 1 880 ms | 混合 |
| ├ **最新：第 2 遍 归属** | **704 ms** | **是（重复劳动）** |
| ├ 最新：第 2 遍 序列化 | 1 383 ms | 否 |
| └ 最新：第 2 遍 pending 扫描 | 87 ms | 是 |
| 写盘 | 63 ms | 否 |

交叉校验：`AGENTS.md` 记「11 份重建约 60 秒」≈ 5.5 s/份，`REFACTOR.md` §7.1 记「空历史全量重建 13 份 74.45 s」≈ 5.7 s/份，两个独立来源一致。

**三条读数：**

1. **归属打标本身 = 831 ms（第 1 遍）+ 704 ms（第 2 遍）= 1 535 ms。它已经被打了两遍。** 现有实现跑了两遍归属，这是纯浪费；重写时只打一遍并缓存结果，省一半。
2. **但「打开 UI 时按需做完整 build」不止是打标**：还要加差异计算 927 ms + 序列化 1 383 ms，PowerShell 口径合计约 **3.1 s**。所以不能只看打标那一项就下结论。
3. **C# 重写后预计显著低于这些数，但这是估算不是实测。** 我不承诺「< 2 s」——这正是 S6 要验的。

**因此的架构决策：**

- **采纳「每日计划任务只做枚举 + 追加原始行，不做打标」**，理由成立：打标依赖 `appmap.json` 规则表，规则变了结果就变，每日预先打标反而会积累基于旧规则的过期结果。
- **兜底（不依赖 S6 结果）**：即使按需 build 偏慢，也把计算**懒到视图级**——用户首次打开「按应用」才算按应用的聚合，首次展开某目录才算该层，而不是打开即全算。这条把最坏情况的体感从「每次打开等 3 s」降到「首次点某个视图等一小会儿」。
- **S6 必须实测并回写本 ADR**：单份按需 build 实测值 < 2 s → 维持上述方案；> 2 s → 每日做增量打标，但必须实现「规则变更后历史打标失效 → 重建」的路径（项目已有该流程，不得丢弃）。

**pending 的时序变化（评审提醒的坑，已处理）：**

每日任务不做 build → pending 不产生 → 用户打开 UI 时才冒出来。这个变化对「一轮一停」复核流程的影响及处置：

- **判断：这是改善不是问题。** pending 依赖当前规则表，每日预先生成会积累一批基于旧规则的过期 pending；按需生成意味着 pending 总是基于当前规则。
- **但必须解决 pending 的稳定身份问题**，否则每轮 build 重新生成会冲掉用户已复核一半的进度。处置：把用户已复核的判定**落库**为 `dir_attribution.confidence='manual'`（ADR-002 已有该表与该字段），build 生成 pending 时**先查已复核表再产出**。
- 这条要写进 Spec，不能等实现时才发现。
- 顺带印证选型：托盘常驻（PM 第 6 条）会让进程长期在内存里，AOT 约 10 MB 工作集 vs 自包含 .NET 的 80 MB+ 常驻 —— 这是选 AOT 的又一条理由。

### 目录树懒加载的宿主能力：`childCount` / `childAlloc`（答复设计侧 R-2：能做，成本约等于零）

**结论：能做，且不需要为它付出任何扫描期成本。不加人天，并入 Core.Scan 的 9 人天。**

理由不是估算，是现成代码里已经有那个循环。现存 `lib\Dw.Scan2.ps1` 的逆先序累加（第 569–584 行）已经在遍历每一条父子边：

```csharp
for (int i = dirs.Count - 1; i >= 0; i--) {   // 逆先序：子必先于父
    DirRec p = dirs[pi];
    p.Size  += r.Size;      // 已有
    p.Alloc += r.Alloc;     // 已有
    p.Files += r.Files;     // 已有
}
```

`childAlloc` 只要在同一个循环体里再加**一次加法**：`p.ChildAlloc += r.Alloc` —— 同一条边、同一个已经在寄存器里的值，多一个 long 累加器。81k 条边 = 81k 次加法，**量级是微秒**，对照 17 s 的扫描耗时等于零。

`childCount` 同理：`childCount = ChildDirs + OwnFiles`。`OwnFiles`（直接文件数）已经是 `DirRec` 的现成字段（第 53、563 行）；`ChildDirs`（直接子目录数）在同一个循环里 `p.ChildDirs += 1` 即可，一次自增。

**三项定义（写给实现者，不得自由发挥）：**

| 字段 | 定义 | 口径 |
|---|---|---|
| `child_dirs` | 直接子目录数（不含孙） | 计数 |
| `own_files` | 直接文件数（已有 `OwnFiles`） | 计数 |
| `child_count` | `child_dirs + own_files` = 展开这一层会出现多少行 | 计数 |
| `child_alloc` | Σ 直接子目录的 `alloc`（子树口径）+ Σ 直接文件的 `alloc` | 去重后占用 |
| `self_alloc` | 该目录自有文件的去重后占用 —— **ADR-002 schema 已有该列**，无需新增 | 去重后占用 |

**恒等式（免费的自检，写进不变量 5 的常驻对账用例）**：`alloc == self_alloc + child_alloc`，`link` 同理。硬链接去重是按 FileId 全局判定的，首次出现的那条路径计入 `alloc`、其余计入 `link`，而每条路径只属于唯一一个目录 —— 所以这个划分是**精确可加的**，不是近似。这条恒等式一旦不成立，说明去重或累加有 bug，比任何 UI 表现都早发现。

**内存代价**：新增只有 `child_dirs`(int32) + `child_alloc`(int64) = 12 B/目录 × 81k ≈ **1 MB**（`self_alloc` / `own_files` 本来就在 schema 里）。

**历史快照怎么办（唯一需要动脑的地方）**：

`child_*` 是新列，25 MB ndjson 迁进来的老快照没有值。两条路都不违反 ADR-002 不变量：

- ❌ 不许用 `UPDATE` 回填老行 —— 违反不变量 1（INSERT-only）。
- ✅ **在迁移器插入时顺手算出来**：迁移器本来就要读全树、建 `parent_of`、做一遍累加，在那同一个循环里多两行就能算出 `child_dirs` / `child_alloc`。这是**首次插入，不是改写已有行**，不违反任何不变量。

→ 结论：**迁移过来的老快照也有数字，设计侧不需要做「—」降级。**

**一条提醒（不阻塞，但设计侧要知）**：极少数目录直接文件数极大（构建产物目录、日志目录可达十万级）。`child_count` 显示十万是对的，但展开时不应真的渲染十万行 —— 建议文件数超过阈值时折叠成一行「N 个文件 · X GB」。这条属设计侧决定，架构只保证数字给得出。

### 差额归因器的归因项：能拆，但桶的名字要按实测改（答复设计侧 R-3）

**结论：能拆，且每一项都是可测事实，不是猜的。但「受保护目录」这一桶的语义必须改，否则会拆出一个恒为空的桶。**

先说为什么必须改。提权差额 = `S_elevated − S_normal`，它的来源只有一种：**普通权限下枚举不到、提权后枚举到的目录**。而「受保护目录」（TrustedInstaller 拥有的那类，如 `Program Files\WindowsApps`）提权后**仍然进不去** —— 它不产生差额，把它放进归因表会得到一个恒为 0 的行，那正是要禁止的「假拆分」。

本机实测的 7 个拒访分支（来源 `data\vol_C\summaries\2026-10-25_1736.digest.json` 的 `deniedBranches`，23 个拒访点的已知祖先）：

```
C:\System Volume Information                                        → 系统还原点
C:\Windows\System32\config                                          → 受保护系统目录
C:\Program Files\Windows Defender Advanced Threat Protection\...     → 受保护系统目录
C:\ProgramData\Windows Master Store                                 → 受保护系统目录
C:\ProgramData\Microsoft\Windows                                    → 受保护系统目录
C:\Windows\ServiceProfiles\LocalService\AppData\Local               → 服务账户配置
C:\Windows\System32\LogFiles\WMI                                    → 受保护系统目录
```

按此实测，归因器输出**四个桶 + 残差**，不是三个：

| 桶 | 识别依据 | 是否可测 | 本机实测 |
|---|---|---|---|
| ① 系统还原点 | 路径前缀 `System Volume Information` | ✅ 路径固定，可靠 | 6.851 GB / 5 个还原点（`benchmark\mft_phase0_verdict_2026-10-22.md`） |
| ② 服务账户配置 | 路径前缀 `Windows\ServiceProfiles\*` | ✅ 路径固定，可靠 | LocalService 分支 1 条 |
| ③ 受保护系统目录 | 路径前缀落在 `Windows\` / `ProgramData\Microsoft\Windows\` / `Program Files\*` 等受保护区域 | ✅ 路径可识别 | 5 条 |
| ④ 其他用户数据 | `C:\Users\<非当前用户 SID>`、`$Recycle.Bin\<非当前用户 SID>` | ✅ 与当前用户 SID 比较即可 | 本机单用户，0 条；多用户机器会出现 |
| **残差（未归因）** | 以上都不匹配 | — | 预期常态非零 |

**归因 = 路径规则表 + 实测错误码，两层都硬：**

1. 扫描时对每个枚举失败的目录**记下 NTSTATUS / Win32 错误码**（`STATUS_ACCESS_DENIED` / `STATUS_SHARING_VIOLATION` / …）。这是**实测事实**，不是事后猜。
2. 提权扫描后，把「上次拒绝、这次成功」的目录集合拿出来，按上表前缀规则分桶，并按错误码给每个桶一条副标签。

所以设计师拿到的结构是：

```jsonc
elevationDelta: {
  total: 26520000000,          // 与 UI 上两个数字之差严格相等，不允许对不上
  items: [
    { name: "系统还原点",           bytes: 7356731392, dirs: 1,  errTag: "ACCESS_DENIED" },
    { name: "受保护系统目录",       bytes: 12348000000, dirs: 5,  errTag: "ACCESS_DENIED" },
    { name: "服务账户配置",         bytes:  812000000, dirs: 1,  errTag: "ACCESS_DENIED" },
    { name: "其他用户数据",         bytes:           0, dirs: 0,  errTag: null }   // 为 0 时前端不渲染该行
  ],
  residual: 6016000000          // 未归因，前端如实显示
}
```

**前端不得自行判定成败**（与设计侧红线一致）：`residual` 由后端给，前端只负责显示。

**残差在两个场景下的判据不同，别用一个规则套两处（这是我必须显式写清的）：**

| 场景 | 残差 ≠ 0 意味着 | 处置 |
|---|---|---|
| NFR-7 提权差额 | **常态**。总有一批路径无法归入任何命名桶 | 如实显示 `未归因 0.4 GB`，warn 字色。**不算失败**，不阻断任何功能 |
| §5.1 引擎台阶 | **桥接失败**。引擎切换的差额必须 100% 可归因到「口径变了」这一件事，否则说明还有未知差异 | 退回断点，不建台阶 |

**一条额外的交叉校验通道（免费）**：`hidden = 卷级 used − Σ已记录目录 alloc`。提权后多读到目录，`hidden` 就会等量减少。所以 `Σ(归因项) + residual` 应当 ≈ `−Δhidden`。（NTFS 元数据那部分是个稳定的小常数）。这条来自 `digest.json` notes 里已写明的机制，实现时拿来当归因完整性的自检，比只靠规则表可信。

> **2026-12-07 修订**：hidden 现在还要再减「预留存储」和「NTFS 元数据」两项（量到才减），
> 见 `DashboardExport.Hidden()`。元数据也不再是「稳定的小常数」—— MFT 直读是全集，
> 普通权限只量到约 85%，换权限扫这一项会变。

### A-B 对账从开发资产升为用户可见功能（WizTree 也在宣称同样的话之后）

**背景**：设计侧联网调研拿到 WizTree 官网原话两条 —— 「WizTree 报告的总分配空间实际上与 Windows 报告一致」「Unlike similar applications, WizTree correctly handles hard linked files (doesn't count them more than once)」。**这正是 Spec §1.1 差异化第 1、2 条在宣称的东西。**

**我的判断（与评审、设计侧一致）：「对得上」是入场券，不是差异。** 一个免费、5 秒、人人推荐的对手已经在官网上写了同样的话，我们再写一遍等于没写。真差异是**我们敢把对账过程交到用户手里复跑**。

**因此 A-B 对账从「开发侧回归集」升级为「用户可主动触发的功能」，+3 人天（WBS 已列）。设计：

- **对账比的是两条独立代码路径**：快路径 = `NtQueryDirectoryFile(FileIdFullDirectoryInformation)` 单遍枚举；参考路径 = 逐文件 `CreateFile` + `GetFileInformationByHandleEx(FileStandardInfo)` 取 `AllocationSize`。同一棵树、同一个量，两条互不相干的实现。**这抓的是我们的解析 bug**（结构体偏移、硬链接去重、云占位、WOF），不是抓「AllocationSize 对不对」。
- **「AllocationSize 就是资源管理器显示的占用空间」这一层，不是每次对账能重验的** —— 它是阶段 0 用 11 个文件人工核对得出的结论（也是当初否决 `FileIdBothDirectoryInformation` 的判据）。**所以 UI 上不许写「与资源管理器差 0.0 GB」，只能写「与逐文件参考实现差 X」**。写前者是把一次性人工核对说成每次可复验的机器保证，属于编数据。
- **两种模式**（字段名是 `scope` 不是 `mode` —— `snapshots.mode` 已是权限级别，撞名会出事）：
  - **抽样对账（默认，快）**：按占用分层抽 N 个目录（目标覆盖**可比子集**占用 ≥95%），耗时秒级。结果面板必须同时显示**覆盖率**，不许只报差额。
  - **全量对账（用户手动触发，慢）**：HDD 上会很久（这台机器 SSD 17 s，老 HDD 实测首次扫描近 8 分钟 —— 第三方实测，XDA），必须有进度、可取消、允许后台跑。
- **两种模式都跑 `Panz.Cli.exe` 子进程，不在 UI 进程**。全量要逐文件 `CreateFile`；**抽样也一样** —— 抽到 `node_modules` 这类目录时单个目录就几万文件。复用 Helper 已有的「子进程 + SQLite watermark 增量读」数据面，不新增机制。
- **三个实现前必须处理的坑（详见 Spec §5.2.2，不处理会误报 bug）**：
  1. **`coverage` 的分母是「可比子集」不是「快照总占用」** —— 参考实现读不到的目录（无权限 / 快照后被删）无法参与对比；分母取总量会让 coverage 永远到不了 95%，用户以为我们漏测。必须同时显示 `excluded_bytes`。
  2. **差异可能来自「快照之后文件变了」不是 bug** —— 对每个差异目录比对文件数：不等 → 判 `snapshot_stale` 不计入 `diff_bytes`；相等但 alloc 不等才是真 bug。不分离就会把文件变动误报成我们的 bug。
  3. **对账子进程权限必须与被测快照 `mode` 一致** —— 复核 elevated 快照需要提权，UI 必须在点击前预告（可能弹 UAC），不许静默提权。
- **结果落库**：新增 additive 表 `reconciliation_runs`（`id, snapshot_id, scope, mode, coverage_pct, diff_bytes, dirs_checked, diff_dirs, excluded_dirs, excluded_bytes, stale_dirs, started_at, finished_at`），符合 ADR-002 不变量 2。状态栏的「上次对账 10-27 09:14」读这张表，不读内存。
- **对账与差额归因器共用同一个「差额定量」内核**（两条记录逐目录相减 → 逐项归类 → 算残差），一次实现两处复用。
- **宿主保证的两个恒等式，前端不得自行改数**：① `elevationDelta.total` == UI 上两个数字之差；② `Σ(items.bytes) + residual == total`。前端发现不等时显示宿主给的值 + 打本地日志（不走崩溃上报出口）。

### Docker / WSL2 虚拟磁盘：归类准确率的真实战场，也是我们看不见的地方

评审转来的调研：两篇独立实测都是 Docker 数据夹 70–138 GB，其中一篇用 `docker system df` 交叉印证了工具数字。**用户第一次打开就是在检验 Top 榜第一条是不是 Docker。** 这条对架构有两个直接后果：

1. **归类层已经覆盖，别再发明**：`lib\Dw.Categories.ps1` 已有「虚拟机与镜像」类（`\vhd` `\vhdx` `\.iso` `\wsl` `\vmware` `\virtualbox` `\hyper-v`）和「开发工具」类（`\docker` `\wsl`）。C# 重写是**照搬规则表**，不是重新设计。
2. **但有一个真实的口径盲区必须明说，不能假装没有**：Docker Desktop（WSL2 后端）的占用几乎全在一个文件里 —— `%LOCALAPPDATA%\Docker\wsl\data\ext4.vhdx`（新版在 `wsl\disk\docker_data.vhdx`）。**它是一个文件，不是一个目录树**，所以：
   - 我们在「按应用」榜上能给出 `Docker ≈ 70 GB`（正确，且是我们相对 WinDirStat 类工具的优势 —— 它们会把它塞进用户目录）；
   - 但**下钻到底只有一行「ext4.vhdx 70 GB」，看不到里面是哪些镜像/层**。用户真正想要的「哪个镜像占了多少」我们给不出。
   - **v1.0 不承诺这个**，但**必须明确识别 vhdx 并给出一句说明**（「这是一个虚拟磁盘文件，内部占用无法枚举」），否则用户会认为是我们算错了 —— 这正是「答错比不答更糟」的场景。
   - **一条未实测的疑点，不许当成结论写**：vhdx 通常是 NTFS **稀疏文件**，则「大小」（可能是 256 GB 的预配上限）远大于「占用空间」（实际写入量）。我们报的是占用，是对的，但**与用户看到的「属性 → 大小」会差一个数量级**，这个差必须能解释。→ 列入 S7 实测项：在有 Docker 的机器上量一次 `ext4.vhdx` 的 `Length` vs `AllocationSize` 与稀疏标志。**本机无 WSL 发行版，未实测，不写结论。**

### UI 约束（P0，写进 Spec 供前端执行）

- **图标锁定一套：Lucide（ISC 许可；其中源自 Feather 的子集为 MIT）。** 24x24 网格，`stroke-width: 1.5`，`stroke-linecap/linejoin: round`，`stroke: currentColor`，`fill: none`。渲染尺寸只允许 **16 / 20 / 24** 三档。取 `lucide-static` 的原始 path **离线内联**，全项目不引 CDN、不混用第二套图标库、不使用 emoji 充当功能图标。
- **禁止紫→粉渐变作为主视觉。** 主视觉 = 中性灰阶 + 单一强调色（色值由 designer 在 Spec 中定，架构只锁「单一强调色 + success/warn/danger 语义色，渐变不得用于主视觉；允许 1px 边框与纯色填充」）。
- **颜色禁止硬编码。** 除 `#fff` / `#000` 外一切颜色走 CSS 自定义属性（设计令牌），light/dark 双主题。
- **动效**：缓动只允许 `cubic-bezier(0.4, 0, 0.2, 1)`（标准）与 `cubic-bezier(0.2, 0, 0, 1)`（减速），时长 120–200 ms。禁止 `cubic-bezier(0.68, -0.55, 0.265, 1.55)` 等回弹缓动。
- 现有 `dashboard.html`（3,588 行原生 JS、零 CDN）保留为 UI 参考与口径对账基准，前端可改造或重写。

## Consequences

### 正面

- 彻底去掉 PowerShell 依赖（用户决策 2）。
- 单文件 exe、免安装 .NET 运行时、冷启动 7 ms 级（实测口径）。
- AOT 的「封闭世界」约束会强制逻辑层杜绝反射与动态代码生成，等于给 13,081 行重写加了一道静态质量门；这也让「沉默逻辑错误」更早暴露（编译期 trim 警告即信号）。
- 逻辑层 `Panz.Core` 与 UI 完全解耦，可被 `Panz.Cli` 直接驱动跑 A/B 对账，回归集不依赖 UI。

### 负面 / 代价

- **必须安装 VS 2022「使用 C++ 的桌面开发」工作负载。** 微软文档明确：Native AOT 需要 `link.exe` 与 Visual C++ 静态运行库，「没有支持脱离 Visual Studio 的 Native AOT 的计划」。这是本机一次性环境成本（约 6–8 GB 磁盘）。
- **纯 Win32 窗口要自己写**：窗口类注册、消息循环、DPI 感知、托盘图标、系统菜单、文件对话框，都没有 WPF 现成控件。以 `DirectNAot` 提供的 Win32 定义 + `WebView2Aot` 的 `HelloWebView2` / `ShellBat` 样例为基线，控制在 8 人天内。
- **`WebView2Loader.dll` 处理方式已定**：作为 `EmbeddedResource` 嵌进 exe（190 KB，微软的 bootstrapper，真实逻辑在已安装的运行时里）。S1b 实测产物只有一个 exe，无伴随文件。
  **2026-11-16 修正实现来源**：原先手工拷一份放在 `Panz.App/native/win-x64/` 签入仓库，现在改从 `Microsoft.Web.WebView2` 包取（`$(PkgMicrosoft_Web_WebView2)\runtimes\win-x64\native\WebView2Loader.dll`），做法与 `e_sqlite3.dll` 一致 —— 仓库里不再有二进制，包一升级 MSBuild 立刻报错而不是静默用旧文件。嵌入方式（`EmbeddedResource` + 单文件分发）没变。
- **AOT 下 SQLite 需要显式初始化**：`SQLitePCL.Batteries_V2.Init()` 必须手动调用 —— 实测确认模块初始化器在 AOT 下被裁掉。**S3 已通过并锁定版本**，兜底方案（自包含 + 裁剪 + 单文件 12.3 MB / 132 ms）不再需要启用。
- **代价是引入了一个第三方单人维护的 WebView2 绑定**（`WebView2Aot`，Simon Mourier / MIT）。这是本 ADR 现在最大的单点风险：微软官方包不可用，我们又没有人力自己维护一套 `[GeneratedComInterface]` 绑定。三条缓解：
  1. **所有 WebView2 调用必须收敛到 `Panz.App` 的一个薄封装类**，业务代码不得直接 `using WebView2`。换绑定时只改这一层。
  2. 把 S1b spike 保留为**常驻回归用例**（升级 SDK 或换包版本时重跑，判定标准就是 `DocumentTitle` 读回 `S1B_OK`）。
  3. 该包依赖的 `DirectNAot` 同时提供 Win32 定义，与方案 A 自写窗口的需求重合，不是纯额外依赖。
- **要自己写一个约 40 行的 `SynchronizationContext` + 消息循环**，AOT 下没有现成的（DirectN 的 `Application.HandleMessage` 只有 `TranslateMessage` + `DispatchMessageW`，不提供上下文）。已由 S1b 验证可行，见坑 6 / 坑 8。这件事**不再是技术债**，是 App 外壳 8 人天里已经算进去的一部分。
- 冷启动 7 ms vs 132 ms 对用户无感（扫描本身 17 s–4 min）。选 AOT 的真实理由是免运行时依赖、包体、以及它强制的 AOT 安全代码风格，不是启动速度。

### 不做（out-of-scope）

- 不做 macOS / Linux 版本（WebView2 是 Windows 组件）。
- 不做常驻 Windows 服务模式（用户已拍板点扫描时弹一次 UAC）。
- 不做插件体系、不做动态加载 DLL（与 AOT 封闭世界冲突）。
- 不引入 Chromium 打包（即不采用 Electron / 固定版 WebView2 Runtime）。

## Related ADRs

- ADR-002 存储层：SQLite 为事实源 + 只追加不变量（INSERT-only、additive migration、格式可逆、迁移器只读、灌库过对账）
- ADR-003 权限模型：主程序普通权限 + 提权 helper 的数据面与互斥
- ADR-004 AI 接入：两档并列（档 1 本地手工 / 档 2 BYOK），共用脱敏入口与结果校验器

## 内嵌已知坑（写入 Spec，执行者不得自由发挥）

1. **`FILE_ID_FULL_DIR_INFORMATION` 的 `FileId` 实际位于偏移 72，偏移 68–71 是 8 字节对齐填充。** 与 MS-FSCC 2.4.24 的字段表一致（`FileAttributes` 56 / `FileNameLength` 60 / `EaSize` 64 / `Reserved` 68 / `FileId` 72 / `FileName` 80）。少写这个填充，`FileId` 读到垃圾值，表现为硬链接一条都判不出来（`LinkBytes ≈ 0`）。现有 `lib\Dw.Scan2.ps1` 的常量 `O_FILEID = 72` 是正确的，C# 重写时必须原样保留并加单元测试。
2. **硬链接口径：按路径排序第一个算占用、其余记 link。任何地方不许写 `alloc − link`。**
3. **云占位文件（Offline/Recall 且未 Pinned）记 cloud 且 alloc 记 0；重解析点目录跳过（云同步根除外）。**
4. **AllocationSize 快路径在 WOF / CompactOS 压缩文件上不可信**（目录枚举对主流报 0，真实分配在 `:WofCompressedData` 命名流）。判据不猜卷是否开了 CompactOS，而是自证：`size >= 簇 且 dirAlloc == 0` 时必须开句柄走流口径。
5. **硬链接去重的语义差异与差值方向（PM AC-13 已复核，方向确认）**：`FileId` 出现次数 > 1 即等价「NumberOfLinks > 1 且链接都在扫描范围内」，不受句柄成败影响；而 v1 口径下 `GetIdInfo` 失败的多链接文件**不去重**（重复计量）。因此：
   - **v2 的去重集合是 v1 的超集**
   - **Σ(v2.alloc) <= Σ(v1.alloc)**（不等号方向：v2 更小）
   - **Σ(v2.link) >= Σ(v1.link)**（反方向）
   - 差值 = Σ over「v1 漏去重的那些硬链接组」的 `(该组路径条数 − 1) × 该组 alloc`。注意是**重复路径的 alloc**，不是该组全部 alloc。
   - 对账逻辑：逐目录 diff，**任何无法归入上述集合的差值判为回归**。
   - 这是修 bug 不是回归，PM 已就同一方向独立推导并一致。
6. **窗口必须和消息循环在同一条线程创建。** Windows 的消息队列按线程划分，窗口消息只投递到「创建它的线程」的队列。在 A 线程建窗口、B 线程跑 `GetMessage`，则 `PostMessage` 到那个 hwnd 的消息永远进不了 B 的循环 —— 而 WebView2 的 controller 创建正靠这条链路。S1b 曾因此卡了两轮，误判为「消息泵坏了」。
7. **UI 线程上不许 `.GetAwaiter().GetResult()` 等异步操作。** WebView2 创建 controller 期间要向宿主窗口发消息**并等回应**，而唯一能泵消息的就是这个线程 —— 阻塞它必然死锁。实测表现：日志停在 `env ok` 之后不再前进。
8. **必须装 `SynchronizationContext`，否则 `await` 续体落到线程池，碰 WebView2 就炸。** 实测：无上下文时续体跑到 `tid=3`，紧接着调 `ExecuteScriptAsync` 抛 `COMException 0x802A000C`。WebView2 的 COM 对象 STA 亲和，普通方法必须在创建 controller 的线程上调。**例外**：`CreateXxxAsync` 内部同步完成，紧跟其后的代码仍在原线程 —— 所以只 await 两个 Create 的示例代码看不出问题。
   - 最小实现：`Post` 里入队 + `PostMessage(hwnd, WM_APP+n)`，窗口过程里 `Drain`。前提是坑 6 已满足。
   - **不要退化成「事件回调里干活、不 await」** —— 那是权宜之计，正式代码里进度、取消、并发操作都会写不出来。
9. **`Marshal.GetFunctionPointerForDelegate` 拿到的窗口过程，委托必须用 `static readonly` 字段钉住。** 委托本身没人引用就会被 GC 回收，`lpfnWndProc` 变成悬空指针。这类崩溃不报错、位置随机。
10. **AOT 下 `SQLitePCL.Batteries_V2.Init()` 一个字都不能省**，模块初始化器会被裁掉，错误信息是 `You need to call SQLitePCL.raw.SetProvider()`，出现在第一次执行 SQL 时而不是启动时。
11. **`IncludeNativeLibrariesForSelfExtract=true` 不会嵌入 NuGet 包的 native asset**（只管 `NativeLibrary` 项）。`e_sqlite3.dll` 因此仍是独立文件；要真单文件，走 `EmbeddedResource` + 启动时释放到临时目录 + `NativeLibrary.Load` 预加载。

## 端到端验证步骤（本 ADR 通过的定义）

> **第 1 条的形态已被 S1b spike 预验证（2026-10-28）**：裸 HWND 宿主 + WebView2 渲染成功、产物单文件 3.20 MB、`DocumentTitle` 能读回。剩下要验的是「三个视图 + 前端资源 + JS 桥 + 托盘 + DPI」这些业务内容，**技术可行性不再是风险项**。第 2 条的首帧数据同理 —— S1b 只有单页，不能代表三视图。

1. `dotnet publish src/Panz.App -r win-x64 -c Release` 成功，产出单个 exe（AOT 完成，无 trim 错误）。
2. 在一台未安装 .NET SDK 的 Windows 上双击该 exe，窗口出现且三个视图可切换，无运行时缺失提示；**首帧 <= 1.5 s（NFR-1）**。
3. 点「扫描 C 盘」→ UAC 弹窗**恰好出现一次** → 扫描完成 → 结果与现有 `snapshots.ndjson` 基线逐目录对账，六字段（占用 / 硬链接 / 自身占用 / 文件 / 云占位 / 变化）差异为 0 或落在 ADR-001 坑 5 声明的预期差内。
4. 在 UAC 弹窗点「否」，程序降级为当前权限扫描并在面板标注 access_denied 目录**且可展开查看清单**，不崩溃、不卡死（NFR-5）。
5. 扫描全程 UI 主线程阻塞 <= 16 ms（NFR-2，用 UI 线程响应采样验证）；扫描进程处于低优先级 IO（NFR-3）。
6. 关闭主程序后重新打开，历史快照趋势图可在 500 ms 内渲染完成。
7. 同一卷先提权扫一次、再降级扫一次 → 第二次 `delta` 为 `NULL`，UI 明确提示「本次变化量不可比」（NFR-6）。
8. 对两个卷同时发起扫描 → 串行执行，不并发（NFR-4）。
9. 只追加不变量验证：见 ADR-002 端到端验证 1–5、9（本 ADR 通过的前置）。

## 数据来源

| 编号 | 数据 | 来源类型 | 出处 |
|---|---|---|---|
| S-1 | 自包含 76.6 MB / 单文件 70.1 MB / 单文件+裁剪 12.3 MB / +压缩 10.2 MB / AOT 1.1 MB / AOT+Size 748 KB；启动 40 / 132 / 7 ms | 第三方实测（Windows 11，.NET SDK 10.0.400，2026-10-23） | github.com/sdcb/min-dotnet-poc；dev.to/nazecode 同口径复现 |
| S-2 | Tauri 2 安装器 3–10 MB、idle 20–100 MB、Win11 冷启动 220 ms；Windows 渲染引擎 = WebView2 | 第三方基准 / Tauri 平台矩阵 | newstack.dev/compare/tauri-vs-electron；masturbyte.com/tauri-2-desktop.html |
| S-3 | WPF 与 WinForms 的 trimming 支持已在 .NET SDK 侧关闭 | 官方（Known trimming incompatibilities），经第三方 2026-07 复核 | comcomponent.com 引用微软文档 |
| S-4 | Native AOT 需 VS 2022 + link.exe，「无脱离 VS 的计划」 | 官方 | learn.microsoft.com ASP.NET Core Native AOT 教程 |
| S-5 | WebView2 使用 Microsoft Edge/Chromium 绘制；非框架宿主用 `CoreWebView2Controller` + 父 HWND | 官方 | learn.microsoft.com/microsoft-edge/webview2 |
| S-6 | `Microsoft.Web.WebView2` 稳定版 1.0.4314.35（2026-10-23）；#4800 于 2024-09 关闭 | 官方 | nuget.org/packages/microsoft.web.webview2；github.com/MicrosoftEdge/WebView2Feedback/issues/4800 |
| S-7 | `WebView2Aot` 1.7.0（net10.0），零 WPF/WinForms/WinRT 依赖，依赖 `DirectNAot` 1.7.1 + `.Extensions` 1.7.1；**License = MIT**（包内 LICENSE 实读，2026-10-28 更正；此前记为「字段缺失」是只看了 NuGet 页面） | 第三方 + 包内容实测 | nuget.org/packages/WebView2Aot/；`webview2aot.1.7.0.nupkg` 内 `LICENSE` |
| S-8 | `FILE_ID_FULL_DIR_INFORMATION` 字段布局（`FileId` 偏移 72） | 官方 | MS-FSCC 2.4.24；与 `lib\Dw.Scan2.ps1` 常量一致 |
| S-9 | .NET 10 为 LTS，支持至 2028-11-10；.NET 8/9 至 2026-11-10 | 官方 | learn.microsoft.com/dotnet/core/whats-new/dotnet-10/overview |
| S-10 | NativeAOT Hello World 启动工作集约 10 MB | 第三方基准（2026-05） | mochi-lang.dev MEP-48 research note 07 |
| S-11 | SQLitePCLRaw provider 在 AOT 下可能被裁剪器移除，需显式 `Batteries_V2.Init()` + `TrimmerRootAssembly` | 第三方（社区实践） | dotnet/efcore#29725；第三方迁移笔记 |
| S-15 | MFT 直读 2357 ms vs 现役 v2-handle 19504 ms（8.3×）；cloud 差 0 B、alloc 差 −943 MB（−1.1%，全部来自占位文件）；探针自身缺口：`$ATTRIBUTE_LIST` 11816 条未跟随（漏 7696 条路径）、无名记录 433、路径孤儿 93882（8 个洞）；硬链接正确判据是**父记录号去重**而非命名空间过滤 | 项目实测（2026-10-22 提权） | `benchmark\mft_phase0_verdict_2026-10-22.md`；`lib\Dw.Mft.ps1` |
| S-16 | WizTree 实测 256GB NVMe 5 秒；「Fast NTFS scanning」为 SizeTrend 官方比价表第一行 | 第三方 / 厂商 | makeuseof.com；dimastr.com/sizetrend |
| S-17 | `tools\cmp_outputs.js` 比对对象是派生产物（`dashboard-data.js` / `snapshots/*.js`），**不是** `snapshots.ndjson` 的目录记录行 | 项目实测 | `tools\cmp_outputs.js` 源码 |
| S-18 | 项目既有铁律：不得并行扫多卷（SSD 与 HDD 互抢 IO）；同卷不得混跑管理员/普通权限（`deniedCount` 跨引擎对比失真过一次） | 项目既有 | 评审回传 |
| S-12 | 本机（2026-10-28 复测）：.NET SDK **10.0.403**、MSVC **14.44.35207**（VS 2022 BuildTools）、Windows SDK **10.0.26100.0**、Node v22.22.2、PS 5.1.26100、Win11 10.0.26300、WebView2 Runtime **156.0.4314.50**；rustc / go 仍无；原有 .NET 8 运行时未被移除 | 实测 | `dotnet --list-sdks`、VC Tools 目录、`WebView2Utilities.GetAvailableCoreWebView2BrowserVersionString()` |
| S-13 | Lucide ISC 许可（Feather 派生子集 MIT）、24x24 网格 | 官方 | lucide.dev/license；github.com/lucide-icons/lucide |
| S-14 | `netcorehost` crate 0.22.0（MIT，2026-07 更新），可在 Rust 进程内托管 CLR | 第三方 | crates.io/crates/netcorehost |
| S-19 | WizTree 官网原话两条：「WizTree 报告的总分配空间实际上与 Windows 报告一致」「Unlike similar applications, WizTree correctly handles hard linked files (doesn't count them more than once)」 | 厂商官网（对手自述，非独立验证） | wiztree 官网；经设计侧 2026-10-28 联网调研转述 |
| S-20 | 老 HDD 首次扫描实测**近 8 分钟** | 第三方实测 | XDA（经评审 2026-10-28 转述）；对照本 ADR 原估 2.5–4 分钟偏乐观 |
| S-21 | 本机拒访分支 7 条（`System Volume Information` / `System32\config` / WDATP `Classification` / `Windows Master Store` / `ProgramData\Microsoft\Windows` / `ServiceProfiles\LocalService\AppData\Local` / `System32\LogFiles\WMI`），`deniedCount` = 23；卷影副本 6.851 GB / 5 个还原点 | 项目实测 | `data\vol_C\summaries\2026-10-25_1736.digest.json` 的 `deniedBranches` 与 notes；`benchmark\mft_phase0_verdict_2026-10-22.md` |
| S-22 | 逆先序累加循环（第 569–584 行）已遍历每一条父子边；`DirRec` 已有 `OwnFiles`（直接文件数）与 `Files`（子树文件数）两个分立的计数字段 | 项目实测（读源码） | `lib\Dw.Scan2.ps1` 第 47–58、557–584 行 |
| S-23 | 两篇独立实测：Docker 数据夹 70–138 GB，其一用 `docker system df` 交叉印证 | 第三方实测 | 经评审 2026-10-28 转述；**本机未装 Docker / 无 WSL 发行版，未实测复核** |
| S-24 | 分类规则表已含 `\docker` `\wsl` `\vhdx` `\vhd` `\.iso` `\hyper-v` 等键，「虚拟机与镜像」为独立大类 | 项目实测（读源码） | `lib\Dw.Categories.ps1` 第 21、39、63、89–90 行 |
| S-25 | NativeAOT Hello World 产物 **932,864 B**，单文件零依赖，运行正常 | 项目实测（SDK 10.0.403） | `Panz/spike/S1a-HelloAot` |
| S-26 | 官方 `Microsoft.Web.WebView2` 1.0.4314.35 在 AOT 下抛 `NotSupportedException: COM Interop requires ComWrapper instance registered for marshalling`，堆栈落 `ComWrappers.ComInterfaceForObject(Object, Guid)` ← `CoreWebView2Environment.CreateCoreWebView2EnvironmentWithOptions`；`BuiltInComInteropSupport` + `EnableGeneratedComInterfaceComImportInterop` 双开关写入 runtimeconfig 后仍失败 | 项目实测 | `docs/impl/SPIKE-RESULTS-2026-10-28.md` §3.1 |
| S-27 | `WebView2Aot` 1.7.0 + 裸 HWND：Environment / Controller / WebView 全部创建成功，`NavigationCompleted success=True`，`ExecuteScriptAsync("document.title")` 往返读回 `S1B_OK`，产物 **3,355,648 B 单文件**（loader 已嵌入） | 项目实测 | `Panz/spike/S1b-WebView2` |
| S-28 | SQLite AOT：`Microsoft.Data.Sqlite` 10.0.14 + `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5，sqlite **3.53.4**；2000 行插入 **10 ms**；聚合 `alloc=2046976000` / `files=1999000` 与手算一致；产物 2,577,408 B + `e_sqlite3.dll` 1,972,224 B。`BuildTools` 环境下**不需要** `TrimmerRootAssembly` | 项目实测 | `Panz/spike/S3-SqliteAot` |
| S-29 | 实测环境的进程环境块残缺：`ProgramData` / `ProgramFiles` / `SystemRoot` / `LOCALAPPDATA` / **`OS`** 均为空（从 `cmd.exe` 启动同样为空），且继承一个 CONNECT 返回 502 的 HTTP 代理。后果：NuGet `path1` null、MSBuild `$(OS) != Windows_NT` 报 `Cross-OS native compilation is not supported`、`NU1301`。`vcvars64.bat` 依赖的 `reg.exe` 被安全策略拉黑 | 项目实测 | `Panz/tools/envfix.bat`、`Panz/README.md` |
| S-30 | **窗口必须和消息循环同线程**（消息队列按线程划分）；窗口在 A 线程建、B 线程 `GetMessage` 时，发往该 hwnd 的 `PostMessage` 永远进不了 B 的循环 —— 曾误判为「`WM_USER+n` 区间不可靠」。另：无 `SynchronizationContext` 时 `await` 续体落线程池，调 `ExecuteScriptAsync` 抛 `COMException 0x802A000C`；装上上下文后全部回到 `tid=2` 且 JS 桥往返正常 | 项目实测 | `Panz/spike/S1b-WebView2`；`docs/impl/SPIKE-RESULTS-2026-10-28.md` §5 |

未查到（明确标注）：
- .NET 10 AOT + WebView2 的**冷启动实测值** —— 体积已由 S-27 补齐（3.20 MB），但冷启动只有 spike 的体感、无仪器化数据。首帧 <= 1.5 s（NFR-1）要等三视图版本才能验
- Tauri v2 与 .NET AOT 在**同一台 Windows 机器、同一应用**下的对照基准 — 未查到，且本 ADR 判断其差异不可测量，因此不做
- `WebView2Aot` 的**长期维护承诺**（License 已确认 MIT，但作者是单人）— 无从查证，只能靠「收敛到薄封装 + 常驻回归用例」对冲

## 后续变更

- 2026-12-16：`Panz.Cli` 从公开仓库迁入私有仓库 `Panz.Pro`（程序集 `Panz.Cli`，产物 `panzcli.exe`），
  公开仓库不再包含 CLI。本文关于进程划分与逻辑层解耦的其余决策不变；「逻辑层可被 CLI 直接驱动」
  仍然成立（CLI 用相对路径引用 `Panz.Core`）。
- 2026-12-25：`Panz.Cli` 迁回本仓库（`src/Panz.Cli/`，程序集 `Panz.Cli`，产物 `panzcli.exe`），随桌面客户端
  安装包装进应用安装目录一起分发、更新、卸载，不再单独发布；版本跟随客户端。上文 2026-12-16 那条按此恢复。
