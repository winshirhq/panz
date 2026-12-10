# PLAN - 规则层实施顺序

> 生成日期：2026-11-03
> 串联三份 SPEC：`SPEC-path-fingerprint.md` / `SPEC-derive-layering.md` / `SPEC-firstscan-autoclassify.md`
> 状态：**进行中** —— 指纹库第 1、2a 步已完成，见 §0
> ⚠️ 下表的提交号来自开发期的内部仓库。本仓库 2026-11-16 从跟踪文件重建了全新历史，这些号在这里查不到 —— 想知道某项改了什么，读同行的文字，别去 `git show`。

---

## 0. 进度台账

**改代码前先看这里。** 每完成一项就勾掉并补提交号；没做的项后面写明为什么没做、卡在哪。

### 0.1 已完成

| 日期 | 提交 | 内容 |
|---|---|---|
| 11-03 | `d2de82a` | 指纹库第 1 步：PathCanon / FingerprintDb / 出厂基线 283 条 / `panzcli fingerprint <dump\|lookup\|check\|coverage>` |
| 11-03 | `c9bd698` | 指纹库第 2a 步：接入 `AppMap` 三层（Match / IsContainer / IsNonAppDeclared）+ 默认启用 + `--no-fingerprint` 对照 |
| 11-04 | `ed1df80` | 指纹库第 3 步：公理迁移 + 删代码 |
| 11-04 | `1dee730` | 清理 `traits.containerRoots`（新架构下永远用不上） |
| 11-04 | `6b9e0f1` | 容器判据修订：厂商壳判 wide，不再把公司目录当应用 |
| 11-04 | `7e9b2a4` | 容器判据再修订：子目录全是独立产品且自身不是产品 |
| 11-04 | `19e201e` | 分层标识去掉序号：R1/R2/R4b → `族/判据` |
| 11-04 | `b913c88` | `nameReview` 只表示真冲突 + 新增 `--no-fingerprint` 对照开关 |
| 11-04 | `3e9c9c7` | 容器判据补第三条（厂商根）—— **已回退**，改成统一 `ProductProbe` |
| 11-04 | `c0a6ee0` | 容器判据统一产品判定入口 `ProductProbe`（卸载项 → 指纹 → exe） |
| 11-04 | `a7aae8c` | 补 `非应用/安装缓存` 层；traits 独立于 `--no-fingerprint`；L3 收紧到唯一子目录 |
| 11-04 | `96af2f2` | exe 扫描结果在 probe 里缓存；预算耗尽不再静默 |
| 11-04 | `1a093a2` | 容器判据改成按子目录归产品族；`ExeProbeMaxKids` 1→4；加 `exescan` 排查命令 |
| 11-04 | `c643b62` | 修掉假缓存：`DeriveCache` 跨轮共享（原来每次 `Run` 新建，单轮命中率≈0） |
| 11-04 | `fb5a26f` | 缓存只记正向结论，不再存「不是产品」 |
| 11-04 | `2c68b57` | 合并成单一缓存：只存 exe 扫描结果，判断当场推导 |
| 11-04 | `b3ee75c` | `{*}` 从通配桶改走精确键 —— 规范化对输入和键做同一套，GUID 占位不需要通配；顺带消掉「理论上能跨段」 |
| 11-04 | `ba97229` | 类别判定三处修：组名「云同步占位」→「云盘与同步」、`Resolve` 增加 `pinned`（已有归属优先）、`RuleTables` 校验组名 ∈ 内置类别 |
| 11-04 | `ce32ed8` | exe 层放开 Microsoft 门禁：系统路径已由 `traits.systemPrefixes` 先挡，`C:\Windows` 靠指纹兜底；别名加 `windows operating system → Windows 系统组件` |
| 11-04 | `0c98cae` | exe 扫描去掉 `maxEntries` / 版本号目录跳过 / `bin` 跳过；归属 9972 行零差异，待复核仅 `C://ProgramData` 多一个 conf 75 错候选 |
| 11-04 | `7380af9` | exe 扫描去掉逐条 `Directory.Exists`（改 `EnumerateFileSystemInfos` 读属性），顺手修掉 junction 让 `reclassify` 抛异常退出的问题；逐行等价已验证 |
| 11-20 | `2bf1238` | AppX 包目录的规则键收敛到包名通配：`AppxKey` 收进 Core（`RuleAppx` 与 `RulesAdmin` 共用一份包名正则），待复核 payload 带出 `pattern`，**人工确认和打开编辑框都优先用它**；同一批 x64 + x86 归并成一条，形态或主体不一致整批打回；已有精确规则不自动改写 |
| 11-20 | `8d7aeff` | 通配落地即合并：页面上确认一条通配后，被它覆盖的其他待复核行立即隐藏、占用并入主行（撤销放出）；宿主保存时把 `pending_items` 里被本批通配盖住的行一起删掉 —— 否则「先不重建」会把这些已经有归属的行一直留在待办里 |
| 11-20 | 见提交 | migration 023 `fingerprint_hits`：build 时对内存里的完整目录列表算一遍「哪些出厂指纹落到了目录上」，规则页读表（192 ms → 6 ms）。**只存键不存内容**（form/app/cat 永远从当前 fingerprints.json 读，库改名或删条目不会留下过期副本）。`fingerprint_hits_meta` 记库签名。规则页**任何时候都不实时算**，表空就空着（只可能是没扫过、或一条都没命中）。两条回填路径：扫描每次重算（目录已在内存里），**重建只在表非空且签名对不上时**重算。历史命中保留（目录这次没了、库还在的仍列出） |
| 11-27 | `8d7ce5e` | 包根的规则键一律收敛到通配，**与能否解析出友好名脱钩**：`Deriver.WithAppxPattern` 在闸门前统一改写（Path 清空、样本落 `Sample`、`Pattern` 取 `AppxKey.PatternOf`），app / wide / nonapp 都适用。起因：`AppxReader` 把 `windowsappruntime` / `vclibs` / `ui.xaml` 这类框架包排除在索引外（本机 `Frameworks: 29`），AppX 层拿不到 DisplayName 就整条退掉、连拼好的 pattern 一起丢，落到 exe 层成了精确路径；包一更新规则失效，同一个包重新进待复核 |
| 11-29 | 待提交 | `RuleAppx` 的 `NameReview` 对齐卸载项层：**新建主体不置 `nameReview`**（原来 `match.Name` 为空即置，首扫空表时每条 UWP 都是「新名字」→ 全被 `IsEligible` 的 `!NameReview` 挡住，200 分也落不了盘）。保留两条真冲突判据：复用既有名字且 `Score < 0.85`、快捷方式名与卸载项名互不包含。note 里补「（新建主体，名字取自包清单）」便于回溯 |

### 0.2 未完成

#### 指纹库

> 第 2b 步（证据校验）2026-11-04 决定不做，已移到 §0.3。

- [x] **第 3 步：公理迁移**（2026-11-04 完成）
  - [x] `VolumeAxioms` 12 条 + AppData 13 条 → `entries`（数据第 1 步就有，本次删代码）
  - [x] 系统目录兜底的两条通配 → `entries`
  - [x] `MsProductMarks` 17 个关键词 → **直接删除**，不再搬。实测本机 `ProgramData\Microsoft` 下 11 个子目录全部有精确规则（含产品词的 5 条），关键词名单在本机零影响；新机器上若出现未覆盖的微软产品目录，会被 `programdata\microsoft\*` 兜底判成系统组件 conf 85 —— 低于自动归档阈值 88，仍会进待复核
  - [x] `ContainerCheck` 三份名单 → `traits`，代码改为读数据
  - [x] 删 `VolumeAxioms.cs`（整文件）、`RuleFallback` 的卷级公理 + 系统目录两个分支、`ContainerCheck` 三份常量
  - [x] `Deriver` 去掉形态公理那一层（七级变六级）
  - [x] `tools/lint_paths.py`：`Panz.Core/Rules/` 下不许盘符路径字面量，本行或上一行写 `lint-exempt: <理由>` 豁免
    - 顺带把 `RuleExe.IsSystemPath` 的 `c:\windows` / `c:\programdata\microsoft` 也数据化（`traits.systemPrefixes`）
    - 唯一豁免：`RuleAppx` 的 `WappsRoot` / `PkgRoot`（AppX 安装根是位置常量，entries 里没有也不该有对应条目）
  - **验证**：279 条规则下改动前后 `dir_attribution` **逐行 0 差异**；零规则下 82 主体 / 9 970 of 9 972 已归类 / 1 条待复核，与改动前完全一致

#### 推导分层

- [x] `traits` 接进 `ContainerCheck` / `RuleExe`（第 3 步一起做的）
  - `containerRoots` 精确等于、`installAreas` / `systemPrefixes` 前缀匹配（`PathCanon.IsUnder`，带边界判断）
  - `cacheLeafKeys` 比对 `NameKey.Normalize` 后的末级段
- [x] 死代码清理：`RuleFallback` 删到只剩容器判定，`ContainerCheck` 只剩算法没有名单
- [x] `containerRoots` 死数据清理（2026-11-04）
  - **怎么证明的**：零规则 + 指纹跑全盘，`pending_items` 只剩 `C:\OneDriveTemp` 一条 ——
    那 5 条路径（`program files` / `x86` / `programdata` / `windowsapps` / `…\packages`）
    一次都没进 pending，`LooksContainer` 永远问不到它们
  - 连带删掉 `ContainerCheck.IsContainerRoot` 整个方法，`LooksContainer` 只剩「子目录 ≥2 个独立产品」
  - 验证：279 条规则下与最初基线 **0 差异**；零规则下 82 主体 / 9 965 app_cat / 1 条待复核，与删之前一致
  - **代价**：`--no-fingerprint` 对照模式少了这条判据，`C:\ProgramData` 这类目录会退回
    「子目录凑不满 2 个就继续按 exe 证据判」—— 那正是当初写死名单要躲的坑。只影响开发对照，生产永远有指纹

#### 首扫自动归类

- [x] **前置修正：`nameReview` 收窄**（`b913c88`）—— 原来「新建主体」也设 `nameReview`，
      而 app 档门槛是 `!NameReview`，导致新用户首扫时 app 形态 100% 被挡。不先修这个，
      自动归档的 app 档写出来也是空转
- [x] **P1 免 IO 阶段**（`594f20d`）—— 安装区根精确命中 → wide；子目录递归汇总（有容器 → wide /
      唯一产品 → 壳 / 同族 → app / 不同族 → wide）。挂 `Deriver.Run` 最前面，自身是产品时不下结论。
      实测：归属 9972 行零差异，待复核 5 行全改进，命中 7 → 10
- [x] **P1 改成查 `dirs` 表拿子目录**（`b430a3e`）—— `Store.ReadDirTree()` 一次读进内存；
      3.65 s → 1.13 s，待复核/归属与枚举版逐行相同；顺带绕开 junction 权限问题
- [x] **P2 exe 阶段**（`b3f5f17`）—— 只看本层直接 exe（同族 → app，多族 → 待定），没有才递归；
      实测命中 10 → 8（ATP 对半多族、microsoft shared 碎片化），都是规则直接后果
- [x] **安装缓存 nonapp 提到 P1 + 单 exe 门槛放开**（`4fbf886`）—— nonapp 排在 P2 前，否则
      安装缓存会从 nonapp 掉成 wide；放开后 Program Files 63 个顶层目录候选 36 → 41，人工核过无误判
- [x] **主体（2026-11-13，`6019edf`）** —— `AutoClassify.Run` 收敛循环 + 三档阈值常量
      （80 / 88 / 90）+ 8 轮 + 构建阶段 60 s + 每轮 300 条；扫描收尾两条路径都接上；
      规则页自动归档（2026-11-26 起是规则表的来源筛选 + 绿标签，原来那个 tab 已删）；CLI `panzcli autoclassify [--dry-run] [--no-refresh]`
  - **migration 写成 021，不是 SPEC 写的 013**：001~020 已经合并进 `schema.sql`（基线 v20），
    021 是基线之后的第一个增量。旧版客户端读到 v21 会拒绝启动（ADR-002）。
  - **加了 4 列而不是 1 列**：除 `confidence` 外还有 `cand_pattern` / `cat_inferred` / `name_review`。
    FR-1 的 app 档判据要用后三项，而它们只活在 note 文案和内存候选对象里；不带出来就只能
    解析文案或重跑一遍推导。`cand_pattern` 尤其关键：AppX 层产的是通配规则，pending 行里
    只有样本路径，不带 pattern 就只能给单个包建精确规则。
  - 验证（临时库）：18 条待复核里 1 条够格 → 落 1 条 AppX 通配规则（Xbox 应用 / 游戏 / conf 88），
    第 2 轮收敛，2.5 s（几乎全是 Reclassify）；连跑第二次 written=0；归属零变化。
- [x] **§9.7 指纹置信度门槛（`6019edf`）** —— `FingerprintDb.MinEffectiveScore = 88`，
      低于它的条目不进索引（仍留在 `Entries` 里供 dump）。
      **实测当前基线 278 条没有一个低于 88**（88×4 / 90×1 / 96×273）——SPEC 里写的
      `windows\*` / `programdata\microsoft\*` 两条 85 分已经不在了。所以这道门目前零影响，
      是给「以后往库里塞低分兜底」留的闸。
- [ ] AC-1 的留出法验证（§4.1）—— 要做：剔掉 20% 基线条目 + 清空规则表 + 重扫，
      看人工剩余是否 ≤ 留出量的 20%。本机基线从本机规则提炼，得换一份不重叠的留出集才有意义。

#### 服务端同步

- [ ] **只定了客户端侧接口，未实现**（`SPEC-path-fingerprint.md` §9）
  - 版本 / 增量 upsert / 签名 / 回滚 / 独立开关默认关
  - 服务端实现不在本次范围

### 0.3 明确不做（别再提）

| 项 | 原因 |
|---|---|
| **指纹库第 2b 步：证据校验** | `SPEC-path-fingerprint.md` §4.3：实测 `vol=any` 只有 12/145 能在卸载项表查到，「查不到」是粒度差造成的结构性常态，不是风险信号。按原方案执行会废掉 92% 的 any 条目 |
| 本机提炼（`fingerprints.local.json`） | `SPEC-path-fingerprint.md` §10.2：1.0 不做 |
| 众包上传（用户规则发服务端） | 不在设计里。要做需先过脱敏 + 加盐哈希 + 独立开关 |
| 指纹库执行「退回待复核」 | `SPEC-firstscan-autoclassify.md` §9.4：技术上做不干净 |
| `vol` 白名单允许用户扩展 | `SPEC-path-fingerprint.md` §10.3：会让两套机制并存 |
| **父判 wide 后「子目录候选一次铺开」**（2026-11-04） | `SPEC-derive-layering.md` §10：等于把整层塞进待复核，`Program Files` 一层就 28 条，跟首扫不打扰人相悖。逐轮剥实测最贵一轮 152 次 exe 扫描、余量 24%，没必要 |
| **`C:\Users` 走 junction / 用户目录重定向到别盘**（2026-11-04） | `SPEC-path-fingerprint.md` §10.5：归属结论不受影响（指纹只看规范化路径），受影响的只是「C 盘占用」这个数字。要判得逐层解 reparse point，收益与成本不匹配 |
| **规范化时抹版本号**（2026-11-04） | `SPEC-path-fingerprint.md` §3.1：抹了会吃掉产品名，`Visual Studio 2022` 与 `2019` 会互相抢占。**现状就是不抹，不需要改** |

### 0.4 已知问题（不是本次引入，但别忘）

**2026-11-04 清空。** 原来两条都修掉了，记录留在这儿免得被当成都还在：

| 原问题 | 处置 |
|---|---|
| `panzcli store dump-pending` 报 `no such column: snapshot_id` | 已修。migration 006 把待复核改成按路径存，那条查询没跟着改。现在按 `path_raw / alloc / form / app / cat / note / reason / seen_at` 输出，按占用降序，首行 `#` 列名。`dump-attribution` 查过了，`dir_attribution` 仍有 `snapshot_id`，不受影响 |
| `{*}`（GUID 占位）在 `PathGlob` 下理论上能跨段 | 已修。`{*}` 改成走精确字典（`FingerprintDb.HasWildcard`），根因是 `PathCanon` 对输入和键做同一套规范化、两边都变成字面 `{*}`，本来就不需要通配。通配 64 → 63，自检加了正反两条探针 |

#### 推导的盲区（2026-11-04 实测，不是 bug）

`--no-fingerprint` 下本机 29 条待复核里 **7 条**六层全失手（去掉 exe 扫描的三条限制后从 8 条降到 7 条）：

| 原因 | 条数 | 目录 |
|---|---:|---|
| 子树里没有 exe（深度 3 内） | 4 | `Program Files\WindowsApps`、`Reference Assemblies`、`WindowsPowerShell`、`Windows NT` |
| exe 都在，但版本资源全空 | 2 | `Program Files\CCBComponents`（4 个）、`C://Users//me`（6 个，Product / Company 都为空） |
| 只有 1 个 exe（`ExeRead ≥ 2` 不放开） | 1 | `Program Files\Windows Photo Viewer` |

**这 7 条全部被指纹覆盖（conf 96）**，正常模式根本不会进待复核。

两点值得记住：

- 其中 2 条（`WindowsApps` / `Users`）本来是容器，容器判据要求「子目录是独立产品」，这两处子目录是包目录和数据目录，判据够不着。这条公理已经在指纹里，推导侧不该再写一遍。
- 「没有可用证据」这种笼统原因已经拆细：`RuleExe` 区分「子树里没有 exe」与「N 个 exe 都没有可读的版本资源」，否则排查只能靠猜。

**去掉三条限制后的新代价**（2026-11-04）：`C://ProgramData` 从「无候选」变成
「Microsoft Windows Desktop Runtime - 8.0.14 (x86) / conf 75」—— 容器被 exe 证据带偏。
正常模式有指纹 wide 条目压着；只在 `--no-fingerprint` 对照组出现，且 conf 75 低于任何自动归档阈值。

**扫描耗时标定**（C 根下除 `C://Windows` 的全部目录，逐目录 `exescan`）：

| 深度 | 合计 | 备注 |
|---|---:|---|
| 3 | 2.1 s | 含每目录约 75 ms 进程启动 |
| 8 | 8.6 s | `Program Files` / `PF(x86)` / `Users` 会撞 `maxExe=300` 提前结束 |

热缓存下全额跑（`maxExe` 也放开）：`C://Users` 2.0 s / `C://Program Files` 2.4 s。
`maxExe` 才是真正的成本闸门（2.7 ms/个），条目数不是。

---

## 1. 顺序

```
指纹库 ──┬─→ 推导分层（同期，不分两轮）
         │        │
         └────────┴─→ 首扫自动归类
```

**指纹库先做**（2026-11-03 定）。理由：

- 它减少的是**待复核总量**，后面两个功能都是在"剩下的"上面工作
- 它先落地，`VolumeAxioms` 才有地方搬（推导分层依赖它的数据文件格式）
- 它的验收跟另外两个独立，可以先单独验证

**推导分层跟指纹库同期**（`SPEC-derive-layering.md` §9.3）。不做「指纹库上线但 VolumeAxioms 还在」的中间态 —— 那个中间态就是这次重构要消除的重复。

**首扫自动归类最后**。它依赖前两者的结果才能验收（见 §4）。

---

## 2. 指纹库内部拆三步

| 步 | 做什么 | 完成判据 | 状态 |
|---|---|---|---|
| 1 | 数据格式 + 加载 + 规范化 + 匹配（**只读，不接入归属**） | 单测：规范化零碰撞、`E:\windows` 不命中、`D:\Program Files\Git` 命中 | ✅ `d2de82a` |
| 2a | 接入 `AppMap` 三层 | `dir_attribution` 与「不接指纹」逐行比对，差异逐条可解释 | ✅ `c9bd698`（0 差异 + 反证实验通过） |
| 2b | ~~证据校验~~ | —— | ❌ 2026-11-04 决定不做，见 §0.3 |
| 3 | 公理迁移 + 删代码 | 改动前后 `dir_attribution` **0 差异** | ✅ 2026-11-04（0 差异已验证） |

**第 1 步先不接入归属**，是为了能在不影响现有行为的前提下把格式和匹配跑通。第 2、3 步各做一次全量比对 —— 第 3 步要求 0 差异，是因为它只是搬运，不该改变任何结论。

**第 2 步原本拆成 2a / 2b**：接入是「会不会判错」，证据校验是「特定机器上会不会误命中」。
2b 后来被数据否掉了 —— `vol=any` 只有 8% 的条目能在卸载项表里查到，
「查不到就降级」会废掉 92% 的 any 条目。理由见 `SPEC-path-fingerprint.md` §4.3。

---

## 3. 出厂基线怎么来

```
出厂基线 = 公理全集（12 条路径 + 9 组 AppData，展开）
         + 从规则提炼的实体条目（218 条路径 + 61 条 AppX pattern，采样）
         + 从代码迁来的兜底条目（windows\*、programdata\microsoft\*、微软产品精确覆盖）
```

生成期做一次，产出 `rules/fingerprints.json`，嵌入程序集。**条目本身不带来源标记**（不加 `from` 字段）——
库从哪加载由加载器决定，不是条目自己说的：`%LOCALAPPDATA%\Winshir\Panz\rules\fingerprints.json` 存在就用它，
否则用嵌入那份，外部那份解析失败再回落嵌入并记日志。实际选中的来源打日志、`panzcli fingerprint` 与
`panzcli derive` 都打出来，JSON 里只留一个内容版本 `pkg`（换库时改它，否则「换了没生效」只能靠猜）。

---

## 4. AC-1 的验证陷阱（这条最容易做错）

`SPEC-firstscan-autoclassify.md` 的 AC-1 是「空规则表 + 全盘首扫 → 人工剩余 ≤ 56 条」。

**但这台机器测不出来。** 出厂基线就是从这台机器的 279 条规则提炼的，在本机上它必然覆盖 100% —— 拿它测「新用户效果」是循环论证，测出来一定是满分，然后发布后被打脸。

### 4.1 用留出法

从 279 条里**按应用整组留出**，模拟「新机器上装了没见过的软件」：

1. 选 10–15 个应用，把它们的**全部规则**从基线里剔除（不是随机抽单条 —— 单条留出不真实，因为一个应用的规则是成组的）
2. **同时把规则表里这些规则也删掉**。只剔基线不删规则表的话，首扫直接命中规则表，指纹库根本没机会，测的是规则而不是基线 —— **这一步漏了，整个验证就是假的**
3. 用剩下的条目跑首扫，看留出的那批能否被推导 + 自动归档覆盖

**选法**（不是固定清单 —— 规则表会变）：

- 优先规则数 1–2 条的**小众软件**。本机的可用候选：Neovim、小鹤音形、Process Lasso、CPU-Z MSI、WSL、Sunshine、NZTX CAM
- **排除**系统组件、驱动、微软自家产品 —— 它们每台机器都有，留出它们不叫「没见过」
- **排除**跨多个标准根的应用（比如 `.NET` 同时有 `Program Files` / `x86` / `Reference Assemblies` 三处），留出会连带影响别的判定

**留出量按 20% 算**（约 50 条），跟 AC-1 的 20% 门槛对齐。

操作流程（在临时库上）：

```
1. 复制正式库到 --data-dir 临时目录
2. 从 fingerprints.json 删掉留出应用的条目
3. 从 appmap_rules 删掉留出应用的规则
4. reclassify → 这些目录回到 pending
5. 跑首扫自动归类循环
6. 数剩下多少条要人工判 = AC-1 的实测值
```

### 4.2 留出法测不了的东西

它测的是「软件我们见过、但这台机器上没有」。**测不了「软件我们完全没见过」**（比如一个只装 Adobe 全家桶的设计师，我们的基线里可能一条都没有）。

那部分只能靠首扫自动归类 + 推导。所以两个功能不是替代关系：

| | 覆盖什么 | 覆盖不了 |
|---|---|---|
| 指纹库 | 我们**见过**的软件 | 没见过的 |
| 首扫自动归档 | 没见过的（靠推导 + 证据） | 证据也没有的（真没线索） |

**指纹库不会让 AC-1 自动达标。** 它降低的是待复核总量，不是把人工降到 0。

---

## 5. 每一步的验收

| 阶段 | 验收 | 用哪个工具 |
|---|---|---|
| 指纹库步 1 | 单测：规范化 / 作用域 / 通配上限 / 加载失败 | 新增 `tests/` 用例 |
| 指纹库步 2 | 一次全盘扫描，归属差异逐条可解释 | `Store.AttributionFingerprint` 逐行比 |
| 指纹库步 3 | 改动前后 **0 差异** | 同上 + `tools/verify_build.py` |
| 推导分层 | `Rules/` 下无盘符路径字面量 | 新增单测扫源码 |
| 首扫自动归类 | AC-1..9，其中 AC-1 用留出法 | 临时库 `--data-dir` |

**全部在临时库跑**（`--data-dir` / `PANZ_DATA_DIR`），正式库一份不动。

---

## 6. 风险

| 风险 | 处理 |
|---|---|
| 步 3 删代码后结论变了 | 必须 0 差异；有差异先停，逐条查，不许「预期内有差异」 |
| 指纹库覆盖率高但错判 | 第 2 步的逐行比对 + `vol=any` 的严格校验 |
| 留出法自己骗自己 | 留出要按应用整组，且必须是真实存在过规则的（不能挑"本来就没规则的"） |
| 首扫自动归类的 60 秒预算（构建阶段） | 指纹库落地后 exe 层调用会大幅减少，需实测校准（`SPEC-firstscan-autoclassify.md` §9.5） |
