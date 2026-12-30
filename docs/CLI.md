# CLI（`panzcli`）开发纪律

> 适用范围：`src/Panz.Cli/`（程序集 `Panz.Cli`，产物 `panzcli.exe`）与 `tests/Panz.Cli.Tests/`。
> `panzcli.exe` 随桌面客户端安装在应用安装目录（与 `Panz.exe`、`Panz.Helper.exe` 同目录），
> 随客户端一起更新、一起卸载；不写 PATH、不提权，没有独立的版本号 —— 版本跟随客户端发布版本
> （`Directory.Build.props` 的 `PanzClientVersion`，发布时由 `-p:Version=` 同时传给 CLI 与 App）。
> 它是「高级」页能力的命令行实现：`activate` / `deactivate` / `refresh` / `status` / `rules`，以及
> `why` / `view` / `reclassify` / `migrate` / `overview` / `snapshots` / `growth` / `pending`（含 `pending apply`）。

## 1. 范围与边界

- `src/Panz.Cli/`：`Program.cs`、`WhyCommand.cs`、`Properties/PlatformSupport.cs`、`Commands/*`、`License/*`、`Util/*`。
- 外部依赖只有 `src/Panz.Core/Panz.Core.csproj`（同仓库项目引用，纯逻辑层）。
  `Panz.Core` 的修改走它自己的提交，这里不绕过它另写一套数据访问或路径拼接。
- 命令 / 参数 / 输出 JSON 字段 / 退出码 / 错误码 / 许可 gate / 到期口径 / 试用档限幅是接口契约：
  「高级」页、给 AI 的 `SKILL.md` 与单测都按它对齐，改动必须同批更新这些地方。
- `e_sqlite3.dll` 不内嵌进 exe：`Panz.App` / `Panz.Helper` / `Panz.Cli` 三宿主共用安装目录旁挂的一份
  （`SqliteNative` 优先加载 exe 同目录的 `e_sqlite3.dll`，找不到再回退 `<数据根>\native\e_sqlite3.dll`）。
- 不单独申请代码签名证书：`panzcli.exe` 随客户端发布目录一起用同一张证书签名（发布脚本统一签）。

## 2. 构建与单测

| 目的 | 命令 |
|---|---|
| 编译 | `dotnet build src\Panz.Cli\Panz.Cli.csproj -c Release` |
| 单元测试（全部） | `dotnet run -c Release --project tests\Panz.Cli.Tests\Panz.Cli.Tests.csproj` |

- 单测是自带的极简 runner（不引第三方测试框架，AOT / 离线可跑）：全过退出码 `0`，有失败退出码 `1`，
  末尾打印 `tests: pass=N fail=M` 和每个 `FAIL ...`。**不许把 FAIL 当通过**，也不许删掉出问题的用例换绿。
- 单测不依赖外部服务、不内置密钥：激活码用与服务端 `license_test.go` 同一组固定向量；许可串用
  `server/docs/API.md` §9「测试向量」的测试公钥与许可串原文（测试专用，不是生产公钥），
  其余分支的许可串由进程内现生成的 P-256 测试密钥签（不进仓库、不进生产公钥表）。
- 手工验证命令一律用**临时数据目录**，且必须传绝对路径：

  ```bash
  T="$(mktemp -d "$TEMP/panz-cli-XXXXXX")"
  ./bin/Release/net10.0/win-x64/panzcli.exe status --json --data-dir "$T"
  ```

  - 不许用 `/tmp`：在 Git Bash 里它是 `%TEMP%`，传给 exe 就变成当前盘根下的 `tmp\`。
  - 不许在盘根造 `tmp-xxx` 夹具目录；一律 `%TEMP%\panz-xxx`，用完删。
  - 不许拿正式数据根（`%LOCALAPPDATA%\Winshir\Panz`）试联网激活 / 改规则，测试完要能一笔勾销。
- 不许为了「让测试跑快」把 `--data-dir` 去掉，或把真实密钥写进任何文件。

### 必须覆盖的分支（改到就补）

- 激活码：`Normalize` / `Format` / `Parse` 与服务端 `internal/license` 用同一组测试向量（展示形态 / 小写 /
  去横杠 / 空白都认；少位 / 多位 / 错前缀 / 易混字母 I L O U / 杂字符 / 全角都拒）；
  到期边界统一 `today > 到期日`（北京时间；到期日当天仍有效，次日 0 点起过期；激活、规则更新、查询档位同一口径）。
- 激活：格式非法 / 服务端拒绝（已被使用 / 无效 / 过期 / 缺设备）/ 网络失败 / 超时 / **200 的许可串验签不过**
  （缺 `license`、旧版明文响应、许可串形态非法、payload 改 1 字节、签名改 1 字节、换一把公钥、未知 kid、
  `deviceId` 不匹配、`code` 与请求的码不符、`expiresOn` 不合法）—— 都报错（验签类报本地 `BAD_RESPONSE`，
  沿用现有失败呈现）且**不改本地许可**；成功后把许可串原文写进 `LICENSE` v:2 的 `license` 字段
  （`code/expiresAt/activatedAt` 取自验签通过的 payload）；`deactivate` 成功后把 `license` 清成 `null`、失败不动本地。
- 许可串（`LicenseVerifier`，API.md §9「许可串格式」）：`PZL1.<payload_b64url>.<sig_b64url>`，两段 base64url 无填充；
  ECDSA P-256 + SHA-256，签名 P1363 64 字节；验签对象是解码后的 payload **原始字节**（不重新序列化）；
  公钥按 payload 的 `kid` 从内嵌的 `kid → SPKI PEM` 表里取（生产初始只有 `k1` 一把），表里没有的 kid 一律拒。
  校验顺序：解析 → 按 kid 取公钥验签 → payload 字段齐全且 `expiresOn` 是合法 `YYYY-MM-DD` →
  `deviceId` 等于本机 `DeviceIdentity.Current().DeviceId`（读不到即不通过）→ `code` 规范化后等于本次请求的码。
  单测用 API.md §9 的**测试向量**（固定测试公钥表：验签通过写入 + 必拒：payload 改 1 字节、签名改 1 字节、
  换一把公钥、未知 kid `k9`、设备不符）与进程内现生成的**测试密钥**（签各种到期日 / 码 / 设备的许可串喂其它分支）；
  生产公钥不进单测的验签路径（`LicenseVerifier.KeyTableOverride` 整张替换生产表）。
- 刷新有效期（`refresh [--json]`，`RefreshCore`，需求 2026-12-27-license-expiry-refresh §3.3 / 2026-12-31-license-signing §6）：
  本地有许可（已激活或已过期都行）且格式合法才发请求（带本地展示码 + 设备标识调 `POST /license/refresh`）；
  本地无许可 / 许可无效 / 拿不到设备标识都不发请求、exit 1、本地不动；
  200 只回重新签发的许可串：按上面的校验顺序验签（含 `deviceId` 等于本次请求的设备标识、`code` 等于本地许可的码），
  **不过报本地 `BAD_RESPONSE`、旧 LICENSE 一个字节都不覆盖**；通过才把许可串原文与 payload 的
  `expiresOn` / `activatedAt` 写回 `license`；服务端对过期码也回 200 —— 照样写回，按本地今天判 `expired`；
  文本输出 `到期日 YYYY-MM-DD`（过期追加「（已过期）」），`--json` 输出与 `status --json` 的 `license` 同构的单行
  JSON（共用 `ActivateCommands.AppendLicenseJson`，`code/expiresAt/activatedAt/expired` 同字段同顺序）；
  失败只打 stderr 一行、exit 1、不输出 JSON；失效类四码按 `LicenseInvalidator` 清本地（`--json` / `--out` 下静默清），
  网络 / 限速 / 5xx / 坏响应不清本地、不改本地。
- `LICENSE` 读取（`CliConfig.Load`，**每次读都验签、不缓存信任**）：明文 JSON `v:2`
  （`{"v":2,"license":"PZL1…" | null,"check":{"at":N},"rules":{"appliedVersion":"…"}}`）；
  `v` 不是 2（含旧 AES 信封 `v:1`）/ 验签不过 / payload 不合法 / 设备不匹配 / 旧明文格式 → 按未激活
  （stderr 一行「读取 CLI 配置失败（按未激活处理）…」，`license: null` 或缺省则安静地按未激活）；
  旧文件不迁移、不回写、不自动 refresh；`check.at` / `rules.appliedVersion` 是明文段，许可无效也照读。
- 规则请求：`rules update` 与自动检查都带 `X-Panz-License` + `X-Panz-Device`；拿不到设备标识时不发请求
  （`rules update` 报 `DEVICE_ID`、自动检查静默跳过），都不误清本地许可。
- 清本地许可：`LICENSE_DEVICE_MISMATCH` / `LICENSE_NOT_ACTIVATED` / `LICENSE_DEACTIVATED` / `LICENSE_INVALID`
  四类清（普通文本模式 stderr 一行提示；`--json` / `--out` 下静默清）；
  `LICENSE_EXPIRED` / `RATE_LIMITED` / `SERVER_BUSY` / `NETWORK` / 超时 / 坏响应不清。
- 版本闸四级链：`--panz-exe` → 数据根 `client.json` → 注册表 `InstallLocation` → 默认路径；
  `--panz-exe` 给了读不到直接报错；四级都读不到报错**不猜**。
- `rules update`：未激活 / 到期 / 拿不到设备标识 / 清单各错误码 / 坏清单 / `minClient` 不满足 /
  包下载失败 / sha256 不符 / 成功写入 —— 任何失败都不能破坏 `<数据根>\rules\` 里的现有文件。
- 自动检查：跳过无参数、`--version`/`-v`、`--help`/`-h`、首子命令 `activate`/`deactivate`/`refresh`/`rules`；
  `--json` / `--out` 不再整体跳过（仍受 TTL 与权益约束，发一次带设备头的请求但不打印任何提示，只静默清失效许可）。
- 试用档：`overview` / `view` 只许最新一份 done 快照（显式旧 id → `TRIAL_LIMIT` exit 3；文本 stderr、`--json` stdout `{"error","message","latest"}`；
  已过期首句带到期日）、`snapshots` 只最新一份、`growth` 只 top 3 且截断、`pending` 只给总数；`why` 全量；
  激活未过期后完整；**已过期**（到期日次日起）同样回到试用档（`trial:true`、`expired:true`）且规则更新被拒。
- 许可 gate（`LicenseGate`，在 `Main` 的 `AppPaths.Use` 之后、`SqliteNative.EnsureLoaded` / `--out` / `Store.Open` 之前）：
  `export-ndjson` / `import-ndjson` / `store dump` / `store dump-attribution` / `store dump-pending` / `migrate` / `pending apply`
  在未激活 / 已过期时 stderr 一行 + exit 3，**不建库、不建 `--out` 文件、不解压 native**；
  `store prune` / `store self-test` / `store --help` / 无子命令 / `--help` 调用不进 gate；`pending apply --dry-run` 同样先过 gate。
- 危险命令确认门（`DangerConfirm`，在 `LicenseGate.Check` 之后、`prompt` 早退 / `SqliteNative` / `--out` / 分发 / `AutoCheck` 之前）：
  `migrate` / `import-ndjson` / `store prune` / `reclassify` 不带精确 token `-y`（`--yes` / `-Y` 不算）时
  stderr 恰一行 `ConfirmLine` + exit 1，不建库 / 不动库、不写 `--out`、不加载 `e_sqlite3.dll`、不触发 AutoCheck；
  未激活 / 已过期时 `migrate` / `import-ndjson` 仍先 exit 3；带 `-y`（任意位置）行为与现状一致；help 输出不提 `-y`。
- `overview`：`DashboardExport.Overview` 复用 `BuildPart` / `Hidden` / `Num` 口径；`closureOk` 全字段已知（`hidden/reserved/metaBytes >= 0`）
  按 `used == tree + reserved(>0) + hidden + meta(>0)` 给 true / false，任一未知为 null；-1 字段文本打 `—`；DIFF 不判错 exit 0。
- `pending`：默认按占用 `alloc` 倒序（不再按类别汇总 `groups`）；`--cat` / `--app` / `--min-size` 过滤按待复核表 `form/cat`、`app` 列，
  `form/app/cat/note` 取原值（NULL → 空串，不用 `GuessCat` / 「（未分类）」兜底）；试用档只给总数 `{trial:true,total,truncated}`。
- `pending apply`：默认只更新 `pending_items` 的 `form/app/cat/note` 并清 `confidence/cand_pattern/cat_inferred/name_review`，
  行仍在待复核、不写 `appmap_rules`、不改 `dir_attribution`；幂等；`--save-rule` 走 `AppMapAdmin.ConfirmPending`（`source=manual` 规则 + 删行）
  并提示 `reclassify --vol <V> --all`；`--dry-run` 只校验不写；校验全部先做、任一条不过整批不写（`NOT_PENDING` / `NOT_FOUND` /
  `NO_SNAPSHOT` / `BAD_CATEGORY` / `BAD_FORM` / `BAD_PATH` / `DUPLICATE` / `BAD_INPUT`）；`--from -` 读 stdin。
- `growth --from/--to/--days`：`--from`/`--to` 同时给、存在且 done、`from != to`、root + mode 相同才可比；
  `--snapshot` 与 `--from/--to/--days` 互斥、`--days` 与 `--from` 互斥、`--days` 正整数；两份按 `dir_id` 对齐（`from` 没有按 0），
  排除卷根、只列正增长、SQL 只取 top N；`--days` 基线取 `started_at <= to.startedAt − N×24h` 的最近一份；试用档 top 3。
- `view`：`--db` 缺省 `AppPaths.Db`、`--snapshot` 缺省最新 done 快照；不存在 / 非 done → `SNAPSHOT_NOT_FOUND` exit 2
  （`--json` stdout）；试用档只许最新（旧 id 拒绝 exit 3、`TRIAL_LIMIT`）；`--json` 的 `tree[]` 只给卷根直接子目录
  （depth=1、不含卷根自身、不限条数、alloc 倒序、同 alloc path 升序，行字段 `TreeRow` 含 `denied/selfDenied`，
  路径折叠 `~`）；旧的省略 tree 参数已删（传了当未知参数忽略，`tree` 照常输出）；`ViewBuilder.ToJson(view)` 无参。
- `tree`：`--snapshot <id>` **必填**（缺 → stderr usage exit 1；非正整数 / 不存在 / 非 done → `SNAPSHOT_NOT_FOUND` exit 2，
  `--json` stdout）；试用档只许全库最新一份 done（旧 id / 别卷 → `TRIAL_LIMIT` exit 3）；不额外限层数/条数；
  无路径 = 快照卷根的直接子目录（顶层）；有路径 = 每个路径在该快照里的直接子目录（一层，不递归；`~` 按主目录展开，
  复用 `WhyCommand.CleanPath`）；排序 alloc 倒序、同 alloc path 升序；`--limit` 默认 20、**不设上限**（`<=0` / 非数字 exit 2）；
  被截断必须给总数与实际显示数（默认模式 `total`/`shown`/`truncated`，路径模式每项 `totalChildren`/`shown`/`truncated`；
  文本写明「共 N 个，显示 M 个」）；路径不在快照 / 别卷 / 非盘符 → 该条 `found:false` + `error`（不整条失败）；
  行形状走 Core `ViewBuilder.AppendTreeRow`（与 `view --json` 的 `tree[]` 共用）；只读、不进 gate、不碰 appmap / pending。
  Core 查询 `Store.ReadTreeDir` / `ReadTreeChildren` 走 `path_hash` 索引 + `COLLATE NOCASE`（不扫全表 dirs）。
- `why --json`：单行 `{"items":[…]}`，每条 `path/volume/valid` + `snapshot/dir/pending/rules/fingerprint`（`--exe` 追加 `exe`）；
  非盘符路径只带 `path/volume/valid/error`；没有库 stderr exit 2；文本模式不变；路径开头 `~` 按当前用户主目录展开（`CleanPath`，`pending apply` 同）。
- `overview --vol <字母>`：取该卷最新 done 快照；与 `--snapshot` 互斥；无效盘符 / 该卷无快照 exit 2。
- `snapshots --json` 带 `volumes[]`（每卷 `root/latestId/startedAt/mode/count`，不受 `--limit` 影响，给了 `--vol` 只列该卷）；
  `pending --json`（已激活）带 `categories[]`（`appmap_categories` 原值，`pending apply` 的 `cat` 必须在这里）。
- `reclassify` 的 `--db` 可省（缺省 `AppPaths.Db`；库不存在 stderr `没有库：` exit 2）——`rules update` / `pending apply --save-rule`
  打印的提示命令 `panzcli reclassify --vol X --all` / `--all` 才能直接跑。
- `status --json`：`license` 段只有 `code/expiresAt/activatedAt/expired`（一个到期字段 `expired`），`trial` 过期时为 true；
  `refresh --json` 成功输出的是同一个 license 对象（与 `status --json` 同构，共用 `AppendLicenseJson`）。
- 查询 limit 强制上限（默认 20 / 上限 100，只对 `snapshots` / `growth` / `pending`；`tree --limit` 不设上限）、
  路径折叠 `~`（`~` 可原样传给 `why` / `pending apply` / `tree`，按主目录展开）。
- 给冷启动 AI 的 `SKILL.md` 是唯一使用说明：改任何命令/参数/退出码/错误文案必须同批改 `SKILL.md` 与 `--help`；
  JSON 字段 / 口径的单一来源是 `HelpRegistry` 的 `JsonFields`（见下节），`SKILL.md` 只指向 `panzcli.exe <命令> --help` 的「JSON 字段」段、不再抄字段表。
- 原生库（`e_sqlite3.dll`）共用：`Panz.Cli.csproj` 从 NuGet `sqlite 3.53.4` 取 native dll，
  `CheckSqliteNative` 文件缺失直接构建设错；不 `EmbeddedResource` 内嵌，publish 目录由客户端发布流程带一份旁挂的
  `e_sqlite3.dll`（与 `panzcli.exe` 同目录）。启动 `SqliteNative.EnsureLoaded()` 先找 exe 同目录，找不到再回退
  `<数据根>\native\e_sqlite3.dll`，`NativeLibrary.Load` 失败打 stderr 返回非 0，不吞。
  没有数据根 native dll 时也能跑全部库命令（同目录那份够了）。

### help 维护（单一来源，2026-12-25）

- 主 help、危险命令区、逐命令 / 逐子命令 help 的唯一来源是 `src/Panz.Cli/Commands/HelpRegistry.cs`
  （`Entries` 元数据生成全部输出；`Program.PrintUsage()` 只转发 `HelpRegistry.PrintMain()`）。
- **加 / 删顶层命令或子命令**：同批改 `Program.Main` 的 `args[0] switch` 与 `HelpRegistry`
  （`Categories` / `Entries` / `Subcommands`）。`tests/Panz.Cli.Tests` 的 `TestHelpSystem` 会对照
  switch 源码清单与 `HelpRegistry.TopLevelKeys`，两边不一致会红（并从仓库根读 `Program.cs` 校验）。
- **危险命令区**只放 `migrate`、`import-ndjson`、`store prune`、`reclassify` 四个（`Dangerous: true` + `DangerLine`），
  主 help 末尾单独一节、普通区不重复列；`activate` / `deactivate` / `rules update` / `pending apply` / `export-ndjson` /
  `review call --persist` / `model set` 等常规写操作**不进**危险区，只在各自 help 写清会改 / 删什么。
- 每份 help 六段固定：**用途**（做什么 / 不做什么、只读或写库） / **用法** / **参数**（逐项 + 默认值，自动附全局
  `--data-dir`、`--out`、`-h/--help`） / **示例**（1–3 条可直接跑） / **退出码** / **限制**（激活 / 试用档 / 联网 / 写库）；
  有子命令的父命令多一段「子命令」列出全部子命令并指向 `<cmd> <sub> --help`。
- **`--help` / `-h` 是纯帮助**：`Program.Main` 最前面（编码设置之后、路径检查 / 数据根 / 许可 gate / `SqliteNative` /
  `--out` 之前）识别并打印对应 help、退出码 0；不校验参数（如 `tree --help` 不要求 `--snapshot`）、不联网（AutoCheck 不跑）、
  不加载 `e_sqlite3.dll`、不读 / 不建库、不写 `--out`、不建数据根、未激活 / 已过期也放行。新命令不要在参数解析里自己处理 `--help`。
- 无参数仍打印主 help 并退出 1；未知命令仍 stderr 报错 + 主 help 退出 1；`--version` / `-v` 行为不变。
- 改选项 / 默认值 / 退出码 / 错误码时同批改 `HelpRegistry`；`site/SKILL.md` 精简后以 `--help` 为命令用法的唯一出口。
- **「JSON 字段」段（2026-12-26）**：六段固定结构之外，会输出 `--json` 的命令条目可带第七段「JSON 字段」
  （`HelpEntry.JsonFields`，位置固定：**「参数」段之后、「示例」段之前**，每行两空格缩进）；没有 `JsonFields` 的命令
  输出与之前逐字一致（如 `activate` / `store prune` / `verify` / `model show`），主 help 不展开字段段，
  `--help` / `-h` 仍是纯帮助。
- **JSON 字段 / 口径的单一来源是 `HelpRegistry` 的 `JsonFields`**：改任何命令的 `--json` 输出字段、嵌套字段含义、
  缺失值口径或错误 JSON 通道，必须同批改 `HelpRegistry`（`JsonFields`）与 `tests/Panz.Cli.Tests`（`TestHelpJsonFields`
  的字段覆盖 / 段序断言）；`site/SKILL.md` 不再抄字段表，只指向 `panzcli.exe <命令> --help` 的「JSON 字段」段
  （按需只查要用到的命令）。错误 JSON 写实际通道：`SNAPSHOT_NOT_FOUND` / `TRIAL_LIMIT` 在 `view` / `tree`（及
  `overview` 的 `TRIAL_LIMIT`）走 stdout JSON，其余错误走 stderr 文本 + 退出码，不输出 JSON。

### 危险命令确认门（2026-12-25）

- 危险命令固定四个：`migrate` / `import-ndjson` / `store prune` / `reclassify`（唯一清单 `HelpRegistry.DangerousKeys`）。
- 确认文案放在 `HelpEntry.ConfirmLine`（仅这四个 `Dangerous` 条目填写，普通条目为 null），与 `DangerousKeys` 同源；
  **不进任何 help 输出**（主 help 与逐命令 `--help` / `-h` 一律不打印，也不出现 `-y` / 确认机制字样）。
- 门位（`Program.Main`）：`LicenseGate.Check` **之后**、`prompt` 早退与 `SqliteNative.EnsureLoaded` / `--out` 重定向 /
  分发 switch / `AutoCheck` **之前**（`Commands/DangerConfirm.cs`）。未激活 / 已过期时 `migrate` / `import-ndjson`
  仍先按许可 gate exit 3；被确认门挡下时只往 stderr 打一行 `ConfirmLine` 并 exit 1，不执行、不建库 / 不动库、
  不写 `--out`、不加载 `e_sqlite3.dll`、不建数据根文件、不触发 AutoCheck 联网。
- 放行只认**恰好等于 `-y`** 的 token（`StringComparer.Ordinal`；`--yes` / `-Y` 不算），可放在命令后任意位置；
  带 `-y` 时四个命令的参数 / 输出 / 退出码 / 许可 gate / 写库结果与未加门前完全一致（现有参数解析忽略未知 `-y`）。
- 新增 / 调整危险命令必须同批改 `HelpRegistry`（`DangerousKeys` / `Entries` / `ConfirmLine`）与该门，并补单测
  （`tests/Panz.Cli.Tests` 的 `TestDangerConfirm`）。

## 3. 编码与行尾

- 默认 **UTF-8 无 BOM + LF**（`.cs` `.csproj` `.md` `.json` `.sln`）；`.bat` / `.cmd` 只能写 ASCII、CRLF；
  其余例外见仓库根 `AGENTS.md`。
- 表格 / 路径样式：路径显示折叠家目录为 `~`；机器可读一律 `--json` 打单行紧凑 JSON（手写 `Util/JsonOut.Quote`，
  不用反射序列化 —— AOT 下反射调用会被裁）。
- `--json` 的错误也走 stdout（保持可解析），非 JSON 模式的错误信息走 stderr。

## 4. 密钥与日志（红线）

- **CLI 不内置私钥、不内置任何激活码密钥**：只内嵌**验签公钥**（`kid → SPKI PEM` 表，生产初始一把 `k1`，
  `src/Panz.Cli/License/LicenseVerifier.cs`；私钥只在服务端）；认码 / 到期 / 设备登记全在服务端码表与激活登记里；
  构建 `panzcli` 不需要任何环境变量。
- 不许把真实激活码、私钥、证书 / 私钥文件（`*.pfx` / `*.snk` / `.env`）写进仓库或测试夹具；
  不许在日志 / 错误消息里打激活码原文（日志只说错误码）。单测只用 API.md §9 的测试公钥 / 测试许可串与
  进程内现生成的测试密钥，生产公钥不进单测的验签路径。
- `Panz.Core` 里不许放密钥或授权判断；规则包的「下载 / sha256 / 原子写」在 `Panz.Core.Rules.RulePack`，
  「能不能更新」在 `src/Panz.Cli/Commands/RulesCommands.cs` 外层判断。

## 5. 激活码规格（唯一一份）

以服务端 `internal/license` 与激活 / 规则接口口径为准，`src/Panz.Cli/License/LicenseCode.cs`
是它在 CLI 侧的唯一实现（与服务端 `license_test.go` 同一组固定向量对齐）：

```
展示形态：<前缀>-<4位>-<4位>-<4位>-<4位>，例 P-7K3M-9Q2X-4TRD-8VWN
前缀    ：P 手工付费 / R 服务端额度兑换
随机部分：16 个 Crockford Base32 字符（0123456789ABCDEFGHJKMNPQRSTVWXYZ，无 I / L / O / U）
规范化  ：去首尾空白 → 转大写 → 去掉所有 "-" 和空白 → ^[PR][0-9A-HJKMNP-TV-Z]{16}$（17 位）
```

- 码本身**不携带签名与到期日**：它们都在服务端签发的许可串里（下面）。本地做格式规范化与展示格式化、
  许可串验签（`LicenseVerifier`）与到期判定；认码、到期、设备绑定仍以在线服务端的码表 / 激活登记为准。
- 到期判定按**北京时间**，唯一口径 `today > 到期日`：到期日当天仍有效，次日 0 点起过期；
  激活、规则更新、查询档位用同一口径。到期日由服务端按「首次激活当天 + 有效天数」定（2026-12-27 起；
  本地只在 `activate` / `refresh` 成功且**许可串验签通过**时照抄 payload 的 `expiresOn` / `activatedAt`，
  CLI 不解析码、不自己算到期日）；续期后本地要 `panzcli refresh` 才拿到新到期日。
- 许可串（`PZL1.<payload_b64url>.<sig_b64url>`，契约见 `server/docs/API.md` §9「许可串格式」）：
  两段 base64url 无填充；ECDSA P-256 + SHA-256，签名 P1363 固定 64 字节（`r` ‖ `s`）；
  验签对象是解码后的 payload 原始字节（不重新序列化 JSON）；公钥按 payload 的 `kid` 从内嵌表里取，
  **表里没有的 kid 一律拒**。payload 字段：`kid`、`code`（规范化展示形态）、`deviceId`、
  `expiresOn`（`YYYY-MM-DD`）、`activatedAt`（Unix 秒）、`iat`（签发时刻，客户端不校验）。
- 本地配置 `<数据根>\LICENSE`（明文 JSON，`v:2`，**不再 AES 信封**）：

  ```json
  {"v":2,"license":"PZL1.<payload>.<sig>","check":{"at":1765432100},"rules":{"appliedVersion":"1"}}
  ```

  `license` 是服务端签发的许可串原文（落盘原样、不重新序列化）；`null` / 缺省 = 未激活
  （`deactivate` 成功后清成 `null`）。`check.at`（自动检查节流时间戳）与 `rules.appliedVersion`
  （最近一次 `rules update` 应用的清单版本）是明文本地状态段，**不参与签名**、许可无效也照读。
  **每次读都验签，不做缓存信任**（`CliConfig.Load`）：`v` 不是 2（含旧 AES 信封 `{"v":1,"nonce":…,"data":…}`）/
  验签不过 / payload 不合法 / `deviceId` 不匹配 / 旧明文格式 → 按未激活（stderr 一行提示）；
  旧文件不迁移、不回写，也不自动调 `refresh`。`code` / `expiresAt`（取自 payload 的 `expiresOn`）/ `activatedAt`
  一律来自验签通过的 payload。只防改本地文件，**不是访问控制边界**：私钥只在服务端，在线鉴权仍在服务端码表。
- 本地许可判定：查询档位按本地文件判（读入时已验签，见上）；规则请求带 `X-Panz-License` + `X-Panz-Device`，
  收到 `LICENSE_DEVICE_MISMATCH` / `LICENSE_NOT_ACTIVATED` / `LICENSE_DEACTIVATED` / `LICENSE_INVALID` 时清本地许可
  （`LicenseInvalidator`，普通文本模式 stderr 一行提示，`--json` / `--out` 下只静默清）；
  `LICENSE_EXPIRED` / `RATE_LIMITED` / `SERVER_BUSY` / `NETWORK` 不清。
- 过期后高级能力全停 = 回到试用档：查询命令按试用档限幅（不报错退出，文本模式首行提示已过期；`--json` 不打印提示），
  `rules update` 拒绝（`LICENSE_EXPIRED`），`status` 显示「已过期」；自动检查过期不发请求、不写 `check.at`、不清本地许可。
  过期码仍可 `deactivate` / 重新激活新码；`LICENSE_EXPIRED` 不清本地许可（要保留它显示「已过期」）。

## 6. 反斜杠与 JSON

- C# 里写 Windows 路径别在 heredoc 里拼字面量 `\\`（heredoc 会折成 `/`），用 `Path.Combine` 或
  `(char)92`。JSON 字符串一律走 `Util.JsonOut.Quote`，不手拼转义。

## 7. 验证与提交

- 交付前跑第 2 节的编译 + 单测，贴命令原文 + 输出原文；单测必须 `tests: pass=N fail=0`。
- 不提交编译不过的版本；一个任务一个提交。
- 验证完不替用户启动 exe；不主动发包 / 不部署；发现别处该改的报负责人，不绕过它改。
