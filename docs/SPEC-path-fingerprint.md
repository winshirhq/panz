# SPEC - 路径指纹库

> 生成日期：2026-11-03
> 状态：**设计中**（§10 有 4 项未决）
> 关系：与 `SPEC-firstscan-autoclassify.md` **正交**。那个解决「推导结果谁来确认」，本文解决「哪些判定可以跨机器复用」。

---

## 1. 定位

**指纹库不是一个新的匹配引擎，是两件事：**

1. **规范化**：把一条绑死在这台机器上的规则（`c:\program files\git`），压成机器无关的形式（`program files\git`），换台机器照样认得。
2. **出厂载体**：把「人确认过的 218 条路径规则 + 61 条 AppX 包名」变成安装包自带的知识，新用户开箱就有。

**它同时是「知识层」的唯一存储** —— 原先散在代码里的固定路径常量（`VolumeAxioms`、系统目录兜底、`ContainerCheck` 的容器根与缓存名单）全部迁到这里，代码只留算法。分工见 `SPEC-derive-layering.md`。

**它不是「用末级目录名去猜任意位置」。** ADR-004 §5.5 写的 `(末级目录名 + 父链 + 子树特征) → 归属` 那个定义不采用 —— 理由见 §3.2。

---

## 2. 数据模型

```json
{
  "v": 1,
  "generatedAt": "2026-11-03T20:00:00+08:00",
  "source": "seed",
  "entries": [
    {
      "k": "program files\\git",
      "vol": "any",
      "f": "app",
      "a": "Git",
      "c": "开发工具",
      "n": "卸载项/精确",
      "s": 96
    }
  ],
  "traits": {
    "installAreas": ["program files", "program files (x86)", "programdata", "program files\\windowsapps", "users\\<user>\\appdata\\local\\packages"],
    "cacheLeafKeys": ["cache", "package cache", "installer", "temp", "logs"],
    "systemPrefixes": ["windows", "programdata\\microsoft"],
    "excludePaths": ["users\\<user>\\documents"]
  }
}
```

`entries` 是「路径 → 结论」，`traits` 是「路径 → 性质」，后者供 derive 的算法层查。

### 2.1 traits 四项的语义与匹配方式

> 2026-11-04 更新：`msProductMarks` 与 `containerRoots` 都已删除（理由见 `SPEC-derive-layering.md` §3），
> 新增 `systemPrefixes`（原 `RuleExe.IsSystemPath` 里硬编码的两条前缀）。
> 2026-12-03 新增 `excludePaths`。

| 字段 | 语义 | 匹配方式 | 消费者 |
|---|---|---|---|
| `installAreas` | 哪些区域算安装区 | **前缀匹配**（含所有子路径） | `IsInstallCacheLeaf` 的范围限制 |
| `cacheLeafKeys` | 目录名像安装缓存 | 归一化后精确等于**末级段名** | 同上 |
| `systemPrefixes` | 哪些前缀算「系统区」 | **前缀匹配** | exe 层不对系统区读 exe 版本资源 |
| `excludePaths` | 这个路径**不猜归属** | 规范化后**精确相等**，不是前缀 | `Deriver` 的 `IsExcluded` |

前缀匹配统一走 `PathCanon.IsUnder`（带边界判断，否则 `program files` 会吃掉 `program filesx`）。

**`excludePaths` 是「放弃判断」，不是「判成杂项」。** 命中的目录不产生任何候选，但**仍然进
`pending_items`**（`PendingBuilder.cs:60` 对 `PendingScan` 的清单无条件 `rows.Add`，候选为 null 时
四字段为空），在界面上是「未判」，等人自己定是容器还是主体。`nonapp` 则是「我确定这是杂七杂八」，
进杂项桶。

为什么需要它：`Documents` 底下随便躺一个 exe（绿色小工具、游戏启动器），exe 层就会把它当产品，
把整个 `Documents` 判成那个东西，连带微信几十 GB 一起归错。排除之后它在待复核里等人判成 **容器**，
子目录才浮上来各自归位 —— `xwechat_files` 那时会被 `RuleDataDir` 认成微信。

为什么必须**精确**而不是前缀：`Program Files\<厂商>\documents` 是同名的产品目录，前缀匹配会一起排掉。
实测：`C:\Program Files\SomeApp\Documents` 未命中排除，走「没有可用证据」。

两条硬约束：

1. **位置必须在 `RuleDataDir` 之后**（`Deriver.cs`）。那层认 `xwechat_files` / `Tencent Files`
   这类已知软件数据目录，先让它认完。反过来的话 `Downloads\xwechat_files` 会被挡掉 ——
   微信几十 GB 变无主。实测：加了 `xwechat_files` 用例，推导仍然走到「微信数据目录」那层。
2. **只放「这一层整体不该被猜」的路径**，不要放单个产品目录 —— 那等于主动丢掉一个本来能判对的归属。

> **曾经有过名字级变体 `excludeLeafKeys`，2026-12-03 当天加、当天删。**
> 它按末级段名匹配、任意路径生效，用来挡 `My Games` / `Saved Games`（一层一款游戏的存档根）。
> 删掉的理由是暂时用不上：这两个目录在 `Documents` 被排除后本来就浮不上来。
>
> **将来真要用，也只走 `excludePaths`（路径级），不恢复名字级。** 名字匹配的误伤面太大：
> `Program Files\<厂商>\my games`、`D:\Games\Saved Games`、甚至有游戏启动器把数据放在叫
> `My Games` 的目录里 —— 一次排除就是把那一整棵的归属丢掉。路径级写死
> `users\<user>\documents\my games`，只影响那一个位置。
>
> **加的判据**：`Documents` 已经是容器、`My Games` 真的进了待复核并且被推成某个具体游戏名。
> 两个条件都成立才加；只满足前者只是「浮上来了」，还没被推错，不用动。

> `containerRoots` 为什么删：那 5 条路径在 `entries` 里本来就是 wide 条目，命中后不进 pending，
> `LooksContainer` 永远问不到它们。实测零规则 + 指纹时 `pending` 只剩 `C:\OneDriveTemp` 一条，
> 那 5 条一次都没出现。**不是搬走，是它在新架构下永远用不上。**

| 字段 | 含义 | 约束 |
|---|---|---|
| `k` | 规范化路径（见 §3.1）。**字典键** | 小写、无反斜杠结尾、无盘符 |
| `vol` | `sys` / `any`，**由首段查表得出**，不是逐条人工标（见 §3.4） | 出厂条目必须落在首段白名单内 |
| `f` | `app` / `wide` / `nonapp` | 与 `appmap_rules.form` 同值域 |
| `a` | 主体名，`f=app` 时必填 | 其余形态必须空 |
| `c` | 类别，`f=app` 时必填且必须在类别表里 | 其余形态必须空 |
| `n` | 依据（来自哪条规则、什么证据） | 规则表的依据列和排障用 |
| `s` | 置信度，来自推导该条时的 `Confidence` | 0–100 |
| `v` | 条目**键**的格式版本。只在键的生成规则（`PathCanon.For` / `BucketOf` / `HasWildcard`）变了才升；加条目、改分类、加段落（如 `dataDirs`）都**不升** | 程序 `SupportedEntryVersion`（能读的上限）与之比较，见 §9 |

**`k` 里可以含 `*`**（段级通配），见 §3.3。

---

## 3. 规范化

### 3.1 算法

```
输入：完整路径（扫描器给的原始形式）
1. 转小写（**必须在分段前** —— 后面拿首段比 "users" 用的是 Ordinal）
2. 去掉尾随反斜杠
3. 取盘符为 vol 判定的依据，**不写进 k**
4. 按 \ 分段
5. 若 seg[0] == "users" 且有两段以上 → seg[1] 替换为 **`<user>`**（不是 `*`，见 §3.5）；
   **但保留 Windows 保留用户名**（default / public / all users / defaultuser0 / default account）
6. 段内出现花括号包裹的 8 位以上十六进制 / GUID → 替换成 `{*}`（`intel package cache {1ceac85d-…}` → `intel package cache {*}`）
7. 用 \ 连接剩余段
```

> ⚠️ **第 5 步的保留名单不能省。** 本机实测：不保留的话 `c:\users\default` 和 `c:\users\me`
> 都会变成 `users\<user>`，**结论冲突** —— 279 条规则撞出 1 处真碰撞。冲突的表现是 Default
> 被 `<user>` 的 wide 条目吃掉、整棵不进待复核；2026-12-03 删掉 `users\default` 条目之后，
> Default 正是靠「不被吃掉」才走得到推导（归「其他或公共用户数据」）。
> 加保留名单后 279 条规则 → **279 个唯一键，零碰撞**。

**只抹三类：盘符、用户名、花括号 GUID。** 其余一律原样保留。

- **版本号不抹**（2026-11-04 确认，之前的未定项）：抹了会吃掉产品名。`Microsoft Visual Studio 2022` 与 `Microsoft Visual Studio 2019` 是两条不同的路径，合并成一条会让「按版本分目录」的产品互相抢占。同一产品的不同版本目录本来就靠 `_*` 通配或包名前缀覆盖，不需要在规范化这一层动手。
- `Program Files` 与 `Program Files (x86)` 也不合并 —— 同一个软件可能两个都有，合并直接丢一半。

**实测**：279 条规则（218 路径 + 61 pattern）规范化后 279 个唯一键，无碰撞。

样例（前三条取自本机真实规则，第四条是抽象形式）：

```
c:\program files\git                            -> program files\git
c:\users\me\appdata\local\programs\microsoft vs code
                                                -> users\<user>\appdata\local\programs\microsoft vs code
c:\programdata\package cache\{<GUID>}            -> programdata\package cache\{*}
c:\program files\windowsapps\<包名>_<版本>_<架构>__<发布者hash>
                                                -> 原样保留，靠规则里的 <包名>_* 通配吃掉
```

> AppX 包目录名形如 `<包名>_<版本>_<架构>__<publisher hash>`，publisher hash 由发布者证书决定、不是机器生成，所以这一整段跨机器稳定 —— **不需要规范化**，直接用规则里那条 `<包名>_*` 的 pattern 匹配。

### 3.2 为什么不缩短

ADR-004 的原定义要做「末级名 + 父链 + 子树特征」，目的是让一条指纹命中任意位置。代价是 `bin` / `logs` 这类同名目录必然碰撞，消歧只能靠子树特征 —— 而子树特征要扫盘，**等于把一次字典查变成一次 I/O**。

完整路径本身已经包含父链，不会撞。要用末级名的地方（`steamapps\common`）用 `*` 显式写，不用猜。

### 3.3 通配条目与分桶

`k` 支持 `*`（任意长度）和 `?`（单字符），复用 `PathGlob.IsMatch`。

**但 `<user>` 不是通配** —— 它是普通字符串，走精确字典。这一点决定了通配条目的真实数量：

| 来源 | 条数 | 形态 |
|---|---|---|
| 218 条路径规则（含 `users\` 下的 97 条） | 218 | **精确**（用户名换成 `<user>` 后仍可精确比较） |
| 11 条 nonapp + AppX 之外的路径规则 | — | 精确 |
| 61 条 AppX pattern | 61 | 通配 |
| `windows\*` + `programdata\microsoft\*` | 2 | 通配 |
| `{*}` 段内 GUID | 1 | **精确** |
| **实测生成结果** | **283 条：精确 220 / 通配 63** | |

**`{*}` 也走精确字典**（2026-11-04 改）。理由：输入路径和条目键过同一套规范化，两边都变成字面 `{*}`，精确比较就够；放进通配桶反而有害 —— `PathGlob` 的 `*` 能跨反斜杠，`…\{guid}\x}` 这类更深路径会被顺带吃掉（原来记在 `PLAN-rule-layer.md` §0.4 的那条「理论上能跨段」，改完直接归零）。

桶分布（实测）：`program files` 61 / `programdata` 1 / `windows` 1 —— `users` 桶消失，因为用户名占位符让那批条目全变精确了。

> **2026-12-07 现状**（`panzcli fingerprint dump`，随包基线）：416 条（精确 323 / 通配 93），
> 桶 `program files` 85 / `users` 6 / `programdata` 2。上面那组是生成期的数，后来手工追加过条目，
> 已经不是当时的形状。`users` 桶不再是 0，因为里面有两类**写不成精确键**的东西：
> `appdata\local\microsoft\*` 这种厂商容器兜底，和 `appdata\local\packages\包名前缀*`
> （`903db504.store*` → 腾讯视频、`microsoft.6365217ce6eb4*` → Windows 安全中心）——
> 包目录名是 `包名_发布者哈希`，哈希由发布者证书决定，换证书就变，只能前缀通配。
> 分桶仍然要做，理由不变。

虽然通配只剩 63 条，**分桶仍然要做**：通配是线性扫，服务端下发还会继续加，而且分桶成本极低。

- 每桶通配上限 **400 条**，超了加载报错（不截断 —— 截断会让行为随文件顺序变）
- 精确条目不受影响，仍是全局字典

### 3.5 为什么用户名用 `<user>` 而不是 `*`

**因为 `PathGlob` 的 `*` 跨反斜杠。**

如果用 `*`：

```
条目  users\*
输入  users\me\documents
匹配  ✅  → 判 wide
```

`c:\users\me` 这条规则的语义是「用户目录本身是容器，**子目录各自判**」，结果 `Documents`、`AppData`、`.gitconfig` 全被它吃成 wide。

实测代价：9 972 个目录里 **3 178 个被判 wide**（而 wide 条目总共只有 29 条），覆盖率虚高到 83.4%。

改用 `<user>` 后：尖括号在 Windows 文件名里是非法字符，不可能出现在真实路径上，所以替换之后是**纯精确比较** —— 只匹配该条目所在的那一层。同一个扫描变成 **24 个 wide**、覆盖率 51.8%。

真正需要跨段的模式仍然用 `*`，且**只留三处**：AppX 包名 `<包名>_*`、`windows\*`、`programdata\microsoft\*`。

**判据：`*` 可以跨段，当且仅当「这条结论对整棵子树都成立」。**

| 用法 | 例子 | 为什么成立 |
|---|---|---|
| 兜底整棵子树 | `windows\*`、`programdata\microsoft\*` | 结论是 **app（封闭型）**，整棵树确实同一个主人，跨段不会漏 |
| 吃掉同一层的变体 | `microsoft.paint_*` | 匹配的是**同一条路径**的不同版本号 / publisher hash，不跨层 |

反过来，**结论是 `wide` 时绝不能用跨段的 `*`**。

`wide` 的语义就是「这一层是容器，子目录各自判」—— 让它跨段等于把「往下走」这个动作重复到每一层，所有后代都变成容器、既不归属也不封闭，内容全被摊平到待复核里。

实测对照：

| 写法 | wide 命中数 | 目录覆盖率 |
|---|---:|---:|
| `users\*`（跨段） | 3 178 | 83.4%（虚高） |
| `users\<user>`（精确） | 24 | 51.8% |

`<user>` 之所以安全，是因为尖括号在 Windows 文件名里非法 —— 它**物理上不可能跨段**，用字符集限制代替了语义推理。

### 3.4 作用域（`vol`）

**`vol` 不是人工标的，是按规范化后的首段查表得出的。**

⚠️ 这里踩过一个错：最初把 `program files\git` 标成 `vol=sys`，理由是「防 `E:\windows` 误判」。**这是错的** —— 安装程序允许把软件装到任意盘的 `Program Files` 下，`D:\Program Files\Git` 是合法且常见的。标 `sys` 会让这 38% 的条目在非系统盘上全部失效。

正确的区分是：**哪些目录形态只在一个盘上有意义，哪些是每个盘都可能有的**。

| 首段 | vol | 理由 |
|---|---|---|
| `windows` | `sys` | 一个盘一个 Windows，非系统盘的 `Windows` 目录不是这台机器的系统 |
| `users` | `sys` | 用户配置目录跟着系统盘走 |
| `programdata` | `sys` | 机器级数据目录跟着系统盘走 |
| `system volume information` | `sys` | 卷影副本，只在系统盘有实际内容 |
| `program files` | **`any`** | 安装程序可以在任意盘建，常见于把软件装到 D 盘 |
| `program files (x86)` | **`any`** | 同上 |
| `$recycle.bin` | `any` | 每个盘都有回收站 |
| `recovery` | `sys` | Windows 恢复环境，一个盘一份；`OEM` / `customizations` 里是出厂镜像，只在系统盘有意义（2026-12-05 加） |
| 其他（用户自建首段） | — | **不进出厂包**，见 §5.1 |

**`sys` 的判定用 `%SystemDrive%`，不是字面 `C`** —— 系统装在 D 盘的机器照样正确。

本机 218 条路径规则按这张表分：`sys` 132 条（users 97 / programdata 33 / windows 1 / SVI 1）、`any` 84 条（Program Files 44 / x86 39 / 回收站 1）、不进出厂包 2 条（`msi`、`onedrivetemp`，盘根自建）。

**`E:\windows` 的误判仍然被挡住** —— `windows` 这条是 `sys`，非系统盘不命中。你举的那个例子和 `program files` 跨盘，是两个不同的问题，一个靠 `sys` 挡、一个靠 `any` 放。

---

## 4. 匹配

### 4.1 顺序

```
AppMap.Match(path)
  ├─ 1. 精确规则（用户在规则页确认的）
  ├─ 2. glob 规则（用户手写的，含 61 条 AppX pattern）
  ├─ 3. 指纹库（本 SPEC 新增，见 §4.2）
  └─ 4. 未命中 → 进 pending → derive（证据层 + 启发层，见 SPEC-derive-layering.md）
```

`SPEC-derive-layering.md` 落地后，derive 只剩六层：卸载项 → AppX → exe → 路径词 → 快捷方式 → 容器。
原先的形态公理与系统目录兜底由指纹库（第 3 层）承担，代码整段删除。
层标识改用 `族/判据` 格式、不再编号，理由和换算表见该文档 §4.1。

**指纹优先于 derive 是拍过的决定**，代价是它压过卸载项层（本机事实）。接受这个代价的理由：

- 指纹条目本身就是从「人确认过的规则」提炼的，冲突概率低
- 冲突时的兜底是「用户规则优先级最高」—— 在规则页加一条精确规则就压住了
- 收益是这些目录根本不进 pending，不跑推导

### 4.2 指纹库内部顺序

```
1. 精确键字典（k 不含 * ?；**含 <user> 的条目也在这里**）   O(1)，全局
2. 通配条目按首段分桶（k 含 * ?）                          桶内线性，每桶 ≤400
   program files / programdata / windows / 其他
```

匹配时对每个条目比对一次盘符：`vol=sys` 要求 `路径盘符 == %SystemDrive%`，`vol=any` 不检查盘符。
`vol` 本身不参与比较，它是生成时按 §3.4 查表写死的。

**`%SystemDrive%` 不是字面 C。** 用 `Environment.GetEnvironmentVariable("SystemDrive")`，系统装在 D 盘的机器也能正确判断。

### 4.3 证据校验（2026-11-04 决定不做）

> **状态：不做。** 原排在 `PLAN-rule-layer.md` §0.2「第 2b 步」，2026-11-04 复核数据后划掉。
> 原方案留在下面，是为了记住「为什么它看着合理、实际不成立」。

原设计：指纹命中后拿 `EvidenceIndex.LocExact`（安装路径 → 卸载项）做一次一致性校验，
`vol=any` 的条目在卸载项表里查不到时**降级为不命中**。

**实测否定了这个前提。** 出厂基线 283 条按 vol 拆开，拿 `c:` + `k` 还原成绝对路径查 `LocExact`：

| vol | 条数 | 查得到 | 查到后名字冲突 |
|---|---:|---:|---:|
| `any` | 145 | **12（8%）** | **0** |
| `sys` | 138 | 98 条含 `<user>`，运行时用真实路径能查 | 未测 |

**「查不到」是结构性常态，不是风险信号。** 指纹的 `k` 来自规则表，规则表里大量是子目录：

```
program files (x86)\intel\bluetooth
program files (x86)\common files\microsoft shared
program files (x86)\ccbcomponents
```

而卸载项的 `InstallLocation` 只登记到安装根（`...\intel`）。两边**粒度天然不同**，不是数据脏。

按「`any` 查不到就进 pending」执行，会废掉 **133 / 145 = 92%** 的 any 条目 ——
等于把指纹库砍掉一半，换来一个本机 0 触发的保护。

查得到的 12 条里 11 条名字完全一致，剩 1 条是 wide 条目（`a` 为空串），不是冲突。

**更根本的理由：出厂的每条基线都是从人确认过的规则里提炼的，不需要本机证据二次背书。**
本机证据只能**否决明确的冲突**，不该被用来要求「必须有背书」。

将来真出现误判，正确的修法是给指纹条目加「最低生效置信度」
（`SPEC-firstscan-autoclassify.md` §9.7），不是这套校验。

**不做意味着接受什么**：`vol=any` 条目在非系统盘上存在理论误命中 —— 用户在
`D:\Program Files\Git` 手建一个与已装软件**完全同名**的目录时，会被判成 Git。
需要「同名」和「同位置」两个条件同时成立，接受。

> 原方案里那条「查到但名字不符 → 以卸载项为准」也没实现。它有独立的坑：指纹给的是
> 合成主体名（`Windows 系统组件`），卸载项给的是产品名（`Windows Internet Explorer 11`），
> 直接比字符串会误判成冲突。要做必须先排除 `Category == 系统组件` 的条目。

---

## 5. 生成

两个来源，同一个格式：

### 5.1 出厂基线（`seed`）

随安装包分发的基线库。生成方式：

1. 拿一份收敛完成的规则表（本机 279 条：218 路径 + 61 条 AppX pattern）
2. 逐条规范化
3. **丢掉首段不在白名单的**（§3.4 那张表之外的首段一律不进）—— 本机因此丢掉 `msi`、`onedrivetemp` 两条
4. 丢掉「纯本机特有」的：规范化后仍含用户名残留、随机后缀；以及主体名在
   `EXCLUDE_APPS` 里的（见 §5.3）
5. 形态来自规则本身（`app` / `wide` / `nonapp`）
6. `vol` 按 §3.4 的首段表填，**不人工标**
7. **追加公理全集**（`VolumeAxioms` 12 条路径 + AppData 9 种组合**展开** + 系统目录兜底的 `windows\*` / `programdata\microsoft\*` + 微软产品精确覆盖）。
   ⚠️ 这一步是**展开模式**，不是从规则里数出现过的那些 —— 规则表是采样（本机 AppData 9 组只出现 5 组），出厂基线要全集。见 `SPEC-derive-layering.md` §3.1
8. 写进 `rules/fingerprints.json`

**这 61 条 AppX pattern 是最大的一块免费收益。** UWP 包名 + publisher hash 完全机器无关（hash 由发布者证书决定，不是机器生成），可以直接进基线。它们的首段是 `program files`，按 §3.4 是 `any` —— 用户把新应用保存位置改到别的盘也能命中。

> **2026-12-04 追加 24 条（280 → 304）。** 从本机 `appmap_rules` 的 25 条里人工逐条过了一遍：
> 7 条 AppX（`windowsapps\microsoft.*`）、4 条自有产品路径（`winshir` 下 —— 装了 Panz 就一定有，
> 不依赖用户装过别的什么）、13 条第三方（飞书 / 夸克 / 优酷 / Xbox 包目录 / Python / Inno Setup /
> .NET / WinDbg / gameinput / bytertclog / `.sheetagent`）。
> `d:\programdata` 没进来：规范化后是 `programdata`，和库里已有条目重复；指纹的 `vol` 只有
> `sys` / `any`，表达不了「这个盘符上的这个目录」。
>
> 置信度按来源分档：`manual`（人工确认过）96、`auto`（自动归档）90（= `Confidence.AutoArchive`）。
> 混着给 96 会把自动归档的结论抬成事实，以后按置信度回捞低质条目时两种分不开。
>
> **这不是 §5.2 说的「本机提炼」。** 那节讲的是运行时把用户规则攒进 `fingerprints.local.json`
> 供本机自己用、不上传；这次是人工判断后写进出厂基线，随安装包分发。两者方向相反。

> **同日再从另一台机器追加 71 条（304 → 375）。** 来源是 `\\<HOST>\Panz\panz.db` 的 73 条规则
> （华为笔记本，schema v23，8.3 万目录）。**剔除 2 条**：`users\default` / `users\public` ——
> 推导层的 `IsOtherUserHome` 已经盖住这条公理，而且 `users\default` 的指纹条目当天刚删掉，
> 收回来等于把刚拔的钉子敲回去。
>
> 剩下 71 条：通用软件 45（Office 4.8 GB、优酷三处、微信、豆包…）、华为专属 26（含 3 条 wide
> 发布者容器：`program files\huawei` / `programdata\huawei` / `users\<user>\appdata\roaming\huawei`）。
> **这批样本有明显偏斜** —— 华为主机上的东西被手工拆成 26 条，光 `program files\huawei\*` 就有
> 11 条同归「华为服务组件」，各几 MB。这类条目不误伤，但也不扩大覆盖面：进来是「基线变厚」，
> 不是「覆盖变广」。判断「该不该进」和「进了会不会错」是两件事。
>
> 合并前查了**前缀遮蔽**：库里有不有已存在的 `app` 条目把这些新键封在门外（`Labeler` 的
> `parentSealed` 一为真，子目录连 `Map.Match` 都不调用）。结果是没有 —— 否则就是一片死规则。
> 以后再从别的机器提炼，这一步固定做。

> **同一个库的第二批：36 条（2026-12-05，375 → 407）。** 那台机器重扫过（快照 1 → 2，
> 待复核 67 → 23），审完待复核之后重新判了一批，**上一批 71 条手工规则已从规则表里清空**
> —— 它们进了基线，指纹直接命中，规则表不必再留一份。这批 36 条与上一批零重叠：
> AppX 13 条、路径 20 条、nonapp 3 条。
>
> **`c:\recovery` 是首段表第一次收到「系统目录但表里没有」的形态。** 它不能按「用户自建首段」
> 处理（表下方那条口径：不进出厂包），`C:\Recovery` 是 Windows 恢复环境，只有系统盘那一个；
> 已在 §3.4 补一行 `recovery → sys`，代码白名单 `PathCanon.ScopeOf` 和
> `tools/gen_fingerprints.py` 的 `SYS_ROOTS` 同批加（两处必须一起改，否则「脚本能生成、自检拒收」）。
>
> 同名风险：`windows-common.md` 的卷根表原先把 `C:\Recovery` 记成「Windows 系统组件」，
> 和这台机器判的「系统恢复镜像」冲突，已统一成后者 —— 空机器上它是 WindowsRE，
> 整机厂机器上是出厂镜像，一个名字覆盖两种都成立。
>
> 这批 AppX 用的是 `_*` 不是 `.*`：包名本身不含版本（`microsoft.whiteboard_4.x`），
> `_*` 精度更高；`.*` 只留给**包名里带版本**的那批（`microsoft.ui.xaml.2.8`）。

> **2026-12-05：厂商目录收成通配（407 → 394）。** 华为那一族 16 条精确条目（`hiview` / `hms core`
> / `penkit` / `wucs` … 各一条）合并成 3 条 `…\huawei\*`，全归「华为服务组件」。
> **同一层里有独立主体的必须留精确条目压住通配**：`appgallery` / `cloud` / `pcmanager`
> 五条仍在，因为匹配是**先精确后通配**（`FingerprintDb.TryMatch`）。
> 同批保留 4 条路径不在 `\huawei\` 下的「华为服务组件」（`programdata\comms` 三条 +
> `appdata\roaming\personalcenter`）—— 通配覆盖不到，删了就等于丢掉归属。
> 判据：通配只能用在「这些子目录确实同属一个主体」的那一层。

> **2026-12-05：microsoft 四层整组换成那台机器的规则（394 → 414）。** 删除
> `programdata\microsoft\`、`local\microsoft\`、`locallow\microsoft\`、`roaming\microsoft\`
> 四个位置及其子目录共 24 条，用那台机器的 44 条替换（19 条内容一致、22 条新增、3 条改值）。
>
> **这一批的关键不是条目数，是形态。** `locallow\microsoft` 和 `roaming\microsoft` 原来是 `app`
> （主体「Windows 系统组件」），改成 `wide` 容器。不改的话 `…\microsoft\*` 这条通配**永远不生效** ——
> 父层判出主体名就 `sealedOf[path] = true`（`Labeler.cs:198`），子目录连 `map.Match` 都不会被调用，
> 通配在桶里躺着一条也匹配不到。同理 `local\microsoft` 本来就是容器，只是之前没配 `\*` 兜底。
>
> `programdata\microsoft\*` 的主体从「Windows 系统组件」改成「微软服务组件」，和另外三层统一。
> 判据：这一层兜住的是 Search / Diagnosis / WER / Device Stage / Wlansvc 这些**服务写入的数据**，
> 不是系统代码；真正的系统组件（Windows、System32、驱动、VC++ 运行库）在 `c:\windows` 那棵树里。
> 同名目录在四个位置归同一个主体，报表才能解释。
>
> `program files\microsoft` 补了一条容器 —— 原来只有 `(x86)` 那个。64 位机器上这个父层存在
> （`OneDrive` 就在里面）。
>
> 丢掉两条那台机器没有的：`local\microsoft\fontcache`（`nonapp`，现在落通配归微软服务组件，
> 接受）、`local\microsoft\vsapplicationinsights`（Visual Studio 遥测，**已补回** ——
> 别的机器装了 VS 就有，删了等于让 VS 的数据归微软服务组件）。
>
> `program files\microsoft\edgeupdater` 一开始按「那台机器上不存在」剔掉了，**是错的**：
> 它是空目录，1 KB 门槛按 `Size` 过滤，整棵不进快照 —— 「快照里查不到」不等于「磁盘上没有」。
> 定金判据是直接问用户 / 看文件系统，不是看快照。已补回（415 条）。
> 顺手确认了 `programdata\microsoft officeplus` / `onedrive` 两条要保留：它们带空格，
> 是独立目录不是 `microsoft\` 的子项，按前缀删会连坐。

> **⚠️ 生成脚本只跑一次。** `tools/gen_fingerprints.py` 是一次性生成器（`Panz.Core.csproj`
> 里注明「一次性生成，之后手工维护」）。它从 `appmap.json` **全量重建** `entries`，并且把
> `traits` 写死在脚本里 —— 直接重跑会抹掉 `traits.excludePaths`（2026-12-03 加）、
> `users\<user>\desktop` / `pictures` / `videos`（同日加）、以及上面追加的 24 + 71 + 36 条。
>
> **之后改指纹库一律手工编辑 `fingerprints.json`**，改完跑 `panzcli fingerprint check`
> （校验排序、通配桶上限、GUID 规范化、保留用户名，外加一组冒烟查询）。

### 5.2 本机提炼（`local`）—— **1.0 不做**

> 本节保留作为后续设计，1.0 不实现（§10.2 已定）。`fingerprints.local.json` 在 1.0 不存在。

用户自己确认的规则，换台电脑、重装系统时能直接用。

- 数据来源：`appmap_rules` 里 `source = manual`（用户确认过的）的路径规则
- **不上传**。只在本地 `fingerprints.local.json` 里累积 —— 收集用户规则是另一件事，要单独过脱敏和开关设计
- 与基线合并时，**基线优先**（基线的结论是跨机器验证过的，用户的单机结论次之）—— 除非用户明确改过

### 5.3 提炼排除项

从**本机规则**提炼指纹时，有些主体不该进出厂库 —— 它们只在这台机器上有意义，
写进去等于凭空造一条跨机器结论。

清单只有一处：`tools/gen_fingerprints.py` 的 `EXCLUDE_APPS`。

| 主体 | 加入时间 | 为什么 |
|---|---|---|
| `Steam Toolbox` | 2026-11-09 | 本机私有工具（`AppData\Local\com.steamtoolbox.shell`），别人机器上不存在 |
| `CloudRedirect` | 2026-11-09 | 本机私有小工具（`AppData\Roaming\CloudRedirect`，只有 config / settings / store_cache 几个文件），别人机器上不存在 |

按**主体名**（小写、去首尾空格）排除，不按路径：同一个工具可能有好几条路径，按路径排会漏。
加新条目只改这个集合，流程不动。规则改了名字，这里的名字要跟着改 —— 脚本认的是名字，不是规则 id。

⚠️ 这个清单只影响**重新生成** `fingerprints.json`。库里已有的条目要另外删，否则生成和现存不一致。

---

## 6. 持久化

| 文件 | 位置 | 谁写 | 优先级 | 1.0 |
|---|---|---|---|---|
| 出厂基线 | 嵌入程序集 `rules/fingerprints.json` | 发版 | 低 | ✅ |
| ~~本机提炼~~ | ~~`%LOCALAPPDATA%\Winshir\Panz\fingerprints.local.json`~~ | — | — | ❌ 不做（§10.2） |
| 外部覆盖 | `%LOCALAPPDATA%\Winshir\Panz\rules\fingerprints.json` | 手工 | **高** | ✅ 已实现 |

外部文件存在就覆盖嵌入基线 —— 跟 `summary_prompt.md` 的覆盖机制一致（已有先例）；例外是外部 `pkg` 严格旧于内置时忽略外部（2026-12-20 起，见下文）。
区别只有一条：**外部文件解析失败回落内置**，不抛。这个文件可能被手工改坏，一份坏库不该让客户端起不来；
日志里留一条 `fingerprint 外部指纹库不可用，回落内置（路径）：原因`，否则「换了没生效」查不出来。
显式传路径（`panzcli --file`）仍按原口径抛异常 —— 那是点名要的。

两个文件（`fingerprints.json` / `rule-tables.json`）都放 `rules\` 子目录，不散在数据根：
它们是**一整份可替换的东西** —— 一个目录对应一个规则包，删掉目录就回到内置基线。
平铺在根上的 `settings.json` / `client.json` / `review_prompt.md` / `summary_prompt.md` 都是单份单例，
替换语义是「改这个文件」，不是「换一整套」。
换 `--data-dir` 时它们跟着换，测试不会读到正式目录那份。

**明文。** 理由：本地库跟已有的规则表风险完全一样（都是明文路径），而能看懂、能手改、能排障是这个项目一直坚持的（规则表可手改、概述存文件不存库）。哈希留给传输环节。

---

## 7. 与规则表的关系

| | 规则表 | 指纹库 |
|---|---|---|
| 内容 | 用户在这个卷上的决定 | 跨机器通用知识（含 `dataDirs` 数据目录画像） |
| 可改 | 是（规则页） | 只能整份替换：`rules\` 下放同名文件，UI 不提供编辑 |
| 命中后落库 | 本来就是库 | **不落库** |
| 优先级 | 高 | 低 |

**外部文件不是永久压过内置的：外部 `pkg` 严格旧于内置时忽略外部、回落内置**（2026-12-20 修）。
`pkg` 每次内容变化就改（年月日），比内置旧说明这份外部是旧订阅期 `rules update` 留下的；
忽略时文件保留在 `rules\`（以后 `rules update` 照常覆盖），日志记一行
`外部指纹库 pkg X 旧于内置 Y，已忽略（用内置，文件保留）：路径`。
外部 `pkg` 相同 / 更新 / 任一方读不出（缺 `pkg`、`unknown`）→ 仍用外部（保留手改文件的能力，手改不必改 `pkg`）。
加载日志和 `panzcli fingerprint` 的 `source` 显示实际生效来源（`embedded` 或外部路径），排查「为什么新版规则没生效」先看那一行。

**指纹命中不写进 `appmap_rules`。** 写进去的话，出厂库升级永远盖不过用户库里那份旧拷贝 —— 用户第一版拿到的错误判定会永久钉死。

用户想改某条指纹的判定：在规则页加一条精确规则。优先级更高，自然压住，且这条会进 `source=manual`，将来能进本机提炼。

---

## 8. 性能约束

| 编号 | 约束 |
|---|---|
| PR-1 | 指纹匹配**不得进入 `AppMap._patterns` 线性列表**。几千条 × 9 972 目录会直接拖垮扫描 |
| PR-2 | 精确键字典查表 O(1)；通配条目按首段分桶，每桶 ≤400 条 |
| PR-3 | 单次全盘扫描的指纹匹配总增量 ≤ 50 ms |
| PR-4 | 指纹库加载失败（文件损坏 / 超通配上限）→ **报错并退回「只有规则表」**，不静默用空库。空库等于所有指纹失效，但规则表还在，扫描能继续 |

---

## 9. 服务端同步（只定接口，不实现）

> 用户已明确要预留「服务端接口 / 推送更新」的能力。这里只定客户端侧的接口形态，服务端实现另开。
>
> **实现状态（2026-12-10）**：只有「整份文件替换」落了地 —— `rules\` 下放同名 JSON，加载时优先、解析失败回落内置、
> 日志与 `panzcli fingerprint` 显示来源。签名、增量、回滚、自动触发**都没做**。下表是接口设计，不是现状。

| 项 | 要求 |
|---|---|
| 版本 | 条目键格式 `v` + 内容版本 `pkg`。`pkg` 每次内容变化都改（年月日），`v` 只在键规则变了才升 |
| 兼容 | **向下兼容读、向上拒绝**：库 `v` 高于程序 → 拒用并回落内置；低于 → 照读并记一条警告（键对不上只是少命中，会退到证据层和推导层，不会错判给别的应用）。本机模拟外部库 `v=9` → 日志「需要更新客户端」并回落 |
| 传输 | 当前是整份文件替换（几百 KB）。按 `(k, v)` 增量的接口没做 —— 几万条以上才值得 |
| 完整性 | **必须签名**。指纹直接决定归属，注入一批错判定就是静默数据污染，比崩溃更难发现 |
| 回滚 | 保留上一版，新版本效果变差能退回 |
| 触发 | 与 ADR-004「网络出口默认关闭」一致 —— 独立开关，默认关。**不许合并进 AI 那个开关**（愿意让 AI 看目录名的人，不一定愿意让指纹库上传） |
| 失败 | 拉取失败 → 继续用现有库，不阻塞扫描，日志记一行 |

**升 `v` 是破坏性发布。** 还没升级的客户端会拒用新库（回落到内置那份旧库，功能不坏但拿不到新规则）。
所以它只能跟着「键规则真的变了」一起发，且要提前说明「老客户端暂时用不上新规则」。
内容更新（加条目、改分类、改 `pkg`）永远不升 `v` —— `signature` 已经能看出内容变了。

**指纹库不放数据库表。** 理由是它能被整体替换（回滚、更新），而 `appmap_rules` 是用户数据不能覆盖。放文件能直接 swap，放表要写迁移。

---

## 10. 待决

### 10.1 通配条目上限 —— **已定（2026-11-03）**

原定「总 200 条」是错的：规范化会把用户名替换成 `*`，218 条路径规则里 97 条 `users\` 开头的全部变通配，加上 61 条 AppX + 9 条 AppData 公理 + 2 条兜底 = **169 条**，只剩 31 条余量。

改为**按首段分桶 + 每桶 400 条**（§3.3）。分桶后单桶代价 ≈ 分桶前全表 100 条。

### 10.2 本机提炼 —— **已定：1.0 不做，放后面（2026-11-03）**

先纠正一处误解：**本机提炼不上传。** 三条线要分清：

| 线 | 方向 | 1.0 |
|---|---|---|
| 本机提炼 | 用户自己的规则 → 存在自己机器上 | ❌ 不做 |
| 服务端下发 | 我们 → 推给用户 | 只预留接口（§9） |
| 众包上传 | 用户 → 给我们 | **不在设计里** |

本机提炼的用途是「换台电脑 / 重装系统时规则还在」。要收集用户规则必须先过脱敏 + 加盐哈希（ADR-004 那套），并且独立开关默认关 —— **那是另一件事，不随 1.0 一起做**。

**一个必须承认的后果**：不上传就没有「用户越多越准」。服务端下发的只能是我们自己积累的知识，我们没见过多少软件，基线就有多宽。ADR-004 当初设想的众包护城河，1.0 不存在。

因此 `fingerprints.local.json`（§6 持久化表第二行）在 1.0 **不存在**。

### 10.3 `vol` 白名单不允许用户扩展 —— **已定（2026-11-03）**

白名单是 §3.4 那 7 个首段，写死在代码里（跟 `VolumeAxioms` 一样是结构事实）。
用户如果把软件装在 `D:\Apps\` 这种自定义首段，出厂包不覆盖 —— 该由用户自己写 glob 规则。
白名单一旦可配，就变成「用户手写规则 + 指纹」两套机制并存。

### 10.4 指纹与 `VolumeAxioms` 的边界 —— **已定案，见 `SPEC-derive-layering.md`**

原先的建议是「保留两处 + 启动自检告警」。**这个建议作废** —— 自检只能发现分叉，分叉发生时用户看到的已经是错的。

现行决定：`VolumeAxioms` 的 12 条公理 + AppData 模式、`RuleFallback` 的系统目录兜底分支、`ContainerCheck` 的三份名单，**全部搬进本文定义的数据文件**，代码里对应的常量整段删除。一条判据只有一个出处。

### 10.5 `C:\Users` 被 junction 到别的盘 —— **不做特殊识别（2026-11-04）**

场景：有些企业镜像把整个 `C:\Users` 做成指向别的盘的 junction（或把某几个用户目录重定向）。这时扫 C 盘看到的用户目录，真实数据在 D 盘。

**归属结论不受影响**：`users\<user>\…` 那一批条目只看规范化后的路径，不看数据实际落在哪个卷，命中照样正确。

**受影响的只是「C 盘占用」这个数字** —— 它不含被重定向走的那部分，看起来像统计漏了。

不做的理由：要判就得逐层解析 reparse point 并跟随（还可能多层），收益只是让一个数字更好看，而归属本来就是对的。真遇到按「卷级 used − 已扫目录」的差异去排查，不写进判定逻辑。

> 同一类别的 `C:\Windows`、`$recycle.bin` 也不做特殊处理：前者有 app 条目（92）整棵归属，后者有 `$recycle.bin` 条目（96），两者都是指纹兜底，不需要在推导里再写一遍。

---

## 11. 验收

| 编号 | 判据 |
|---|---|
| AC-1 | 279 条规则（218 路径 + 61 pattern）规范化后 **279 个唯一键，零碰撞** |
| AC-2 | 造 `E:\windows` 假目录 + 指纹库有 `windows`（`vol=sys`）→ **不命中** |
| AC-2b | 造 `D:\Program Files\Git` + 指纹库有 `program files\git`（`vol=any`）→ **命中**。**这条是最初设计漏掉的** |
| AC-2c | ~~同上路径但卸载项查不到 → 不命中~~ **不适用**：证据校验 2026-11-04 决定不做，见 §4.3 |
| AC-3 | 系统盘判定用 `%SystemDrive%`，不写字面 `C` |
| AC-4 | ~~指纹判 `app` 但卸载项说属于另一个产品 → 以卸载项为准~~ **不适用**：同上 |
| AC-5 | 指纹命中后 `appmap_rules` 行数不变（不固化） |
| AC-6 | 用户加一条精确规则覆盖某条指纹 → 精确规则生效 |
| AC-7 | 外部指纹库文件损坏 → 记日志 + 回落内置基线，扫描继续；显式 `--file` 指定时仍报错退出 |
| AC-8 | 全盘扫描指纹匹配耗时增量 ≤ 50 ms |
| AC-9 | 更新指纹库文件后**不需要任何数据库迁移**，重启即生效 |
| AC-10 | `C:\Users\me\Documents` **不命中** `users\<user>`（占位符不跨段）。用 `*` 时会命中，3178 个目录被判 wide |
| AC-11 | `C:\Program Files\WindowsApps\Microsoft.Paint_<版本>_x64__<hash>` **命中** `microsoft.paint_*`（这个跨段是语义要求） |
| AC-12 | `C:\ProgramData\Microsoft\SomethingNew` 命中 `programdata\microsoft\*` → Windows 系统组件 conf 85。⚠️ 若 `SPEC-firstscan-autoclassify.md` §9.7 定了「指纹最低生效置信度 88」，则这条**不参与匹配**、该目录进 pending —— 本 AC 要按那条结论重写 |
| AC-13 | `C:\ProgramData\Intel Package Cache {1ceac85d-…}` **命中** `programdata\intel package cache {*}`；同路径再往下接一层 `\x}` **不命中**（`{*}` 走精确键，不跨段）。两条都在 `panzcli fingerprint check` 里 |
