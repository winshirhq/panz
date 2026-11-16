# ADR-003: 权限模型与主程序 / helper 之间的数据回传通道

## Status

Accepted（2026-10-27）。依赖 ADR-001 的 S2 spike 通过。

## Background

现状痛点是「每次扫盘都弹 UAC」。用户已拍板：主程序普通权限 + 提权 helper 子进程，点扫描时只弹一次。

难点不在提权本身（这是标准模式），而在**跨越完整性级别（Medium IL 主程序 ↔ High IL helper）把进度和结果传回来**。社区证据在这个点上并不一致：有报告称只需在 DACL 加一条 ACE 即可连通，也有报告称必须同时降低管道对象的强制完整性标签（MIC）。**这是本项目最容易在集成后期才暴露、且表现为"静默连不上"的坑，必须在 spike 阶段实测。**

## Decision

### 1. 进程与 manifest

| 进程 | manifest `requestedExecutionLevel` | 职责 |
|---|---|---|
| `Panz.exe` | `level="asInvoker" uiAccess="false"` | 窗口、WebView2、SQLite 只读、LLM 调用、用户交互 |
| `Panz.Helper.exe` | `level="requireAdministrator" uiAccess="false"` | 扫描、口径推导、SQLite 唯一写者 |

启动：`ShellExecuteEx` + `lpVerb = "runas"`（.NET 侧必须 `UseShellExecute = true` + `Verb = "runas"`；`UseShellExecute = false` 走 `CreateProcess`，`CreateProcess` 不会触发 AIS 提权，只会返回 `ERROR_ELEVATION_REQUIRED(740)`）。helper 的 manifest 同时标 `requireAdministrator`，保证双击也提权。

一次扫描只弹一次 UAC。触发扫描的按钮**必须带 shield 图标**（Lucide 无 shield-UAC 语义图标时用 `shield` 并靠 tooltip 说明），这是 Windows UX 约定，不是可选项。

### 2. 数据面：走 SQLite 单写者 + watermark 增量读，不走 IPC（主推）

数据面由 ADR-002 定义，此处只说明它对权限模型的意义：**helper 是 SQLite 的唯一写者（纯 INSERT），主程序只读，用 `row_id` watermark 增量读。**

```
主程序 ──ShellExecuteEx(runas)──► helper
   │                                  │
   │  取消：写 cancel.flag             │ INSERT dir_metrics / dir_attribution（只追加，永不 UPDATE）
   │                                  │ 推进 snapshots.status：running → done/cancelled/failed
   └──── row_id watermark 增量读（200 ms）◄──┘
```

- 进度：helper 每处理完若干目录就提交一批 INSERT；主程序每 200 ms 拉 `WHERE snapshot_id = ? AND row_id > ?` 的新增行，得到递增计数（文件数 / 字节数）、当前目录（人类可读，不堆全路径）、已耗时。首帧延迟对 17 s–4 min 的扫描完全无感。
- 只读 + 单写者 + WAL：读者不阻塞写者，天然无写冲突。
- **进度语义需 PM 确认**：枚举进度与「规则打标进度」是两个不同进度（打标挂在采集流上，见 ADR-001 §流式约束）。建议进度条走枚举进度（更平滑），Top 榜单独标「基于已打标 X%」。
- 取消：主程序写 `cancel.flag`，helper 每批次检查，存在则记 `status='cancelled'` 并退出。
- 崩溃恢复：helper 死掉时该份快照在 `snapshots` 表里仍是 `status='running'`；按 ADR-002 不变量 1，`running` 的快照不进趋势图、不参与 `delta`；已 INSERT 的历史行完好，不做任何回滚清理。

**为什么主推这个而不是命名管道**：完全绕开跨完整性级别的对象 ACL / MIC 问题；只追加文件的并发语义最简单（一个写者、一个读者）；崩溃语义天然。

### 2.1 文件完整性标签规则（零成本规避一类静默失败）

数据文件（`panz.db`、`panz.db-wal`、`panz.db-shm`、`cancel.flag`）**一律由中 IL 的主程序创建**，提权 helper 只打开已存在的文件写入，**绝不新建**。WAL 副文件由写者（helper）创建，是这条规则下唯一无法完全规避的例外 —— **S2 spike 必须实测中 IL 主程序能否读到未 checkpoint 的 WAL 数据**；不通则退回 `PRAGMA journal_mode = TRUNCATE`（读者不依赖 journal 文件），单写者 + 单读者场景下仍可工作。

理由：提权进程新建内核对象时强制完整性标签的默认行为，社区资料说法不一致。让中 IL 进程创建文件，在「默认标签 = 创建者 IL」与「默认标签 = Medium」两种假设下结果都安全。已列入 S2 spike 实测项。

### 2.2 扫描互斥与 IO 优先级

- 同一卷用全局命名 mutex `Panz.Scan.<卷根脱敏>` 串行化，禁止并发；跨卷**也不并行**（PM 要求：SSD/HDD 互抢 IO）。
- 计划任务触发的采集走 `PROCESS_MODE_BACKGROUND_BEGIN` + `FileIoPriorityHint`（低优先级 IO），**不需要管理员权限**（这是 `SetPriorityClass` / `SetFileInformationByHandle` 的常规路径）。

### 3. 控制面与实时进度的可选增强：命名管道（降级项）

仅在 200 ms 轮询被实测证明不够时才启用，且必须设计成可失败降级：

- **方向定为 helper（High IL）建管道服务器，主程序（Medium IL）作客户端。**
- helper 侧建管道时一次性写好安全描述符，SDDL 同时含 DACL 与完整性标签：
  ```
  D:(A;;GA;;;<当前用户 SID>)S:(ML;;NW;;;ME)
  ```
  （`ME` = Medium 强制标签，`NW` = NO_WRITE_UP；`<当前用户 SID>` 用 `WindowsIdentity.GetCurrent().User.Value` 填入。）
  .NET 的 `NamedPipeServerStream` 不接受裸 `SECURITY_ATTRIBUTES`，且 `PipeSecurity` 只能改 DACL 不能改 SACL 标签，因此这条路径需要 P/Invoke（`ConvertStringSecurityDescriptorToSecurityDescriptor` + `CreateNamedPipe`，或建管道后对首句柄 `SetSecurityInfo` 带 `LABEL_SECURITY_INFORMATION`，需 `WRITE_OWNER` 权限）。
- 备选（若标签方案实测不通）：`127.0.0.1` 回环 TCP，端口由系统分配后经命令行传给 helper，连接后先做随机 token 握手再传数据。

### 3.1 定时采集的权限级别：**默认方案 (b) —— 计划任务普通权限，提权扫描作为单独序列**

> **修订记录**：本节一度写为方案 (a)（计划任务配「以最高权限运行」）。**评审于 2026-10-27 改判为 (b)，(a) 作废。** (a) 保留为设置里的**用户可选项**。

**方案 (b)（默认，写死）**：计划任务以**当前用户权限**创建，定时采集产出的快照 `mode='degraded'`；用户手动点「扫描」时提权，产出 `mode='elevated'`。**两条序列并存，各自内部可比。**

改判为 (b) 的三条理由（评审采纳 PM 的论证，按权重）：

1. **(a) 有一个未被验证的高概率副作用：每天一次 UAC 弹窗。** 是否弹窗取决于任务配置为「仅在登录时运行」还是「不管用户是否登录都要运行」，后者还要**存用户凭据**。**因为不确定，所以不能当默认**——而这个失败模式恰好是本赛道抱怨最多的点（WizTree 被吐槽最多的就是「每次运行都要同意 UAC」）。对外发布后每天自动弹一次，卸载率会很难看。
2. **(a) 触犯主画像（开发者）的安全直觉**——静默安装一个每日 SYSTEM 级计划任务，是产品自我形象问题。
3. **(b) 的技术代价从「增量」角度看近似为零。** 趋势要回答的是「什么在涨」，而涨得快的东西（Docker 镜像层、node_modules、模型权重、下载、导出素材）几乎全在用户自己的 profile 里，**普通权限完全可见**；看不见的是慢变量（卷影副本 6.851 GB、23 个受保护系统目录），在数天至数周的 delta 里近似抵消。
   - 一句话：**用 degraded 序列算「增量」，系统性偏差很小；用 degraded 序列报「绝对值」，偏差是 6.851 GB + 23 个目录**——而后者已被 AC-2 / NFR-5 要求强制披露。

**必须实现的三条配套（消掉 (b) 的体验代价）：**

- **提权差额解释（P0 正式功能，不是提示文案）**：用户做了一次提权扫描后，必须明确给出「本次提权比日常系列多看到 X GB（其中还原点 Y GB、无权限目录 N 项）」。**禁止出现两个未解释的相差数字。**
- **两条序列并存，各自内部可比**：`degraded` 序列构成日常趋势线；`elevated` 快照之间仍可互比，供一次性深度取证。**跨 mode 的 `delta` 一律置 `NULL` 这条规则完全保留，不做妥协**（见 ADR-002 不变量 6）。
- **(a) 降级为用户可选项**：设置里允许手动开启「日常采集也提权」，**开启时必须当场说明代价**（可能每日弹窗 / 需存凭据），由用户自己承担。产品原则：**默认必须零副作用，副作用明确之后才由用户选择。**

**用户级安装 / 非管理员组成员环境（在 (b) 下这是常态之一，不再是异常分支）**：
- 该环境下定时采集本来就是 `degraded`，与 (b) 的默认一致，**不需要任何特殊处理**。
- 安装不因无法提权而中断；仅在用户选择开启「日常采集也提权」（可选功能）时，才提示该功能在此环境不可用。

**未验证假设与 remediation**（PM AC-18）：「不可见部分是慢变量」目前只有推理没有数据。连续采集 >= 14 天后，比较「degraded 序列的 delta」与「相邻两次 elevated 快照的 delta」，两者差值占同期净增量 **<= 10%** 视为成立，超出则回退讨论 (a)。
**架构侧承诺：无论 AC-18 结论如何，只改默认值，不改结构。** 存储层按 `mode` 分序列设计、进程模型按双序列设计，二者都与默认值无关。

### 4. UAC 被拒的降级路径（必须实现）

用户在 UAC 弹窗点「否」时：`ShellExecuteEx` 返回失败（`GetLastError() == ERROR_CANCELLED`，1223）。此时**不报错退出**，改为以当前权限直接跑同一套扫描逻辑（`mode='degraded'`），把无权访问的目录记 `access_denied` 并在面板上明确标注「本次未提权，N 个目录无权限，结果不完整」。这直接消灭「弹窗 + 什么都没发生」的最差体验。

**对外发布后的三点加强（必须实现）：**

1. **N 必须动态算，不许用固定文案**（PM AC-10）。降级快照的 `denied` 目录清单**必须可在 UI 展开逐条查看**，不是只给一个数字。
2. **`N > 0` 时禁止出现「完整」「全部」类措辞**（PM AC-2 修订）。同理，未提权时不得设置「与资源管理器误差 <= 1%」的一致性断言。
3. **UAC 被策略禁止的环境**（不只是用户点否）：某些公司机器上提权根本不可用，表现为 `ShellExecuteEx` 失败但错误码不是 1223。**所有提权失败一律走同一条降级路径**，不区分错误码，不做「提权失败 → 报错退出」的分支。同一会话内不得二次弹 UAC。

### 5. 不做常驻服务模式

Windows 服务（LocalSystem 常驻、安装时弹一次 UAC、之后永不弹）是技术上更好的 UAC 体验，但用户已拍板「点扫描时弹一次」，且服务模型引入安装/卸载/升级复杂度。记录为未来可选项，本次不做。

## Consequences

### 正面

- 一次扫描最多一次 UAC，直接解决项目第一痛点。
- 数据面绕开了跨 IL IPC 这一整类权限问题。
- helper 无窗口、无 UI 依赖，可被 `Panz.Cli` 以同样口径直接驱动做对账。
- 取消与崩溃恢复语义清晰。

### 负面 / 代价

- 200 ms 轮询引入轻微延迟与少量空转查询（每 200 ms 一次单行读，可忽略）。
- 若日后需要「逐目录实时流式高亮」，轮询不够，届时要启用命名管道增强项。
- `cancel.flag` 是文件，理论上存在清理残留问题；约定：helper 启动时删除、退出时删除，主程序启动时清理超过 24 h 的残留。
- 命名管道增强项若要启用，需写 P/Invoke 安全描述符代码（约 80–120 行），且必须在 S2 中双向实测。

### 不做

- 不做 COM 提升（elevated out-of-process COM server）—— .NET 里没有 C++/CLI 很难写。
- 不做令牌窃取 / UAC 绕过（合规红线，且不可靠）。
- 不做常驻服务（见上）。

## 端到端验证步骤（S2 spike 的验收定义）

1. 主程序（asInvoker）点扫描 → UAC 弹窗**恰好一次**；同意后 helper 启动，主程序 200 ms 内看到 `status='running'`。
2. 扫描过程中点取消 → 1 s 内 helper 退出，库里 `status='cancelled'`，主程序 UI 回到可操作态。
3. UAC 点「否」→ 无崩溃、无卡死，降级扫描完成，面板标注不完整目录数。
4. 扫描完成 → 主程序读到完整结果，六字段对账通过（与 ADR-001 端到端验证第 3 条同一份对账）。
5. 在标准用户（非管理员组成员）账号下重复 1–3，行为一致（若该账号无法提权，走降级路径）。
6. 强杀 helper 进程 → 主程序在 5 s 内判定失败并给出可重试提示。
7. **文件 IL 实测**：主程序（中 IL）创建 `panz.db` → 提权 helper 写入 → 主程序**在未 checkpoint 的情况下仍能读到最新提交的数据**（即能读 `-wal`）。这一条不通，整条数据面崩，必须在 spike 阶段验证；不通则按 §2.1 退回 TRUNCATE 日志模式。
8. 两个进程同时对 C 盘发起扫描 → 第二个被 mutex 拦住，不并发。
9. **提权差额解释（P0 功能）**：先跑一次 degraded 扫描，再跑一次 elevated 扫描 → UI 必须给出「本次提权多看到 X GB（还原点 Y GB、无权限目录 N 项）」，X / Y / N 均为动态计算值，且两个序列的绝对值不得无解释地并排显示。
10. **计划任务 UAC 行为实测（S5）**：分别以「仅在登录时运行」与「不管用户是否登录都要运行」两种配置创建 `highest privileges` 任务，观察 ① 是否弹 UAC ② 是否要求存凭据 ③ 连续多日是否重复弹。**结论直接影响方案 (a) 是否翻案为默认。**

## 数据来源

| 数据 | 来源类型 | 出处 |
|---|---|---|
| 只能用 `ShellExecute`/`ShellExecuteEx` + `runas` 触发提权；`CreateProcess` 不支持，返回 `ERROR_ELEVATION_REQUIRED(740)` | 官方 | learn.microsoft.com Winsdk 博客《Dealing with Administrator and standard user's context》 |
| `UseShellExecute=false` 走 `CreateProcess` 导致 runas 被忽略 | 第三方（Stack Overflow，高票） | stackoverflow.com/questions/19382744 |
| 提权 server ↔ 非提权 client 的命名管道：有报告仅改 DACL（`PipeSecurity` 授予 AuthenticatedUser/当前用户 ReadWrite）即可连通 | 第三方 | stackoverflow.com/questions/51546328 |
| 高 IL server 要让低/中 IL client 连上，需同时降低管道强制完整性标签（SACL ML ACE），且改 SACL 需 `WRITE_OWNER` | 第三方 | stackoverflow.com/questions/10719487（Qt 案例）；stackoverflow.com/questions/3282365 |
| 低完整性标签 SDDL 写法 `S:(ML;;NW;;;LW)` 与 DACL `D:(A;;0x12019b;;;WD)` 组合 | 第三方 | stackoverflow.com/questions/3282365 |

未查到：Windows 11 10.0.26300 上 Medium↔High IL 命名管道的**确定性行为**（社区结论不一致）。这正是本 ADR 把命名管道降级为可选项、把 SQLite/文件作为主推数据面的原因。
