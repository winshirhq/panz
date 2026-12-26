# SPEC - 推导分层与单一出处

> 生成日期：2026-11-03
> 状态：**已实现**（2026-11-04）—— §3 的迁移表全部落地，代码里对应的常量已删除
> 前置：`SPEC-path-fingerprint.md`（知识层的存储形态）
> 本文解决：**推导和指纹库不许有两份同一件事**（用户 2026-11-03 定的原则）
>
> **落地结果**：`VolumeAxioms.cs` 整文件删除；`RuleFallback` 与 `RuleExe` 已于 2026-11-06 整体删除；
> `ContainerCheck` 只剩算法、三份名单改读 `traits`；`Deriver` 去掉形态公理那一层，判定顺序七级变六级。
> `MsProductMarks` 没有搬进 `entries`，直接删除（本机实测零影响，理由见 §3.2）。
> 验证：279 条规则下改动前后 `dir_attribution` **逐行 0 差异**；零规则下结论也与改动前一致。
> 新增检查 `tools/lint_paths.py` 守住「Rules/ 下不许盘符路径字面量」。

---

## 1. 原则

**一条判据只有一个出处。**

不是「两处都写、启动时自检是否一致」—— 那是给分叉打补丁。自检能发现分叉，但分叉已经发生了，用户看到的已经是错的。要的是**结构上不可能分叉**。

手段是：**把「知识」从代码里全部搬进数据文件，代码只留「算法」。**

判断一条东西该在哪：

| 问题 | 归属 |
|---|---|
| 「`c:\windows` 归什么」—— 换个问法「这个路径算什么」 | 知识 → 数据文件 |
| 「怎么判断这棵子树只有一个主人」—— 换个问法「怎么算」 | 算法 → 代码 |
| 「这台机器注册表里写着什么」 | 证据 → 运行时采集 |

知识是无界的（世界上有多少软件就有多少条结论），代码是有界的（算法就那么几段）。**只有知识会膨胀，所以知识必须在数据里。**

---

## 2. 三层

| 层 | 内容 | 存储 | 变了要做什么 |
|---|---|---|---|
| **知识层** | 路径 → 结论；路径 → 性质；别名 / 名称→类别 | `fingerprints.json`（`entries` + `dataDirs` + `traits` + `aliases` + `appCategoryRules`；原 `rule-tables.json` 2026-12-26 并入）；嵌入资源，`%LOCALAPPDATA%\Winshir\Panz\rules\` 下同名文件优先 | 换文件（重启生效）/ 发版 |
| **证据层** | 卸载项、AppX 清单、exe 版本资源、快捷方式 | 采集后缓存 7 天 | 重新采集 |
| **启发层** | 容器判定、路径段 → 既有应用 | 代码 | 发版 |

现在的问题不是层次不清，是**知识层的东西散在代码里**，跟数据文件重复。

---

## 3. 要搬走的知识（逐条）

我扫了一遍 `Derive/` 下所有硬编码常量，全部列在这里：

| # | 位置 | 内容 | 搬去哪 |
|---|---|---|---|
| 1 | `VolumeAxioms.Table`（12 条） | `c:\windows` → 系统组件、`c:\program files` → wide… | `entries` |
| 2 | `VolumeAxioms.AppDataLevels/Scope/Sub` | `<用户>\AppData[\Local\|Roaming\|LocalLow][\Programs\|Microsoft\|Packages]` → wide | `entries`（9 条通配） |
| 3 | `RuleFallback` 的 `c:\windows` 前缀判断 | Windows 下的子目录归系统组件（conf 85） | `entries`（通配兜底） |
| 4 | `RuleFallback.MsProductMarks`（17 个关键词） | ProgramData\Microsoft 下哪些是微软产品 | `entries`（精确覆盖优先于通配兜底） |
| 5 | `ContainerCheck.IsContainerRoot`（4 条路径 + packages） | 结构性容器根 | ~~`traits.containerRoots`~~ → **直接删除**：那 5 条在 `entries` 里也是 wide，命中后不进 pending，`LooksContainer` 问不到（见 §3.3） |
| 6 | `ContainerCheck.CacheLeafKeys`（22 个目录名） | 像安装缓存的目录名 | `traits.cacheLeafKeys` |
| 7 | `ContainerCheck.InstallAreaRegex` | 哪些区域算安装区 | `traits.installAreas` |
| 8 | `ContainerCheck.UserPackagesRegex` | `<用户>\AppData\Local\Packages` | `entries` + `traits.installAreas` |

### 3.1 第 1、2 条的来源：**展开全集，不靠采样**

实测（2026-11-03，本机 `data/vol_C/appmap.json` 对 12 条公理）：

- **12 条路径公理：规则表 12/12 全覆盖** —— 它们本来就是从规则里长出来的
- **AppData 9 种组合：规则表只覆盖 5/9** —— 缺的 `roaming\programs`、`roaming\packages`、`locallow\programs`、`locallow\packages` 查过磁盘目录表，**这台机器上确实不存在**（`LocalLow` 是空的），不是漏判

这说明：**规则表是采样，公理是全集。**

本机提炼时采样就够了（反正只服务这台机器）。但**出厂基线不行** —— 新用户机器上建了 `AppData\Roaming\Programs` 而我们没这条，就会漏判。

所以生成出厂基线时，第 1、2 条要**从模式展开成全集**，不是从规则里数出现过的那些：

```
出厂基线 = 公理全集（12 条路径 + 9 条 AppData 组合，展开）
         + 从规则提炼的实体条目（218 条路径 + 61 条 AppX pattern，采样）
```

展开这一步在生成期做一次，运行期不需要知道哪条是展开的、哪条是提炼的（**不加 `from` 字段** —— 2026-11-03 定）。

### 3.2 `MsProductMarks` 为什么不是「搬」，而是「删」

原逻辑：`ProgramData\Microsoft` 下，目录名**不**匹配 17 个关键词（visual studio / edge / office / teams…）的，归「Windows 系统组件」conf 85。

按 §3 的「通配兜底 + 精确覆盖」改写，本该给每个关键词补一条精确条目。**实测后决定不补**：

- 本机 `ProgramData\Microsoft` 下 **11 个子目录全部有精确规则**，含产品词的 5 条（EdgeUpdate / VisualStudio / Windows Defender / Defender ATP / Security Health）也都有
- 所以删掉关键词名单，在本机**零影响**（`dir_attribution` 逐行验证过）
- 其余常见微软产品路径（`\Office`、`\Teams`…）本机不存在，补了也没法验证 —— **没有真机依据不编路径**

**留下的一处行为差异**：新机器上如果出现未覆盖的微软产品目录（比如 `ProgramData\Microsoft\Office`），
旧逻辑会「识别为微软产品 → 不判系统组件 → 继续走到容器层 / 进待复核」，
新逻辑会「被 `programdata\microsoft\*` 兜底判成系统组件 conf 85」。

> ⚠️ **2026-11-04 更正**：这里原来写「conf 85 低于自动归档阈值 88，仍会进待复核」—— **那是错的**。
> 指纹命中在 `AppMap.Match` 阶段直接归属，**根本不进 pending**，没有「进待复核」这一步。
> 所以 `programdata\microsoft\*`（s=85）会静默判成「Windows 系统组件」。
> 这已经是待决项，见 `SPEC-firstscan-autoclassify.md` §9.7（倾向给指纹加「最低生效置信度 88」）。
> 真要修的时候，按实际见到的路径补精确条目即可，不需要恢复关键词名单。

### 3.3 `containerRoots` 为什么也删了

第 5 条（结构性容器根）本该搬进 `traits.containerRoots`，**搬完跑起来发现它在新架构下永远用不上**：

那 5 条路径（`program files` / `x86` / `programdata` / `windowsapps` / `…\appdata\local\packages`）
在 `entries` 里本来就是 wide 条目。wide 命中后 `PendingScan` 记为「不报、不封闭」，路径本身**不进 pending**。
而 `IsContainerRoot` 只在 `LooksContainer` 里被调用，`LooksContainer` 又只对 pending 里的目录跑 —— 永远问不到。

**怎么验证的**（不靠推理）：零规则 + 指纹跑全盘，`pending_items` 只剩 `C:\OneDriveTemp` 一条，
那 5 条一次都没出现；给 `IsContainerRoot` 加临时调试输出，命中次数 **0**。

于是连 `IsContainerRoot` 整个方法一起删，`LooksContainer` 只剩「直接子目录 ≥2 个独立产品」。

**代价**：`--no-fingerprint` 对照模式少了这条判据，`C:\ProgramData` 这类目录会退回
「子目录凑不满 2 个就继续按 exe 证据判」—— 那正是当初写死名单要躲的坑。
只影响开发对照，生产路径永远有指纹，验证过 0 差异。

**第 3、4 条怎么搬**（否定条件是指纹库表达不了的，要改写）：

现在的逻辑是「ProgramData\Microsoft 下，目录名不匹配这 17 个关键词 → 归 Windows 系统组件」。指纹库的 `k` 是正向匹配，写不出「除了这些」。

改写成本文最常用的两个模式之一 —— **通配兜底 + 精确覆盖**：

```json
{ "k": "programdata\\microsoft\\*", "f": "app", "a": "Windows 系统组件", "c": "系统组件", "s": 85 }
{ "k": "programdata\\microsoft\\edge", "f": "app", "a": "Microsoft Edge", "c": "浏览器" }
{ "k": "programdata\\microsoft\\office", "f": "app", "a": "Microsoft Office", "c": "办公与文档" }
```

匹配顺序是「精确字典 → 通配列表」（`SPEC-path-fingerprint.md` §4.2），所以精确条目永远赢过 `*`。代码里的否定条件就这么消失了。

同理 `c:\windows\*`：

```json
{ "k": "windows", "f": "app", "a": "Windows 系统组件", "c": "系统组件", "vol": "sys", "s": 92 }
{ "k": "windows\\*", "f": "app", "a": "Windows 系统组件", "c": "系统组件", "vol": "sys", "s": 85 }
```

第一条管 `C:\Windows` 本身，第二条管它下面所有子目录。

---

## 4. 搬完之后的 derive

```
变更前：R0 公理 → R1 卸载项 → R2 AppX → R3 exe → R5 路径词 → R6 快捷方式 → R4(公理/系统目录/容器)
变更后：卸载项 → AppX → exe → 路径词 → 快捷方式 → 兜底（非应用 → 容器）
```

**原 R0 和原 R4a 整段删除。** 它们覆盖的路径在 `AppMap.Match` 阶段（指纹库，第 3 层）就已经有归属了，走不到 derive。

**兜底层内部按「封闭强度」排：非应用 → 容器。** nonapp 挡子孙（整棵封闭），wide 不挡（子目录各自判）。
安装缓存目录先被判 wide 的话，里面的 GUID 子目录会一个个浮出来问人。

| 判据 | 标识 | conf | 输入 |
|---|---|---:|---|
| 安装区内 + 目录名命中缓存名单 | `非应用/安装缓存` | 90 | `traits.installAreas` + `traits.cacheLeafKeys` |
| 子目录全是独立产品 / ≥2 个独立产品 | `容器/P1汇总`、`容器/P2汇总` | 85 | 子树结构 + 产品判定 |

> `容器/壳目录`、`容器/多产品` 和 80 分都是 `RuleFallback` 的历史值。那一层 2026-11-06 删除后，
> 容器结论统一由 `P1Resolver` / `P2Resolver` 走 `ContainerCheck.DecideFromKids` 汇总，**85**。

**兜底层留在代码**，它的输入是「这棵子树有几个独立产品」「目录名像不像安装缓存」，
都是运行时信息，数据文件存不下。

**路径词层（路径段 → 既有应用）留在代码**，它依赖「这台机器上已经有哪些应用」，同样存不下。

### 4.1 分层标识：不带序号

原来的标识是 `R0 / R1 / R2 / R3 / R4-0 / R4a / R4b / R4c / R5 / R6`，2026-11-04 全部废弃，改成 `族/判据`。

**为什么废掉序号。** 序号同时承担两个职责：标识这一层是什么，和表示它排第几。删一层，后面的身份全变。这次已经把 R0 / R4a 删了、R4c 删了又收窄着加回，剩下的 R4b 执行顺序在最后、序号却最小 —— 编号顺序与执行顺序相反，任何按编号理解优先级的人都会读反。

更麻烦的是这些标识**会持久化**：`PendingBuilder.cs` 把 `[conf 96 · 卸载项/精确]` 拼进 `pending_items.note`，历史行改不掉。如果只是重排成连续 R1–R6，旧 note 里的 `R4`（容器）会被读成新的路径词层、`R5` 被读成快捷方式层、`R6` 被读成容器层 —— 三层语义同时反转。

**现在顺序只由 `Deriver.Run` 的调用链表达**（以代码为准）：

`RuleDataDir（数据目录，零 IO）→ P1 → 卸载项 → AppX →〔体积闸门：>30 GB 不跑 exe〕→ P2 → 跨安装区同构（仅 P2 判不出时）→ 路径词 → 快捷方式 → ContainerCheck 布局杂项`，末尾过 `CandidateGate` 闸门。

标识只描述「这是哪一类判据」。增删层不用改任何已有标识。

| 原标识 | 现标识 | 状态 |
|---|---|---|
| R0 形态公理 | —— | 已搬进指纹库 `entries`（2026-11-04） |
| R4c 非应用兜底 | `非应用/安装缓存` | 2026-11-04 重新加回，**范围收窄**：只说安装缓存，不猜内容性质 |
| R1 卸载项 | `卸载项/精确`、`卸载项/祖先`、`卸载项/祖先+快捷方式名` | 在跑 |
| R2 AppX | `AppX/文件夹名`、`AppX/包目录`、`AppX/安装目录` | 在跑 |
| R3 exe 版本资源 | `exe/直接子exe`、`exe/同名主程序`、`exe/布局目录`、`exe/子目录卸载项`、`子目录/同族汇总`、`子目录/安装根`、`布局目录/单族`、`布局目录/对得上上级` | 在跑（2026-11-25 按来源拆细，2026-11-26 拆出三个 app 出口 + 子目录卸载项佐证） |
| R4-0 卷级公理 | —— | 已搬进指纹库 `entries` |
| R4a 系统目录 | —— | 已搬进指纹库 `entries` |
| R4b 容器 | `容器/P1汇总`、`容器/P2汇总` | 在跑，conf **按子目录达标情况给**（92 / 90 / 85 / 76，见 §4.2） |
| R5 路径段命中既有应用 | `路径词/同名应用` | 在跑 |
| R6 快捷方式 | `快捷方式/主入口`、`快捷方式/与目录同名`、`快捷方式/公共前缀` | 在跑 |

**2026-11-25 补：跨区和 P2 内部的标识。** 上表只覆盖到 2026-11-04 的六层，之后新增的没记进去
（**判据与分数的单一出处是 `SPEC-derive-criteria.md`，本节只留与分层相关的部分**）：

| 判据 | 标识 | conf |
|---|---|---:|
| 卸载项记在另一个安装区（含跨盘）、抹掉安装区前缀后相对位置完全相同 | `卸载项/跨区精确` | 92 |
| 卸载项记在另一个安装区（含跨盘，同盘优先）、子目录 ≥80% 同名 → 取对侧目录的推导结论 | `跨区同构/对侧结论` | 取对侧的分（2026-11-26 改：以前是拿一条卸载项命名，固定 88） |
| 本层直接子 exe 判出主体，且直接子目录挂着**唯一**一条卸载项、两边名字吻合 | `exe/子目录卸载项` | 92 |
| 目录本身就是安装位置（P2 内部，按证据来源分） | `卸载项/目录精确`、`AppX/目录精确`、`指纹/路径命中` | 96 / 94 / 100 |
| P2 递归到子目录时，另一边有同相对位置的卸载项 | `卸载项/跨区` | 92 |
| 本层没有 exe，子目录同属一个产品族 | `子目录/同族汇总` | 取参与汇总的子目录里**最低**的分 |
| 唯一子目录是版本号 / 父名是产品主体词，这层是安装根 | `子目录/安装根` | 取那个子目录的分 |
| 布局目录（版本号 / bin 类）子树同族 | `布局目录/单族` | 取那个子目录的分 |
| 布局目录里有一族对得上上级目录名 | `布局目录/对得上上级` | 同上 |

**app 出口的分数跟着子目录走**（2026-11-26 定）：以前这三个出口一律 85，把子目录的强证据
白扔了。`…\Tencent\QQMusic` 的卸载项 `InstallLocation` 就记在子目录
`QQMusic2276.17.51.43` 上（96 分），父层却因为「落在版本号目录下面」被判 85 —— 结果它和
它的父级 `Tencent` 都卡在门外。现在按「最弱的那一环保决定」取分，QQMusic 96、Tencent 92。

**本层 exe + 子目录唯一卸载项**（2026-11-26 新增 `exe/子目录卸载项`，92）：有些目录根上只有
一个 `Uninstall.exe`，真正的产品装在子目录、卸载项也记在那里（`PF (x86)\CCBComponents` →
`…\CCBComponents\Detector`）。这时 exe 的 ProductName 和那条卸载项名是两条独立证据，
归一化后相似度 ≥0.9 就给 92，不再停在 85。**只认唯一一条**卸载项：多条说明这是厂商共用根，
「哪条代表本层」没有答案，继续按 85。

`exe/版本资源` 这个标识代码里从来没出现过 —— 实际是 `exe/直接子exe` / `exe/同名主程序` / `exe/布局目录` / `子目录/同族汇总`。
`容器/壳目录`、`容器/多产品` 是 `RuleFallback` 时代的标识，那一层 2026-11-06 删除后，容器结论统一由 P1 / P2 的汇总产出。
`非应用/布局目录`（80）没有列在上表里，它由 `Deriver` 末尾那条兜底产，过不了 nonapp 的 90 门槛。

文档里说层级时用「卸载项层 / exe 层 / 快捷方式层」这类名字，不用编号。旧文档和历史会话里的 R 编号按本表换算。

### 4.2 容器判据（2026-11-04 修订；2026-11-06 收口到 `ContainerCheck.DecideFromKids`）

**共同前提：自身不是独立产品** —— 自己就是应用的话，不管子目录是什么都不拆
（`C:\Program Files\NVIDIA Corporation` 的 InstallLocation 指向它自己）。

**判据按「子目录各自的产品」算，不同产品族 ≥2 就拆**（2026-11-04 定，用户原则：
判不准归属时，判容器比判一个错误的主体好 —— 它不会写错数字。但**这不是零成本**：
判 wide 会把整棵子树摊到待复核，而自动归档只覆盖其中一小部分，代价落在人工上，
判据要严 —— 完整口径见 `SPEC-firstscan-autoclassify.md` §FR-1 的 wide 警告）：

| 情形 | 处理 | 典型 |
|---|---|---|
| 唯一子目录，且它是产品 | **拆**（壳） | `DAUM\PotPlayer`、`Tencent` → `QQMusic` |
| 唯一子目录，但**名字是版本号** | **不拆**（父就是应用本体） | `Tencent\QQMusic` → `QQMusic2276.17.51.43` |
| 唯一子目录，但**子树里有与父目录同名的 exe** | **不拆**（父就是应用本体） | `QQMusic\…\QQMusic.exe` |
| 唯一子目录，但**父目录名是产品名的主体词** | **不拆**（父就是应用本体） | `Realtek\Audio` → 「Realtek Audio Driver」 |
| 多个子目录，产品分属**不同族** | **拆**（混装区） | `Samsung`：`RAPID` 是 Samsung RAPID Mode、`Samsung Magician` 是另一个产品 |
| 多个子目录，但产品**同族** | **不拆** | `Microsoft Visual Studio`：`2022` / `installer` / `shared` 的产品名互相包含，是一个产品的三个部件 |

**「父名是产品名的主体词」怎么算（2026-11-05 补）**：整串包含不能用 —— `Tencent` ⊂ 「Tencent QQ」
成立，照这个判会把厂商容器并成应用。厂商名基本都放最前面，所以**去掉产品名的第一个词再比**：

| 父目录 | 产品名 | 去掉首词后 | 结论 |
|---|---|---|---|
| `Audio` | Realtek Audio Driver | `audio driver` | 含 audio → 本体 |
| `Tencent` | Tencent QQ | `qq` | 不含 → 仍是厂商壳 |
| `Corsair` | Corsair iCUE | `icue` | 不含 → 仍是厂商壳 |

名字完全相等也算本体（产品名只有一个词时走这条）。

#### 容器只在前面几层（2026-11-06 定）

推导判容器加一道范围限制，超出范围一律返回 `default`（不下结论）：

| 位置 | 允许判容器 | 典型 |
|---|---|---|
| **安装区内** | 只有安装区根的**直接子目录**（相对路径只剩一段） | `Program Files\Tencent` ✅ / `Program Files\Tencent\WeChat` ❌ |
| **安装区外** | 规范化路径里反斜杠 ≤ 3 个 = 盘根下最多 3 段 | `D:\a\b` ✅ / `D:\a\b\c` ✅ / `D:\a\b\c\d` ❌ |

`Users\<user>\AppData\{Local, Local\Programs, LocalLow, Roaming}` 这四个走的是**安装区**分支
（2026-11-06 同日把它们加进 `traits.installAreas`），不是「安装区外 4 段」那条。

理由：再深的目录，子目录「分属不同产品」已经没有信息量了 —— 那一层往下基本都是同一个应用
自己的组件 / 版本 / 缓存，判成容器只会把上一层、再上一层一路带成壳。

**拦截点在最后**（2026-11-26 补）：守卫住在 `ContainerCheck.Wide()` 里，而 `KidsForm.Wide`
全项目只有这一个产生点。所以流程是「P1/P2 先把子目录全判完 → 汇总出 wide → 才被
`WideBlocker` 打回」。代价是 P2 那一层：递归已经扫完整棵子树的 exe，结论作废。
因此加了一条早停 —— **P1 判出 wide 却被拦时直接定论（待定），不再走 P2**
（`P1Resolver.TryResolve` 的 `wideBlocked`；P1 的子目录 verdict 是零 IO 证据，
拦下它的理由（数据目录名 / 层数）P2 重判一遍也一样）。实测：

```
D:\...\my_data（两个子目录各有卸载项，名字含 data）
  → 跳过：P1：目录名像数据目录 / 日期目录，不判容器      ← 没走到 P2

D:\...\a\b\c\d1（深层，两个子目录各一个产品，只有 exe 证据）
  → 跳过：P2：超出判容器的层数范围（安装区只到直接子目录、安装区外只到盘根三层）
```

`blockReason` 也分开了（2026-11-26）：「判出来但被守卫拦下」不再说成
「本层和子目录都没有可用 exe 证据」—— 后者只在真的一条证据都没有时出现。

**只管推导，不管指纹。** 指纹里的 wide 是出厂知识明确写死的
（`appdata\local\programs` 在第 5 段，但它就是容器），走 `AppMap.IsContainer`，不进这条判据。

`traits.installAreas` 同日补 4 条：`users\<user>\appdata\{local, local\programs, locallow, roaming}`。
它们是用户级安装 / 数据根，不列进来的话它们下面那层（第 5 段）会被四段门槛挡掉，只能靠指纹兜。

⚠️ **加安装区会同时扩大「安装缓存」判据**（`IsInstallCacheLeaf` 只在安装区内生效）。
`AppData\Local` 下一级有四个目录命中缓存名单：`CrashDumps` / `Package Cache` / `Packages` / `Temp`。
前三个本来就是缓存；`Packages` 是 UWP 包根，但它作为 `users\<user>\appdata\local\packages`
这条安装区的**根**，会先被 `IsInstallAreaRoot`（精确匹配，且排在缓存判据之前）判 wide 提前返回，
根本落不到缓存分支。实测重建后 nonapp 653 / scatter 564 / none 79 一个没变。

实测（C 卷，19 万行归属逐行 diff）：现有 30 个容器一个都没被这条门槛禁掉 ——
22 个安装区容器都是直接子目录，8 个 AppData 容器要么是安装区根、要么是它的直接子目录。
这条规则的效果只体现在**将来**：深层目录不会再被推导猜成容器。

#### 布局目录：不判容器，但要下钻（2026-11-05 补 / 当晚修正）

版本号、架构名（`x64` / `x86` / `arm64`）、`bin` / `lib` / `include` / `obj` / `build` / `dist`
/ `runtimes` 这类**排布层目录**，规则是「不判容器、但要看子树」：

- **不判 wide** —— 判了会把上一层、再上一层一路带成容器
  （`bin` → `10` → `Windows Kits`），用户看到的是「bin 为什么是容器」。
- **下钻汇总，但只在能得出可信名字时采用**（`ContainerCheck.DecideLayoutKids`）：
  1. 子树只有**一个产品族** → 这层就是它的安装根，判 app
     （`Program Files\Foo\bin` 里 exe 藏在 `bin\win64` 下，以前整棵归杂项，面板上就看不见了）。
  2. 多个族 → 只有当其中一族**对得上上级目录名**时才认。上级目录名 = 向上跳过连续的
     布局名后的第一个名字（`…\Foo\bin\win64` → `Foo`；`…\Windows Kits\10\bin` → `Windows Kits`）。
     对不上就判不出来。
- **本层 exe 分多族时**，按顺序试两条，都不成立才定待定：
  1. **有跟目录同名的 exe** → 那就是主程序，多族只是它自己的组件
     （`Program Files\WSL` 里 10 个 exe 分两族，但根上摆着 `wsl.exe`）。
     只认相等不认前缀 —— `Corsair` 里有 `CorsairDeviceControlService.exe`，按前缀会把厂商目录判成本体。
  2. 布局目录：挑**对得上上级目录名**的那一族。同一个产品的组件各带各的 ProductName 很常见
     （`…\Corsair Device Control Service\bin` 里 3 个 exe 分属「Corsair Device Control Service」
     和「Crash Data Uploader」），这层不挑就永远进不到子树汇总。
- **布局目录不成立主体**（2026-11-05 定）。它在子树里判出 app 也不出候选
  （`P1/P2Resolver.TryResolve` 返回 null），整棵交末尾兜底判杂项；归属往上交给最近的非布局目录。
  依据：`…\Intel\SUR\QUEENCREEK\x64` 里 4 个 exe 汇出「Intel Firmware Crashlog Extractor」，
  那只是 QUEENCREEK 的一个组件，不能让 x64 反过来占住整棵。
- **布局名子目录的结论先汇总到本层，只有名字对得上本层目录名的才采用**：
  ```
  …\Corsair Device Control Service\bin    → 名字就是本层名 → 采用
  …\QUEENCREEK\x64                        → 对不上 → 不采用，本层待定
  …\Windows Kits\10\bin                   → 10 是布局名，对不上 → 待定
  ```
  这条结论**只走 products**，不参与「子目录是容器」「唯一子目录是独立产品 → 壳」两条判断 ——
  布局目录永远不可能把父级顶成 wide。`updater` 也在这个名单里。
- 前面几层（卸载项 / 指纹 / 本层直接 exe）照常生效；都判不出来时，
  `Deriver` 末尾兜底成**杂项**（整棵封闭，进「非应用目录」桶），不再问人。

第 2 条是防瞎认的：`Windows Kits\10\bin\10.0.26100.0\x64` 里 74 个 exe 分属 17 个产品名
（主导是「Microsoft® Windows® Operating System」，48 个），没有一族叫 Windows Kits ——
所以 `…\10\bin`、`…\10` 仍然判不出来，`Windows Kits` 这条只能靠指纹。
**下钻不等于能判出来**：多族工具堆本来就回答不了「这棵子树属于谁」。

判据在 `ContainerCheck.IsLayoutLeaf`（叶子名）+ `DecideLayoutKids`（汇总），
入口统一在 `DecideFromKids`；`Deriver` 末尾那条兜底不变。

#### 跨安装区：精确同路径优先，子树结构只做兜底（2026-11-05 引入，2026-11-06 拆成两条，2026-11-26 扩到全安装区）

**① 精确同路径**（`RuleUninstall` 的最后一条，92 分，标识 `卸载项/跨区精确`）

注册表把安装位置记到了另一个安装区，抹掉安装区前缀之后相对位置完全一样：

```
本目录  C:\Program Files\Foo
卸载项  C:\Program Files (x86)\Foo

本目录  C:\Users\me\AppData\Local\Foo
卸载项  D:\Program Files\Foo
```

判据是 `InstallArea.AreaOf` + `SameRelative`（2026-11-26 从「`Canon` 相等 + 只差 `(x86)`」换过来）：

- **全安装区**：按 `traits.installAreas` 那九项判定，AppData / ProgramData / WindowsApps 都算
- **跨盘**：卷单独返回但**不参与比较**。程序装 D 盘、AppData 永远在用户那块盘，要求同盘等于把这类场景全漏掉
- **同卷同区同相对位置**排除 —— 那种情况 `LocExact` 早就命中，走不到这里
- 安装区根本身不参与（相对位置为空）
- **子目录也走这条**：P2 的 `Judge` 在 ② 之后单列一格（②.5），排在扫 exe 之前，
  标识是 `卸载项/跨区`（85）。纯数据目录自己没有卸载项也没有 exe，靠它从子目录认出来；
  放到递归之后会把整棵子树先扫一遍（`AppData\Local\Winshir\Panz` 的 WebView2 有 50+ 层）

`RuleCrossArch`（②）**没有跟着松**，仍然只认 `PF ↔ PF (x86)`：它拿一条卸载项命名整棵子树，
80% 子目录同名的约束兜不住 AppData ↔ Program Files 这种跨角色匹配。两条判据的「跨区」语义
从此不一致，这是有意的，别为了「统一」把 ② 也放开。

同一条路径在另一个区里存不存在，**不判断**（2026-11-06 定）—— 加了那条会变成
「一边认、一边不认」：

```
PF\Intel        不认（因为 PF (x86)\Intel 存在）→ 判不出来
PF (x86)\Intel  认（精确命中）                  → 蓝牙
```

同一个厂商根在两个安装区里得出两种答案。宁可两边错得一样，也不要一边对一边错。

代价要说清楚：`PF (x86)\Intel` 的卸载项「英特尔(R) 无线 Bluetooth(R)」把 InstallLocation
登记成了厂商根，而那条路径下有 Bluetooth / Driver and Support Assistant / Management Engine
三个产品 —— 现在两个 Intel 目录都被判成蓝牙。这是**相信注册表**的直接后果；要改得先改
「精确命中是权威」这条口径。

**② 子树结构一致**（`RuleCrossArch`，标识 `跨区同构/对侧结论`，分数取对侧，跑在 P2 之后）

比的是「两边的子目录集合至少 80% 相同」，不看路径是否相等，所以能覆盖安装位置落在
本目录子目录里的情况（`PF\CCBComponents` ↔ `PF (x86)\CCBComponents\Detector`）。

**跨盘也算，但同盘优先**（2026-11-26 用户定）：比较时去掉盘符
（`InstallArea.CanonNoVolume`），所以 `D:\Program Files\Foo` 与
`C:\Program Files (x86)\Foo` 能对上 —— 程序装 D 盘、组件登记在 C 盘是常态。
遍历分两趟：先只认同盘，找不到才放开跨盘。否则「同盘真镜像」和「另一块盘上的同名目录」
同时满足时，谁先被枚举到就决定了结论。跨盘暂不做额外的重合度收紧。

**命中之后不做命名，而是把对侧那棵目录完整跑一遍前置层，结论和分数整条搬过来**
（`Deriver.DerivePeer`：数据目录 / P1 / 卸载项 / AppX / P2；不到快捷方式和布局杂项）。
2026-11-26 改成这一版之前，是「拿一条**子集**卸载项命名整棵子树」：

```
PF\Tencent        = QQ / Weixin / QQMusic       厂商容器
PF (x86)\Tencent  = QQ / Weixin / QQMusic       结构完全一致
```

那种写法会在早跑时得出「Tencent 是 QQ」。现在两侧结构一致只说明「可以借用对侧结论」，
对侧判成容器这边也判容器。

**仍然要放在 P2 之后**：对侧也可能是个容器，等 P2 先判完再借；早跑等于拿一侧的 app 结论
覆盖另一侧的容器判定。对侧自己也判不出来时（`DerivePeer` 返回 null）本目录不硬凑，
继续往后面的层走（路径词 / 快捷方式 / 布局杂项）。

现在的调用点：`Deriver` 里 P2 返回「判不出来」之后，且 **P2 不是「多产品 / 混装」结论**
时才试（`P2Resolver` 的 `multiProduct`）。

两道门：**两侧必须跨区**（这里仍只认 `PF` ↔ `PF (x86)`，不跟 ① 的新口径走；
盘符不参与比较，跨盘也算，但同盘优先；同区里
`InstallLocation` 经常就是这一层的子目录，拿父目录规范化后跟本目录比，比的是自己 ——
实测误伤 `PF (x86)\Samsung`、`Realtek`、`NVIDIA Corporation`、`Microsoft Visual Studio`）；
**子目录至少 80% 对得上**
（只比路径会把 `PF\Intel` 判成蓝牙 —— 两处装的是完全不同的东西：64 位 SUR / WiFi /
TelemetryAgent，32 位蓝牙 / 管理引擎）。

实测（无指纹）：CCB 仍然 88 分命中；`PF\Tencent` → 容器（QQ / 微信两族）；
`PF (x86)\Samsung` → 容器；`PF (x86)\NVIDIA Corporation` → 判不出来。

`InstallArea.Canon` 里必须先把 `/` 换成 `\` —— 扫描写库的路径可能是正斜杠，
证据里的 `InstallLocation` 是注册表原样的反斜杠，不统一两边永远比不相等。

#### 容器判据只有一张表（2026-11-05 收口）

「子目录是容器 → 父是容器」「多个产品族 → 混装区」「唯一子目录是产品 → 壳 / 或本体」
这三条以前在 `P1Resolver.Judge`、`P2Resolver.Judge`、`ContainerCheck.ShouldSplit`
里各写一遍，改判据要改三处，漏一处就出现「同一个目录，P1 说壳、P2 说本体」。

现在统一在 `ContainerCheck.DecideFromKids(路径, 子目录判定[], 单产品是否算壳, 同名exe回调)`：
调用方只负责把自己的子目录判成 `KidVerdict(路径, 形态, 名字)`，汇总规则全在这里。

| 调用方 | 能不能读盘 | `singleProductIsShell` |
|---|---|---|
| `P1Resolver.Judge` | 不能（零 IO） | false —— 看不出本体在不在这一层，交 P2 |
| `P2Resolver.Judge` | 能（本层 exe） | true |
| `ContainerCheck.ShouldSplit`（兜底层） | 能（`probe`，子目录 ≤4 才扫） | true |

布局目录也在这张表里，只是走另一支：命中 `IsLayoutLeaf` 就转 `DecideLayoutKids`，
不判容器、按「单族 / 对得上上级」决定要不要认成 app。




**产品名必须先按「互相包含」归族**，否则 VS 会被拆成三个：

```
visualstudio / microsoftvisualstudio / visualstudiosetup   → 1 族，不拆
samsungmagician / samsungrapidmode                         → 2 族，拆
```

#### P2 判不出来就停，不让兜底再猜（2026-11-06 补）

容器层兜底（`RuleFallback`）用 `probe.Probe` 直接问「子目录是不是独立产品」，而 P2 用的是
完整判定（扫本层 exe + 递归子目录 + 布局过滤）。两套判法会给出两个答案：

```
SUR            → 容器「混装区，2 个直接子目录是独立产品」
  └ QUEENCREEK → 待定（P2 递归后没有任何结论）
```

P2 是唯一既扫过 exe 又递归过子目录的一层，它说「没有可用证据」就是没有 ——
`P2Resolver.TryResolve` 的 default 分支设 `stop`，Deriver 不再往下走兜底。
布局目录除外（要继续走到末尾那条「布局目录 → 杂项」）。

#### 数据目录 / 日期目录不判容器（2026-11-06 补）

目录名里带 **data / files / msg / cache / logs / storage / downloads / backup / temp /
records / sessions** 这些词时，不判 wide。这类层是应用的数据根，
子目录是不同年份、不同账号的数据，不是「各自独立的产品」。

```
D:\xwechat_files         → 不判容器（待定）
D:\Tencent Files         → 不判容器（待定）
D:\Games / D:\Develop    → 照常判容器（不含数据词）
```

**日期目录同理**（`IsDateDirName`）：按时间切的桶，子目录是同一个东西的不同时间点。

```
C:\Users\me\WorkBuddy\<session>   → 不判容器（待定）
C:\Users\me\WorkBuddy                       → 不再因为「子目录是容器」被判容器（待定）
2026-10-19 / 2026.10.19 / 20261019 / 2026-1-5 / 20261019_203735  → 都算日期目录
1.2.3 / 22.22.2-6 / v2.0.1 / 2022 / x64     → 不算（版本号在 1990–2100 的年校验上被挡掉）
```

只挡 wide，**不挡 app**：日期目录里确实只有一个产品、名字也对得上时，该归还是归。
这点和布局目录不同 —— 布局目录连主体都不成立。

三条判 wide 的出口（子目录是容器、多个产品族、唯一子目录是产品 → 壳）统一走
`ContainerCheck.Wide()`，两个过滤都只写在这一处。

**三条出口的人工代价差一个数量级，但分数不按出口给 —— 按「子目录的达标情况」给**
（2026-11-26 用户定，`ContainerCheck.WideScore`）：

| 子目录情况 | 分数 | 常量 | 含义 |
|---|---:|---|---|
| 全部达到 `Confidence.AutoArchive`（90） | **92** | `ContainerAllCovered` | 判 wide 后一条都浮不出来，人工 = 0 |
| ≥3 个子目录，只有 1 个不达标且它不是容器 | **90** | `ContainerOneGap` | 代价恰好 1 条人工，比例够小 |
| 其余情形（不达标的全不是容器） | **85** | `ContainerGap` | 比例说不清，留待复核 |
| 不达标的子目录里有容器 | **76** | `ContainerChained` | 它会继续往下摊，放大最厉害 |

判据只有一条：**「判完之后浮出来的子目录，自己能不能落盘」**。能落盘 = 它不占人工。
所以不看出口名字，只看 `kids[].Confidence`。

几个直接结果：

- **壳**：`kids.Count == 1`，那个子目录 96 → 92；靠 exe 认出来 → 安装区内 90（→ 92）、区外 85（→ 85）。
  `PF\CPUID`（kid 是卸载项精确 96）→ 92；`PF (x86)\MSI`（kid 靠 exe、在安装区内）→ 92。
- **混装区**：`PF\Tencent`（QQNT 96 / Weixin 96）→ 92；
  `PF (x86)\Realtek`：kids=2，只要有一个不达标就落到 85（「≥3 个子目录」那档不适用）。
- **链式传染**：子目录容器自己 92 → 父级 92（整条链都能自动落盘，代价确实是 0）；
  子目录容器 85 → 父级 76（它自己还要往下摊）。

**子目录的分数怎么来的**：`KidVerdict.Confidence`，由 P1/P2 递归时各自填。
P1 走 `probe`（卸载项 96 / AppX 94 / 指纹 100）；P2 再加跨区 92、exe 90（安装区内）/ 85（区外）。
⚠️ **P2 的 `Judge` 没有「卸载项/祖先」（90）这条** —— 那是顶层候选才有的分支，
所以子目录拿不到 90 的祖先档，只能靠 exe 的安装区内档拿 90，或者 0（判不出）。

**判错概率**是另一个维度：按概率排，壳最高（`Realtek\Audio`、`QQMusic\版本号`
这些例外都是为它打的补丁），由 `LooksLikeProductRoot` 的三道例外兜，跟门槛和分数都无关。

**`Common Files` 这类就让它待定**（2026-11-06 定）：`Program Files (x86)\Common Files` 名字里带
`files`，被这条过滤器挡下、不出结论。它是共享组件容器没错，但「名字里带 files 却是容器」
这种反例交给**指纹库**（wide 条目）确认，不在推导里加按父路径开的口子 —— 例外条件只按名字，
一旦开口就得为每个反例再开一个。

**切词要带上 `_` 和 `-`**：`xwechat_files` 归一化后仍是一整个词，只按空格切的话
`files` 匹配不到。

`Program Files` / `ProgramData` 不受影响 —— 它们走「安装区根」那条（P1 第一步直接判 wide），
根本不进这里。已经落库的规则也不受影响：规则优先于推导。

#### 判壳之前先看「子目录名与产品名对得上」（2026-11-06 补）

**「唯一子目录是产品」的口径**（2026-11-26 收紧）：必须是**这层真的只有一个子目录**，
且它是独立产品。有兄弟目录就不判 —— 哪怕兄弟全都判不出（`PF\CCBComponents` 四个子目录里
只有 `Detector` 认得出），那种目录交给跨区同构层：拿对侧同名目录的推导结论（**不是**拿一条卸载项命名整棵）。

代价要知道：大量中间容器正是靠「一个子目录认得出 + 其余判不出」撑起来的
（`Steam\steamapps\common`、`D:\Games` 都这样）。收紧后它们一路塌回待复核 ——
`common` 判不出，`steamapps` 就没东西可汇总，`Steam`、`D:\Games` 跟着塌。
2026-11-26 用户看过这个代价后拍板接受。

唯一子目录是独立产品时，判 wide 等于断言「本体就在下面那个目录里」。这个断言只有在
**子目录确实属于那个产品**时才成立 —— 用名字相似度卡一道：

```
DAUM\PotPlayer    PotPlayer vs PotPlayer   → 1.00  → 壳（wide）
Foo\Bar           Bar vs 7-Zip             → 0     → 判不出来，留待复核
```

`NameKey.Similarity`（与既有应用匹配同一个函数，阈值 0.70）判归一化后的键。
对不上的不判 wide，交回「判不出来」—— 宁可让人确认，也不替人猜「这是个壳」。

**跨书写系统时不比**（2026-11-06 补，`DifferentScript`）：一边中文、一边全拉丁时，
字符相似度没有参考价值 —— 这种「对不上」是翻译，不是「不相干」：

```
Tencent\QQMusic   QQMusic vs「QQ音乐」→ 0.22（只碰巧对上 qq 两个字母）→ 判壳 ✓
Tencent\Weixin    Weixin  vs「微信」  → 0
Foo\Bar           Bar vs Prd（都是拉丁）                              → 判不出来
```

#### 判壳之前：父目录才是本体（2026-11-26 加）

唯一子目录是产品、且不是版本号 / 布局目录之后，再看一眼**子目录里装的是谁**。
比的是**一组名字**：exe 的产品名（没有就取公司名）+ 本层 exe 文件名。

**比之前先剥掉不携带身份的部分**（`ContainerCheck.KeyOf`）：归一化之后，再去掉版本号碎片
和 `setup / start / install / installer / update / updater / launcher / bootstrap / helper / web` 这些词缀。

```
youku-app-updater            → youku-app
youkuclient_setup_9.5.3.1001 → youkuclient
pending                      → pending
```

不剥这一步，「共享品牌词」永远判不出来：`youku-app-updater` 与 `youkuclient_setup_9.5.3.1001`
的整名相似度只有 0.23，品牌词之外的部分（updater / setup / 版本号）全是噪声。

然后用**最长公共连续子串**（`ContainerCheck.LongestRun`，不是相似度）量三步：

| 步 | 比较 | 要求 |
|---|---|---|
| ① | 子目录名 ↔ 名字 | 连续命中 ≤ 2 → 基本无关 |
| ② | 父目录名 ↔ 名字 | 连续命中 ≥ 5（共享品牌词），或整名相似度 ≥ 0.8（`Foo Suite` ↔ `Foo`） |
| ③ | 父目录名 ↔ 子目录名 | 连续命中 ≤ 2 → 父子也无关 |

```
AppData\Local\youku-app-updater\pending   里面一个 youkuclient_setup_9.5.3.1001.exe
 ① pending      ↔ youkuclient → 连续命中 1  → 无关
 ② youku-app    ↔ youkuclient → 连续命中 5  → 同一品牌
 ③ youku-app    ↔ pending     → 连续命中 1  → 父子也无关
 → 子目录只是中间布局目录，父目录才是本体 → app「优酷」，不判壳
```

三步全过才判 app（标识 `子目录/父目录是本体`）。第 ③ 步是保险：子目录名要是跟父目录名
连续命中一长段（`PendingQueue\pending` = 7），这层是自解释结构，说不清是布局目录还是兄弟产品。

**剥完为空的名字按「不携带身份信息」处理**（2026-11-26 用户定）—— 整个名字都是词缀时
（`setup` / `installer`）返回空串，不拿它当身份键：

| 谁为空 | 处理 |
|---|---|
| exe 名 / 产品名 | 这个名字没法比，跳过，看下一个 |
| 父目录名 | 整条判据退出 —— 父目录自己都没有身份，无从判它是本体 |
| 子目录名 | 跳过 ① 和 ③，只比「父目录 ↔ exe 名」，够了就判 app |

子目录名为空跳过 ①③ 的理由：`setup` 这种名字本身就是布局目录，不存在「子目录才是本体」
的可能。实测 `youku-b\setup` 与 `youku-a\pending` 结论完全一致（app「优酷」85），
而 `other-vendor\setup`（父名不共享品牌）和 `setup\pending`（父键空）都判 wide。

**为什么必须把 exe 文件名也算进来**（2026-11-26 用户定）：更新器 / 安装包目录里那个 exe 的
ProductName 常是中文商品名（「优酷」），跟拉丁目录名一个字都对不上；文件名 `youkuclient_…`
反而留着品牌词，是唯一能把父子串起来的证据。只比产品名时这条目录会判成 wide。

**两条守卫挡「共享厂家名就当本体」**：

- **父目录名整段出现在名字里** → 厂商根，不是某一款产品的安装根。`PF\NVIDIA Corporation`
  归一化后就是 `nvidia`、`PF\Adobe` 就是 `adobe`，它们被自己下面的 exe 命中时不能算本体。
- 连 5 个字符都不到的共同段是巧合 —— `foo-suite` ↔ `foobar` 只有 `foo` 三个字符。

实测（临时目录 + 最小库，D 盘区外 85 / C 盘区内 90，exe 用真实的 `youkuclient_setup_9.5.3.1001.exe`）：

```
C:\...\Local\youku-app-updater\pending  → app「优酷」90  子目录/父目录是本体
D:\tmp\youku-app-updater\pending        → app「优酷」85  同上（区外档）
youku\pending                           → wide（父名就是品牌词，按厂商根处理）
Other Vendor\pending                    → wide（无连续命中）
PendingQueue\pending                    → wide（父子连续命中 7，第 ③ 步拦下）
Panz Suite\xyz                          → app「Panz」85（整名相似度 0.9 那条没退化）
```
数据来自 P2 扫过的子目录 exe（`ContainerCheck.KidNamesOf`）；**P1 不读盘，这道判据不生效**，
只影响 P2 那条链。跨书写系统不比（同上面的口径）：中文产品名配拉丁目录名时不触发。

不加这一条，所有本地化命名（QQ音乐 / 微信 / 网易云音乐）的单产品父目录都会卡在待复核。
实测（同一份库副本，改前改后逐条对比）：待复核 27 条不变，只有
`PF (x86)\Tencent` 从「待定」变成「容器 / 子目录 QQMusic 是壳」，归属 0 差异。

#### 版本目录不是壳（2026-11-04 补）

`C:\Program Files (x86)\Tencent\QQMusic` 下只有 `QQMusic2276.17.51.43`，exe 全在里面，
父子扫出来完全一样（`Product=QQ音乐`）。而卸载项 `QQ音乐` 的 `InstallLocation` 指的是**那个子目录**，
不是父目录 —— 所以 `IsProduct(父, allowExe:false)` 查不到，按「唯一子目录是产品 → 壳」判成了容器，
用户看到「QQMusic ← 容器 / 未归入任何应用」。

补一条：**子目录名是版本号时，父目录不是壳，是应用自己的安装根。**

| 判定 | 例子 |
|---|---|
| 父名 + 数字开头 | `QQMusic` + `2276.17.51.43`、`vim` + `92`、`d3d` + `11` |
| 本身是版本号（可带 `ver`/`v`/`build` 前缀，至少两段数字） | `Ver2276.17.51.43`、`1.2.3`、`v2.0.1`、`22.22.2-6` |

第二条是补第一条的漏：子目录不带应用名（`Ver2276...`）时，光靠「父名 + 版本」会漏掉。
反例 `PotPlayer` / `Corsair Device Control Service` 不是版本号，仍然按壳判 wide。

**第二条判据：子树里有与父目录同名的 exe。** `QQMusic` 下有 `QQMusic.exe` —— 目录名和入口 exe
同名，说明它就是应用本体的安装根。这条比版本号更通用，不依赖目录怎么命名。

- 只认**相等**，不认前缀：`Corsair` 里有 `CorsairDeviceControlService.exe`，按前缀会把它判成本体
  （应用名变成「Corsair Device Control Service」，不对）。
- `DAUM` 里只有 `PotPlayer64.exe`，没有 `DAUM.exe` → 仍是壳。
- 实现：`ExeScanner` 扫描时顺手记下 exe 文件名（去扩展名，最多 64 个），
  `ExeMetadata.ExeNames`，不额外读盘。

两条判据并存：版本号那条兜「exe 不按应用名命名」的情况（`Ver1.2.3\app.exe`），
同名那条兜「子目录名看不出是版本」的情况（`SomeFolder\MyApp.exe`）。

全机统计：只有 1 个子目录、且子目录名命中的，共 4 个，其中 3 个在应用内部（永远不会成为待复核）。

⚠️ **必须按子目录归族，不能把整棵扫一遍数产品。** 先试过在 exe 层对整棵的
`meta.Groups` 直接数族，误伤两台：

- `WSL` 里混着一个 `Microsoft® Remote Desktop` 的 exe → 误判 2 族
- `Windows Defender ATP` 里混着系统组件的 Product 名 → 误判 2 族

整棵扫会把子目录里的杂项一起算进来。

**`WindowsApps` 靠「多族」判据兜住**：72 个子目录里 44 个是产品、28 个是框架包
（`Component=true`），产品族远多于 2 个 → 判 wide。漏判会把整个 UWP 安装区归成一个应用。
（实测它因 ACL 保护列不出子目录，走的是指纹库里那条 `program files\windowsapps` → wide，
多族判据是双保险。）

⚠️ **必须按子目录归族，不能把整棵扫一遍数产品。** 先试过在 exe 层对整棵的
`meta.Groups` 直接数族，误伤两台：

- `WSL` 里混着一个 `Microsoft® Remote Desktop` 的 exe → 误判 2 族
- `Windows Defender ATP` 里混着系统组件的 Product 名 → 误判 2 族

整棵扫会把子目录里的杂项一起算进来。

**为什么要留判据 2**：`WindowsApps` 下 28 个框架包是 `Component=true`，不满足「全是产品」。
漏判会把整个 UWP 安装区归成一个应用。判据 2 兜住它。
（实测时它因 ACL 保护列不出子目录，走的是指纹库里那条 `program files\windowsapps` → wide；
判据 2 是双保险。）

#### 「是不是独立产品」只有一个判定入口：`ProductProbe`

原先容器判据只查卸载项表和 AppX 表（`ContainerCheck.IsProduct`），而 exe 层另有一套判断。
同一个事实两处判、两种答案，代价是真实的：

> `C:\Program Files (x86)\Tencent` 下只有 `qqmusic`，**它不在卸载项表里**。
> 容器判据认为「不是产品」（判据 1、2 都不满足），exe 层却读到 `Product=QQ音乐`（是产品）。
> 结果父目录判不成 wide，整层被 exe 层抢去，命名成「QQ音乐」—— 用户看到
> 「QQ音乐 ← C:\Program Files (x86)\Tencent」，路径是厂商名不是产品名。

现在三层合一，从免费到昂贵：

| 层 | 判据 | 成本 | 覆盖 |
|---|---|---|---|
| L1 | 卸载项 / AppX 字典 | O(1) | 已安装软件 |
| L2 | 指纹库条目（`AppMap.Match` 认出应用名就算） | O(1) | 出厂知识 |
| L3 | exe 版本资源 | 扫子树 | 卸载项没登记的产品 |

**L3 限流：子目录 ≤ 4 才做 exe 探测。**

成本模型是「对**每个子目录**扫一次 exe」。本机 58 条待复核里子目录 ≤3 的占 65%，
全扫约 243 次、超 `ExeScanBudget` 上限，所以必须有个界。

定在 4（`ProductProbe.ExeProbeMaxKids = 4`）：覆盖本机所有「需要按子目录判族」的目录 ——
`Samsung`(2) / `Microsoft Visual Studio`(3) / `WSL`(3)；同时避开子目录多、但靠卸载项就够的
`Program Files`(28) / `WindowsApps`(72)。

**不要靠收紧这个数字来防误拆。** 中间一度收到 1，结果是 `Samsung` 判不出 wide
（用户报的问题）—— 防误拆的是「同族保护」，不是这个数字。

`ExeScanBudget` 之后改成按条数算：`max(200, 条数 × 3)`（kids≤4 让 L3 消耗从 ~21 次涨到 ~65 次；
再往后的实测发现固定 200 在数据目录扎堆的轮次里不够，见 `SPEC-firstscan-autoclassify.md` §9.5）。
实测全量 60 条 pending 1.2 s（改前 1.0 s）。

**`--no-fingerprint` 不关 traits。** 它关的是「出厂条目」的匹配，不是推导的算法参数。
`installAreas` / `cacheLeafKeys` / `systemPrefixes` 是判据输入，走 `Fingerprints.SharedTraits`
单独加载（`FingerprintDb.LoadTraits`，只解析 traits 段不建条目索引）。
两者放同一个文件只是省一个文件，语义上是两回事。

#### 缓存必须跨轮，不能每次 `Deriver.Run` 新建

判定结果存在 `DeriveCache` 里，**由调用方持有、跨轮复用**。这不是可选的优化，是设计前提：

> 第 N 轮容器判据扫的是「待复核目录的**子目录**」，而那些子目录正是第 N+1 轮要判的目录本身。

``` 
第 1 轮：判 C:\Program Files (x86)\Tencent 是不是容器
        → 扫 Tencent\QQMusic 的 exe → 记下 [QQMusic → QQ音乐]
第 2 轮：Tencent 判 wide，QQMusic 浮上来成为 pending
        → 要它的 exe 元数据 → 命中缓存，0 次扫描、0 预算
```

⚠️ **曾经写成「每次 `Run` 新建一份」**，那样单轮内命中率几乎是 0 ——
exe 层扫的是目录自己、容器判据扫的是它的子目录，两批路径不重合。
当时的 A/B 是 0 差异，却误以为「缓存省了预算」，实际什么都没省。

**实测（本机真实分层）**：

| 例子 | 第 1 轮扫描 | 第 2 轮冷 | 第 2 轮共享缓存 |
|---|---:|---:|---:|
| `program files (x86)\samsung`（2 个子目录） | 1 | 3 | **0** |
| `program files\tencent`（2 个子目录） | 0 | 0 | 0 |

- **Samsung**：`RAPID` 和 `Samsung Magician` 两个子目录，只有 `RAPID` 要靠 exe 才认得出（扫 1 次）；
  `Magician` 卸载项直接命中。第 2 轮判这两个子目录，冷缓存要 3 次（`RAPID` 自己 + 它下面 2 个子目录），
  共享缓存 **0 次** —— 缓存里 `RAPID 是产品` 这一条不但省了它自己的扫描，
  还让 `ShouldSplit` 在第一句就返回，**连它的子目录都不用探**。一条缓存省 3 次。
- **Tencent**：两个子目录都在卸载项表里，第 1 轮一次扫描都没有，也就没有缓存条目 ——
  第 2 轮本来就不用扫。不是缓存不生效，是这里不需要。

**所以「命中几次」= wide 父目录下「第 1 轮必须扫 exe 才判得出」的子目录数。**
本机这批里大多是卸载项能直接判的，所以只有 Samsung 那 1 条；换成三个都要靠 exe 认的厂商
（`qq` / `weixin` / `qqmusic` 那类），第一轮扫 3 次、第二轮就命中 3 条。

⚠️ **之前拿「96 → 69」当证据，那个数偏乐观。** 它假设「所有父目录的子目录都进下一轮」，
但真实规则是：**只有父目录被判 wide，它的子目录才浮出来**；判 app 的子目录根本不出现。
本机 60 条里 26 条 app、1 条 nonapp、3 条 wide，所以下一轮只有 3 条，不是 65 条。

⚠️ 缓存**只跨轮、不跨会话**。规则表 / 证据索引 / 指纹库变了就必须换新实例。
⚠️ `ExeScanBudget` **不跟着跨轮**，每轮新建，上限按本轮条数算（`max(200, 条数 × 3)`）。
缓存命中不扣预算。详见 `SPEC-firstscan-autoclassify.md` §9.5。

#### 只有一个缓存，只存证据，不存判断

`DeriveCache` 里只有一张表：**路径 → exe 扫描结果**（`ExeMetadata`）。
「这个目录是不是产品」「叫什么名字」都从它当场算出来（几行字符串处理），
**不另存一份结论**。

> 曾经存过两份：一份「路径 → 是不是产品」的判定，一份扫描结果。
> 那是同一个事实记两遍 —— 判断能从证据推出来，存两份迟早不一致；
> 而且否定（「不是产品」）根本不能当知识：它只表示「这一刻按这个深度没找到」，
> 依赖调用方给的 `allowExe`，存下来就是一层会过期的判断。

**存全部扫过的目录，不分产品与否。** 因为对非产品目录，下一轮还要判「是不是容器」——
那得看它子目录里的 exe，不缓存就得重扫。

具体例子（`…\AppData\Local\Programs`，4 个子目录：`common` 非产品，`vs code` / `quark` /
`workbuddy` 是产品 → 判据 2 命中，wide）：

| | 扫描次数 |
|---|---:|
| 第 1 轮判 `Programs`（wide） | 1（就是 `common`） |
| 第 2 轮判 `common` · 冷 | 3（它自己 + 2 个子目录） |
| 第 2 轮判 `common` · 共享缓存 | **2** |

`common` 不是产品，但它的扫描结果第 2 轮照样要用 —— 这就是缓存不区分产品与否的原因。

⚠️ `allowExe` 的语义（2026-11-19 收窄）：**false = 完全不看 exe，连缓存都不看**；
true = 缓存优先、没有才扫盘。

原来写的是「false 只管要不要产生新 I/O，缓存里有就照用」，理由是「读缓存不是 I/O」。
实际后果是「本层有没有 exe 证据」取决于跑过几轮、批量还是单条 —— 预热扫过 pending 自己之后，
P2 的 ② 会直接拿到 exe 结论并 `return`，③ 的多族守卫根本跑不到。
实测：`F:\Download` 本层 13 个 exe 分属 12 个产品族，被判成「《尼尔：机械生命》天邈汉化补丁」，
而正确结论是「待定」。

现在 exe 证据只有一个出口 —— P2 的 ③，走 `ProductProbe.MetadataCached`
（缓存优先、未命中扫一次并写回、**不扣预算**）。缓存的价值没有丢：
预热写的 pending 自己、上一轮 ③ 写的子目录，都会被下一层的 ③ 直接命中。

**预热按目录分别存，不汇总到父目录。** `ExeScanner.ScanPerDirectory` 一次遍历三层
（目录数上限 256），但每个目录各存各的**本层** exe。用 `Scan(path, 3)` 那种
「三层汇总成根目录一份」会让 `D:\Portable\Autoruns\autoruns.exe` 变成 `D:\Portable`
自己的 exe —— 四个便携软件的容器被判成「主体 Sysinternals autoruns」（2026-11-16 踩过，
当时把深度压到 1 压住症状，2026-11-19 才修根因）。

实测（合并成单缓存前后）：全量候选数、扫描次数、逐条结论全部一致
（唯一差异是 `C:\$recycle.bin` 的应用名，回收站里 exe 随使用变化，既有现象）。

**判据本体在 `ContainerCheck.ShouldSplit`，exe 层 / 快捷方式层的门禁（`LooksContainer`）
与容器层共用同一份**，不会出现「门禁放行、容器层判容器」的分叉；
`KidProducts`（容器层给候选命名用）也走同一个 probe，避免「判容器时算了、命名时又没算」。

**连带修正出厂基线**：规则表当时把 4 条厂商壳判成了 app（`program files\cpuid` / `daum` /
`nefarius software solutions` / `netease`），生成脚本里列了 `VENDOR_SHELLS` 强制改判 wide。
不改的话新用户会直接命中旧条目，推导改动等于没做。

### 4.3 命名优先级：快捷方式 > 卸载项

主体名取哪个，**按用户在系统里看到的名字算**，不是按厂家写在注册表里的名字：

```
开始菜单 / 任务栏 / 桌面快捷方式名（且与目录名对得上）  >  卸载项 DisplayName  >  exe Product  >  目录名
```

`C:\Program Files\Sunshine` 的卸载项 DisplayName 是
「Foundation Sunshine Game Streaming Server v2026.1011.150654.杂鱼」，
而快捷方式就叫「Sunshine」—— 后者才是用户认的名字。

**只认与目录名对得上的那条快捷方式，不做「取最短」之类兜底。**
`Program Files\Git` 下有「Git Bash」/「Git CMD」/「Git GUI」三条，都对不上目录，
按最短会挑出「Git CMD」把应用改名（实测踩到）。对不上就退回 DisplayName。

匹配顺序：快捷方式名 == 目录名 → 快捷方式的 AltName（登记的短别名，`PotPlayer 64 bit` → `PotPlayer`）== 目录名。
都不到就返回空、走 DisplayName。

实测（本机 60 条待复核）：

| 目录 | 改前 | 改后 |
|---|---|---|
| `Program Files\Sunshine` | Foundation Sunshine Game Streaming Server v2026.… | **Sunshine** |
| `Program Files\DAUM\PotPlayer` | PotPlayer-64 bit | PotPlayer 64 bit |
| `Program Files\CPUID\CPU-Z MSI` | CPUID CPU-Z MSI | CPU-Z MSI |
| `Program Files\Git` | Git | Git（三条快捷方式都对不上，不变） |

⚠️ 快捷方式采集现在包括：机器级/用户级开始菜单、任务栏、**机器级/用户级桌面**。
桌面那条是 2026-11-04 补的 —— 用户认的常常是桌面上的名字。本机桌面没有 .lnk，所以条数没变。

### 4.4 类别判定：应用已有归属就跟它走（2026-11-04）

`CategoryResolver` 原来只按名字猜（关键词表 → 路径关键词 → 其他）。问题在这一步：
**猜出来的类别跟这个应用已被规则固定的类别不一致时，`CandidateGate` 判 `E_CAT_CONFLICT`，整条候选被丢掉。**
后果不是「类别不对」，而是**目录留在待复核、界面显示「待定」、note 全空**——完全看不出原因。

实测（2026-11-04，`C:\Program Files\Microsoft OneDrive`，559 MB）：

| 步骤 | 结果 |
|---|---|
| exe 层 | `Product=Microsoft OneDrive / Company=Microsoft Corporation`，3 个 exe、名称重叠 → 按判据 conf 95 |
| 关键词表 | onedrive 归到组「**云同步占位**」，而类别表里叫「**云盘与同步**」→ 不在类别表 → 退化成「其他」 |
| Gate | 库里 `C:\OneDriveTemp` 那条规则早把 OneDrive 固定在「云盘与同步」→ 与「其他」冲突 → 候选丢弃 |
| 用户看到 | 待定 · 未归入任何应用 |

三处一起改：

1. **数据**：组名改成「云盘与同步」，`fingerprints.json` 的 `appCategoryRules` 与 `CategoryTable.PathRules` **两处都要改**。
   类别名改过一次（「云同步占位」→「云盘与同步」），漏改的只有这两处 —— 一处让 OneDrive 判不出，
   另一处让 `\onedrive\` 路径恒返回一个不存在的类别。
2. **代码**：`CategoryResolver.Resolve` 加 `pinned` 参数，调用方传 `map.CategoryOfApp(应用名)`。
   **有值就用它，不再猜**；类别表里已经没有这个名字（用户删过类别）时才退回猜。
3. **守卫**：`FingerprintDb` 加载时校验 `appCategoryRules` 每个类别组名 ∈ 内置类别，对不上的记 `RuleWarnings` ——
   启动写日志、`panzcli derive` 打出来。**不抛异常**：一个字拼错不该让整个扫描失败。

判据一句话：**「同一应用只能有一个类别」既然是硬约束，那类别来源就必须先问「这个应用已有类别是什么」，
而不是先问「这个名字像什么」。**

### 4.5 一个顺带修掉的分裂

原先 `Deriver` 的 R0 只处理 `Kind == "wide"` 的公理，app 类的（`c:\windows`、卷影副本）**落到 `RuleFallback` 里同名数据再判一次**，就为了拿 conf 85 而不是 92。

那是同一份 `VolumeAxioms.Table` 被两处读、两种置信度。数据化后每条条目自带 `s`，这个分裂自然消失。

### 4.6 exe 层不再排除 Microsoft（2026-11-04）

原判据：`strongEnough = (ExeRead ≥ 2 && 公司非空 && **公司不是 Microsoft**) || 名称重叠`。

那句「公司不是 Microsoft」是为了挡 `C:\Windows` —— 那下面每个 exe 都是
`Company=Microsoft Corporation / Product=Microsoft® Windows® Operating System`，
不挡就会把整棵系统树判成一个假应用。

**但挡得太粗**：`Program Files\Windows Defender`（12 个 exe）、`Windows Media Player`（8 个）
都是 Windows 自带组件，被一起挡掉，只能靠指纹兜。

现在只保留「系统路径」这一道（`traits.systemPrefixes` = `windows` / `programdata\microsoft`）：
`C:\Windows` 全树在进 exe 层**之前**就返回了，公司那道门删掉。

| | 改前 | 改后 |
|---|---|---|
| `Program Files\Windows Defender` | 待定（证据太弱） | Windows 系统组件 / 系统组件 / 85 |
| `Program Files\Windows Media Player` | 待定（证据太弱） | Windows 系统组件 / 系统组件 / 85 |
| `Program Files\Windows Photo Viewer` | 待定 | 待定（只有 1 个 exe，`ExeRead ≥ 2` 那条没放开） |

**名字**：产品名归一化后是 `windows operating system`，别名表加了一条 `→ Windows 系统组件`，
判出来不会叫「Microsoft® Windows® Operating System」。

⚠️ **代价**（本机实测，`--no-fingerprint`）：`Program Files\Common Files`（2 个 exe，微软出品）
被判成「Windows 系统组件」—— 它其实是共享组件容器。正常模式有指纹的 wide 条目压着，不会出现。
这是放开这道门的已知代价，不是 bug。


---

### 4.7 两阶段推导（2026-11-05 定；P1、P2 均已实现）

现状是**一次遍历 + 顺序试**（P1 → 卸载项 → AppX → P2 →〔跨安装区同构〕→ 路径词 → 快捷方式 → 布局兜底）。
2026-11-06 删掉了 `RuleExe`（被 P2 取代）和容器层兜底 `RuleFallback`（重复判定），原有六层压到五层。
同一天 `RuleCrossArch`（跨安装区同构）从卸载项层挪到 P2 之后：它拿的是**子集**卸载项，
早跑会把 `PF\Tencent` 这种厂商容器整棵判成 QQ —— 见本文件「跨 Program Files 的同构目录」一节。
改成**两遍独立遍历**：先把所有能用零 IO 证据判掉的判完，再对剩下的去碰磁盘。

理由：几层之间成本差三个数量级（字典查询 vs 读版本资源），而 exe 那层又是唯一会
出错判的（会把容器带偏、会把别人的 exe 认成自己）。按成本分阶段，第二遍的范围自然小掉。

**进度**：P1（`594f20d`，改查表 `b430a3e`）与 P2（`b3f5f17`）均已落地，
分别挂在 `Deriver.Run` 的流程头和 exe 层位置。2026-11-05 补两处（`4fbf886`）：
安装缓存 nonapp 从兜底层提到 P1、P2 的 `ExeRead ≥ 2` 放开到 `≥ 1`。

实测（`--no-fingerprint --all`，对比基线 `0c98cae`）：

| | 基线 | P1 |
|---|---|---|
| `dir_attribution` | — | **9972 行零差异** |
| 待复核候选 | 16 行 / 命中 7 | 16 行 / 命中 10 |
| 耗时 | 1.52 s | 4.76 s |

候选的 5 处变化全是改进：`C:\ProgramData` 与 `Program Files\WindowsApps` 从「空候选」
变成 wide 92（正是删掉 `containerRoots` 之后丢的那个结论），`C://Users//<user>` 判成
wide（子目录 AppData 是容器），`Program Files (x86)` / `CPUID` 从 conf 80 升到 92/85。

**成本已解决**（`b430a3e`）：P1 改成查 `dirs` 表（`Store.ReadDirTree()`，一次全量读进内存，
本机 9972 行），不再枚举文件系统。扫描阶段早就把整棵树写好了，再枚举一遍是重复劳动。

| | 枚举文件系统 | 查 dirs 表 |
|---|---:|---:|
| `--no-fingerprint --all` | 3.65 s | **1.13 s** |
| 带指纹 | — | 0.53 s |

两种取子目录的方式结果**逐行相同**（待复核 16 行、归属 9972 行）。查表还顺带绕开了
权限问题：junction / 拒绝访问的目录在表里就是普通一行，不需要 try/catch 兜。

⚠️ 因此 P1 只能在有库的路径上跑（`BuildStep` / `Reclassify` 传 `store.ReadDirTree()`）。
`panzcli derive` 离线模式默认没有树，P1 不参与；要参与就传 `--tree-from <panz.db>`。

**树只含当前视图**（2026-11-26 改）：`dirs` 是只追加的字典表（`DELETE FROM dirs` 全项目没有），
卸载掉的目录行永远留着。以前 `ReadDirTree` 是全表 JOIN，于是「历史上装过的东西」也被当成现存
子目录 —— `PF (x86)\MSI` 磁盘上只剩 `MSI_Driver_Utility_Installer`，树里还挂着早已卸载的
`MSI Center` 整棵 49 行，「唯一子目录 → 壳」被一个不存在的兄弟挡掉，整层退成待复核。
现在按 `dir_metrics.snapshot_id` 过滤：给 id 就取那一份（`BuildStep` / `Reclassify` 都传当前
快照），不给取**每个卷根最新完成快照**的并集（子目录扫描的快照不算，否则它比卷快照新时会顶替
整卷视图）。本机 82807 个父目录降到 65831，104 个安装区内目录的子目录数从多个收缩到 1。

#### P1：免 IO 阶段（全量）

```
① 规范化路径精确等于 traits.installAreas 的某个根
     （program files / program files (x86) / programdata /
       program files\windowsapps / users\<user>\appdata\local\packages）
   → wide，退出
② 自身命中 app（卸载项 / AppX / 指纹）
   → app，退出
③ 自身命中 wide / nonapp（指纹条目，或「安装区 + 缓存目录名」）
   → 采用该形态，退出
④ 都没命中 → 枚举直接子目录，逐个走 P1（继续展开，不设深度上限）
```

④ 的汇总：

> **「壳」不在 P1 判。** 判断「父目录是壳」有个隐含前提：**本体不在这一层**。
> 而本体在不在这一层只能靠 exe 看 —— P1 不读盘。实测 `Program Files\Microsoft OneDrive`：
> 根目录躺着 `OneDrive.exe`，子目录只有 `26.195.1006.0007` 被卸载项的 InstallLocation
> 认成产品，P1 于是判「唯一子目录是产品 → 壳」，把本体整个盖成容器。
> 这一条归 P2（先看本层直接 exe，看得见本体）。

| 子目录判定结果 | 父目录 |
|---|---|
| 有 ≥1 个容器 | wide |
| 唯一产品 | **不判**，交给 P2 |
| ≥2 个产品，同一产品族 | app（整棵归它） |
| ≥2 个产品，不同产品族 | wide |
| 一个都没判出 | 交给 P2 |

- ② 的「命中 app」包含指纹；卸载项 / AppX / 指纹三者同权，谁先命中算谁的
- 「同族」沿用 `ProductFamilyCount`：名字归一化后互相包含即同族
- 两个例外跟着「壳」一起归 P2（P1 不判壳就不需要它们）：
  子目录名是版本号或架构名（`QQMusic2276.17.51.43`、`26.195.1006.0007`、`x64`、`x86`）、
  子树里有与父目录同名的 exe
- 架构名要**看原始目录名**：`NameKey.Normalize` 把 `x64` / `x86` 当平台词整段剥掉，
  归一化后是空串，走不到版本号那两条判据（2026-11-05 实测 `Intel\SUR\QUEENCREEK`）
- ⚠️ 这两条例外必须拿**那个产品子目录**判。兜底层的 `ShouldSplit` 是对的（它先要求
  `kids.Count == 1`，所以 `kids[0]` 必然是产品）；P1/P2 是照抄时丢了前提，
  判据改成「只有一个**产品**子目录」却继续用 `kids[0]` —— `Microsoft OneDrive` 里
  `kids[0]` 是 `setup`，版本号例外就被跳过了

#### P2：exe 阶段（只处理 P1 没结论的）

```
① 扫**本层直接子 exe**（不递归、不读子目录）
     ≥1 个且同一产品族 → app，退出        （单个 exe 也算，见下方说明）
     多个但不同产品族   → 待定，留人工     ← 不猜，跟现状不同
     本层没有 exe        → ②
② 枚举直接子目录，逐个走 P2（继续展开；安装区内不限深度，安装区外相对起点最多四层）
     汇总规则同 P1
     都没判出 → 待定，留人工
```

- **命名沿用现状**：exe 主导 Product 优先，取不到退目录名；别名表参与（`windows operating system → Windows 系统组件`）
- **别名不再要求「目标应用已存在」**（2026-11-05，`ExistingAppMatcher.Find`）：顺序是
  别名(目标已存在) → 键完全相等 → **别名(目标不存在，`alias-new`)** → 相似度 → 品牌词。
  原来别名命中但目标不在规则表里就整条丢掉，落到产品原名 —— 规则表只有十几个应用时
  133 条别名基本全废，`Windows Photo Viewer` 会报成「Microsoft® Windows® Operating System」。
- **待定不猜**：一堆不同产品的 exe 堆在同一层（典型是安装缓存、共享目录），挑文件数最多的那个
  等于替用户瞎猜 —— 这正是现状 exe 层最容易出错的场景
- **体积闸门**（2026-12-08）：待复核目录超过 30 GB（`Deriver.ExeProbeMaxGB`）时，P2 和快捷方式层
  都不跑，`Prefetch` 也不预热它的子树；零 IO 的层（P1 / 卸载项 / AppX / 路径词 / 布局目录）照常。
  判据是 `PendingItem.Alloc`，不需要额外 IO。实测 F 盘 8 条待复核里 5 条超过 30 GB
  （Games 2203 GB / Download 212 GB / Courses 88 GB / Backup 73 GB / Photos 64 GB），
  一次扫描的 `pending/derive` 63 秒几乎全花在这几条上；同一份数据在缓存热时只要 1.6 秒 ——
  慢的是 exe 版本资源读取，不是判定。这些目录本来也落不了盘（wide 76 分 < 门槛 90），
  所以跳过不改变结论，只省掉重复 IO。

#### 与现状的差异

| 点 | 现状 | 新流程 |
|---|---|---|
| 安装区根 | 无（`containerRoots` 已删） | 精确等于 5 个根 → wide |
| 安装缓存 nonapp | 兜底层，排在 exe 之后 | **P1**（零 IO，必须排在 P2 前） |
| 单 exe 证据 | 要求 `ExeRead ≥ 2` | `≥ 1`（有更准的守卫，见下） |
| 子目录里有容器 | 无 | 父直接判 wide |
| ≥2 同族 | 靠 exe 层命名，父不主动判 | P1 就判 app，整棵归它 |
| P2 证据范围 | 整棵子树 depth 3 | 只看本层直接 exe，没有才递归 |
| P2 多族 | 挑主导产品判 app | 待定，留人工 |
| 递归深度 | 固定 3 | 安装区内不限；安装区外相对起点四层 |

#### 实现时要动的地方

| 文件 | 改动 |
|---|---|
| `Deriver.cs` | 拆成两趟：先对全量 pending 跑 P1，剩下的再跑 P2；`DeriveResult` 要能表达「这层没结论，等下一阶段」 |
| `ContainerCheck` | 新增「精确等于安装区根」；`ShouldSplit` 增加「子目录有容器」分支 |
| `RuleExe.cs` | 只看本层直接 exe（不再整棵扫）；多族返回待定而不是候选 |
| `ProductProbe` | P1 的递归展开入口；缓存照旧跨轮复用 |
| `ExeScanner` | 可能要加「只列本层 exe」的模式（`maxDepth: 1`），避免直接复用整棵扫描 |

#### 风险

- **P1 递归不设上限**：对未知目录等于走一遍全树枚举（不读 exe）。单层几万条目时是几十毫秒，
  但如果 pending 里有大量深目录，累计会进秒级。要靠缓存（第一轮扫过的路径后续命中）压住。
- **P2 递归**：安装区内不限深度（树本身有界），安装区外四层封顶。四层是 2026-11-19 加的 ——
  原来不设上限，纯目录树会一路钻到叶子。`maxExe=300` 仍是单次扫描的闸门。
- **待定变多**：P2 遇到多族不再猜，首扫的人工量会上升。要靠 P1 的覆盖率把它压下去，
  不然「不打扰人」这个目标会退。

## 5. 可靠性前提（单一出处的代价）

知识搬进数据文件后，**文件坏了就等于丢了知识**。必须满足：

| 要求 | 做法 |
|---|---|
| 基线不可缺失 | 公理展开出来的那批条目，随**嵌入程序集**分发，不依赖外部文件 |
| 外部整份替换 | 数据根 `rules\` 下的同名文件**整份替代**内置那份，不做条目级合并 —— 换文件即换结论，不去猜哪几条是「新增」；外部 `pkg` 严格旧于内置时忽略外部、回落内置（2026-12-20，`RulePkg`，订阅到期旧规则不压新内置） |
| 内置失败即报错 | 嵌入资源解析失败 / 通配超限 / 缺必要段 → **拒绝扫描并报错**，不许静默降级成空库 |
| 外部失败回落内置 | 外部文件解析失败 → 记日志 + 回落内置，客户端照常启动（2026-12-10 修：这个文件是给人手改的，一份写坏的 JSON 不该让客户端起不来）；显式 `--file` 仍按原口径报错 |

第三条是关键。现在的 `FingerprintDb` 已经是「内置表加载失败抛异常，不静默用空表」（`FingerprintDb.cs` 的类注释写了理由：空表意味着所有应用都判不出类别；`aliases` / `appCategoryRules` 与其同文件，2026-12-26 起由它一起加载）。指纹库要沿用同一条纪律，**而且比它更严** —— 空指纹库等于 `c:\windows` 判不出来。第四条只放松「外部文件」这一路，内置那一路一条都不松。

---

## 6. 硬规则与检查手段

定一条可检查的规则：

> **`Panz.Core/Rules/` 下不许出现盘符路径字面量。**

例外只允许三处，都要在代码里写注释说明：
- 盘符判定（`path[1] == ':'`）
- `VolumeOfPath` 这类取盘符的工具
- 测试

检查手段二选一：

**A. 单测**（推荐，随项目走）
遍历 `Rules/` 下所有 `.cs` 源码，用正则找 `"c:\\` / `"c:/` / `@"c:\` 字面量，命中即失败。放 `tests/` 里，跟着现有测试分级跑。

**B. 人工 review 清单**
在 `AGENTS.md` 加一条。不够硬，容易漏。

选 A。这条测试的价值不只是"防重复"，它同时防止「有人图省事又在 exe 层里加一个 `if (path.StartsWith("c:\\windows"))`」。

---

## 7. 等价性验证

这次改动动了「已验证与 PS 版逐字段 0 差异」的代码，必须证明结论没变。

判据：**同一份快照、同一套规则，改动前后 `dir_attribution` 逐行一致。**

现有工具够用：
- `Store.AttributionFingerprint`（当时的逐行指纹比对记录）
- `tools/verify_build.py`（build 十三字段 + `alloc == self_alloc + child_alloc`）
- `tools/cmp_snapshots.js`（ndjson 独立重推导，与导出逐目录比）

步骤：
1. 用当前库跑一遍 `panzcli reclassify --all`，存下每个 `dir_id` 的 `(app, cat, form)`
2. 切到新实现，跑同一份快照
3. 逐行比对，**要求 0 差异**

允许的差异只有一种：**指纹库有意改对的**（比如 `c:\programdata\microsoft\edge` 以前判 Windows 系统组件、现在判 Microsoft Edge）。这类必须逐条列出来，说明为什么改对，不能笼统说"预期内有差异"。

---

## 8. 收益

| 项 | 现在 | 之后 |
|---|---|---|
| 硬编码路径 / 名单 | 约 130 行代码，散在 3 个文件 | 约 60 条数据，一个文件 |
| 分叉风险 | 存在，且需要自检兜底 | 结构上不可能 |
| 首扫的 exe 扫描 | 常见目录进 pending → 触发 exe 层 | 指纹命中，不进 pending |
| 更新一条判据 | 改代码 + 发版 | 换数据文件 |
| 用户能否看见依据 | 只能看代码 | `note` 字段 |

第一条数字是估的：`VolumeAxioms.cs` 83 行、`RuleFallback.cs` 132 行、`ContainerCheck.cs` 102 行里有硬编码知识的段落，扣掉注释和纯逻辑，约 130 行。

---

## 9. 已定 / 待决

### 9.1 `traits` 与 `entries` 同文件两段 —— **已定（2026-11-03）**

不独立成文件。生命周期完全一致（都随判据改进而变），一次加载、一起签名、版本号统一。

### 9.2 不加 `from` 字段 —— **已定（2026-11-03）**

不区分「这条是结构公理还是从规则提炼的」。生成完就是一视同仁的条目。

⚠️ 但没有 `from` 字段就意味着**来源信息只能靠生成期保证**，所以必须遵守 §3.1：公理要展开成全集，不能只靠规则采样。否则会缺 4 种 AppData 组合，而且**缺得静默** —— 只有新用户的机器上真建了那个目录才会暴露。

### 9.3 跟指纹库同期做 —— **已定（2026-11-03）**

不做中间态。指纹库上线而 `VolumeAxioms` 还在，那个中间态本身就是这个 SPEC 要消除的重复。

---

## 10. 明确不做

- ❌ 删卸载项 / AppX / exe / 快捷方式四层 —— 证据层是机器事实，数据文件存不下
- ❌ 删容器层 / 路径词层 —— 依赖运行时状态，存不下
- ~~❌ 把 `rule-tables.json`（别名表 + 类别关键词）也并进来~~ —— 2026-12-26 用户决定并入 `fingerprints.json`（一份文件维护；`--no-fingerprint` 仍只关 `entries` 匹配，`aliases` / `appCategoryRules` 照常生效）。原顾虑由「同一文件加载、entries 单独开关、外部文件 pkg 旧于内置回落」消化
  - 分界线是「**产不产出归属**」，不是「在不在规则表文件里」。`dataDirs` 直接给 app + category，2026-12-10 已挪进 `fingerprints.json` 的 `dataDirs` 段；`aliases` 只是把目录名映射到已有应用名，`appCategoryRules` 只是关键词 → 类别，两个都留在规则表
- ❌ 让用户编辑指纹库 —— 它能被服务端覆盖，用户在 UI 里改的会被冲掉。用户要改就写精确规则（优先级更高）
- ❌ **父目录判 wide 后「子目录候选一次铺开」**（2026-11-04 定）—— 等于把一个容器下的整层目录一次性塞进待复核。本机 `Program Files` 一层 28 条、加上 `PF(x86)`/`ProgramData`/`Users` 就是 100+ 条，跟「首扫别打扰人」正好相反。逐轮剥只在真判了 wide 时才发生，实测最贵一轮 152 次 exe 扫描、余量 24%（`SPEC-firstscan-autoclassify.md` §9.5），不需要靠铺开来省时间
