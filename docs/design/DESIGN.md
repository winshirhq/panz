# Panz DESIGN.md

> 生成日期：2026-10-27 | 基于：ADR-001（v2 修订）+ 现有 dashboard.html 口径资产
> 三轴刻度：Variance=3 / Motion=2 / Density=7
> 寄存器：**Product**（设计服务产品，标杆是赢得熟悉感）
> 平台轴：**windows-desktop**（Win32 原生窗口 + WebView2 内容区；规范书 = Windows 11 Fluent/Win32 指引，向下兼容 Win10）

## 1. Visual Theme & Atmosphere（视觉主题与氛围）

- 视觉主题关键词（5 个）：**冷钢、可核对、密集、克制、原生**
- 氛围描述：一台仪器，不是一个落地页。中性灰阶承担 90% 的画面，单一钢蓝只出现在两处（主操作、当前选中），所有颜色都服务于「这个数字能不能信」。没有渐变、没有发光、没有玻璃卡片 —— **唯一例外是标题栏底**：一条固定的 16 段横向渐变（深紫 → 深蓝）叠一层自上而下的压暗，做成一条有厚度的玻璃条。它不跟随壁纸、不跟随系统主题色，就是画死的底。Acrylic 本身仍然只留给瞬时浮层。
- 对标品牌与取法：
  - **WizTree**（同品类，直接对手）：取它的「资源管理器式熟悉感 + 行内占比条 + 原生右键菜单」；弃它的「965px 最小窗口宽度、8 色文件类型彩虹、Treemap 当主视觉」。
  - **TreeSize Free**（同品类）：取它的「大小数字排在文件夹名前面、行背景占比条、舒服的行距、统一单位」；弃它的「老式树形 + 饼图、付费墙弹窗打断扫描」。
  - **Linear / Raycast**（交互层，不是视觉层）：取「键盘优先、Ctrl+K 命令面板、32/40px 行节奏、tabular-nums 数值、空状态一句话带人格、120–180ms 状态动效」；不取它们的品牌外观（Linear 的紫是它的身份，照搬就是 clone）。
  - **Windows 11 原生规范**（平台层，优先级最高）：标题栏 32px、窗口圆角 8px、控件圆角 4px、密集网格 0 圆角、Segoe UI Variable、层级靠底色差而非投影、高对比度主题与文本缩放必须响应。
- 三条不可协商的产品气质：
  1. **数字必须可追问**（每个大写数字旁边都有解释入口，尤其是硬链接重复计量那 13.634 GB）。
  2. **不完整必须说出口**（UAC 被拒、扫描进行中、delta 不可比，都不许伪装成完整结果）。
  3. **删除只有一条路：回收站**（产品不做硬删，UI 里也不出现「永久删除」这个词）。

## 2. Color Palette & Roles（色彩与角色）

### A1-identity
| Token | 深色 | 浅色 | 角色 |
|---|---|---|---|
| `--bg` | `#14161B` | `#F4F5F7` | 渐变淡出后的兜底基色（整窗背景由 `--bg-2d` 承担） |
| `--surface` | `rgba(255,255,255,.045)` | `#FFFFFF` | 卡片 / 面板。深色半透明，整窗渐变透上来 |
| `--surface-solid` | `#1C1F26` | `#FFFFFF` | 浮层 / 弹窗 / 吸顶表头 —— 必须吃掉背后的一切 |
| `--surface-2` | `rgba(255,255,255,.03)` | `#F7F8FA` | 表头 / 分段控件 |
| `--surface-3` | `rgba(255,255,255,.06)` | `#f0f1f3` | 小色块的底（盘符方块） |
| `--fg` | `#E7E9EE` | `#1A1D21` | 主文本 |
| `--muted` | `#8A929E` | `#5F6771` | 表头 / 说明 |
| `--accent` | `#59A7E8` | `#1A6CB8` | 唯一强调色 |
| `--border` | `rgba(255,255,255,.085)` | `rgba(20,32,52,.12)` | 1px hairline |

### A2-semantic
`--success` / `--warn` / `--danger`，外加本产品专属的 **`--growth` / `--shrink`**（近 7 天涨跌）和 **`--todo`**（「待办」黄：未归类 / 无主那几行 —— 语义是「还没人判过」，跟 warn 的「结果有瑕疵」分家）。

### B-slot 别名
`--fg-2`、`--meta`（三级信息，时间戳）、`--border-soft`（行分隔线）、`--accent-soft`、`--accent-hover` / `--accent-active`、`--accent-wash` / `--accent-wash-hi`（标题栏按钮的 hover / 选中底；卷切换器只有深色用它，浅色是实心 `--accent` + `--accent-on` 白字）、`--accent-ring`（选中 / 聚焦环的 `box-shadow` spread，半透明主色 —— **不要拿 `--accent-soft` 当阴影色**，深色下它是实色 `#1B2A38`，比页面渐变还暗，做环就是蓝边外套黑框）。

### C-extension（项目专属）
- `--series-used` / `--series-alloc`：趋势图两条主趋势线（已用 / 可用）。第三条「预留存储」走右轴、用 `--chart-5`（紫）。卡片上的数字走 `--fg-2`，与「NTFS 元数据」同一档。
- `--series-hidden`：**已停用**（2026-12-07 趋势图去掉「隐藏」那条线 —— 它是余数，看不出是读不到的目录在动还是没量到的元数据在动）。变量留着给旧稿对照，新界面别用。
- `--cat-sys` / `--cat-dev` / `--cat-media` / `--cat-net` / `--cat-game` / `--cat-other`：类别色。

### 命名规则（写进实现，前端照做）
1. **The Steel Accent Rule**：强调色是冷钢蓝（色相约 206°），刻意避开 `#6366F1`（Tailwind 默认靛蓝）、`#2563EB`（默认蓝）与任何紫粉区间。深色主题下 accent 填充上用**深色字** `--accent-on: #0B1119`，浅色主题下用白字。
2. **每屏强调色 ≤ 2 处**：首屏的两处是「扫描/重新扫描」主按钮 与 「去复核」行动按钮。其余一切选中态、进度条、链接，能不用 accent 就不用（用 `--surface-2` 或 `--fg` 字重解决）。
3. **Hairline First**：卡片、列表、面板一律 1px `--border`，无 `box-shadow`。阴影只给两个瞬时浮层（`--shadow-menu` / `--shadow-modal`）。
4. **The Icon Carries Category Rule**：类别由 **Lucide 图标形状** 承担主标识，色相只是二级分组（6 族，不是 18 色）。类别色**只允许**出现在 16px 图标着色与 1px chip 描边上，**禁止**做行底色、大色块、进度条填充。
5. **No Rainbow Size Rule**：占用大小的视觉编码只有「条的长度」，没有「条的颜色」。所有占比条统一用 `--accent`（或中性 `--meta`），长度编码大小。
6. **Sign Before Color Rule**（无障碍硬要求）：增长/缩减**必须同时带 `+` / `−` 符号**（`+18.4 GB` / `−3.2 GB`），颜色只是冗余通道。符号在数字左侧，紧贴数字。
7. **无紫→粉渐变**：主视觉不存在任何渐变。唯一允许的非纯色是趋势图折线与占比条的单色填充。

## 3. Typography（排版）

- **字体栈（不用 Inter）**：
  ```
  --font-ui:   "Segoe UI Variable Display", "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", "Microsoft YaHei", system-ui, sans-serif;
  --font-body: "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", "Microsoft YaHei", system-ui, sans-serif;
  --font-mono: "Cascadia Mono", "Cascadia Code", "Consolas", "Sarasa Mono SC", "Microsoft YaHei", monospace;
  ```
  选 Segoe UI Variable 的三条理由：(a) Windows 桌面原生的正确字体，与标题栏、系统对话框、右键菜单同脸；(b) 零体积（不用往 AOT 单文件里嵌字体，也不用 CDN）；(c) 中文回退是微软雅黑，不用为 CJK 再挂一套 Noto。**代价与处置**：Segoe UI Variable 只在 Win11 存在，Win10 回退到静态 Segoe UI，因此字重收敛到 400 / 600（见下）。
- **字重（对 400/510/590 规范的显式偏离）**：只用 **400 / 600**。`510` 与 `590` 在 Win10 的静态 Segoe UI 下会回退或合成，同一个标题在 Win10 / Win11 上会是两种粗细。桌面应用不能接受这种分裂，故用 600 承担「强调」与「宣告」两级。
- **字号阶梯**（px，桌面 epx；8 级）：`11 / 12 / 14 / 16 / 20 / 24 / 28 / 32`。正文与表格行 **14px / 20px 行高**（Windows 生产力应用标准值，不是网页的 16px）。
- **行高**：正文 1.43（14/20），标题 1.2–1.3，密集表格行 26px 固定。
- **字距**：正文 `0`；11–12px 辅助文字 `0.01em`；全大写英文标签 `0.06em`；24px 及以上标题 `-0.01em`。
- **数字排版（关键）**：所有大小、百分比、计数字段加 `font-variant-numeric: tabular-nums`。扫描流式刷新时数字位数变化不允许让整行抖动。
- **数值格式（统一单位，不混排）**：同一列内单位统一，单位写在列头（如「占用 (GB)」）。GB 保留 1 位小数（`612.4`），MB/KB 取整数。`0.0 GB` 不显示为 `0`。
- **路径排版**：`C:\Users\…\node_modules` 中间省略（保留头尾），完整路径进 `title` 与右键「复制路径」。

## 4. Components（组件规范）

### 按钮（圆角 4px，高度 32px，padding 0 12px，图标 16px）
| 变体 | 默认 | Hover | Active | Disabled |
|---|---|---|---|---|
| Primary | `accent` 底 + `accent-on` 字 | `accent-hover` | `accent-active` | `surface-2` 底 + `meta` 字 |
| Secondary | 透明 + 1px `border` + `fg` 字 | `surface-2` | `surface-3` | 同上 |
| Ghost | 透明 + `muted` 字 | `surface-2` | `surface-3` | 同上 |
| Destructive | `danger` 底 + `#fff` 字 | 变深 8% | 变深 14% | 同上 |

- 文字一律「动词 + 宾语」：`扫描 C 盘`、`以管理员重新扫描`、`移到回收站`、`归属到…`，不写 `确定` / `提交`。
- 所有异步按钮必须有 Loading 态（按钮内 16px Loader2 + 文案保持原宽，禁止文字变短导致按钮跳宽）。
- 破坏性操作（移入回收站）走二次确认对话框，对话框标题写明对象数量与总大小（**不是**「确定删除吗」）。

### 输入框
默认 `surface` 底 + 1px `border`；Focus 时 1px `accent` 边框 + 无 glow；Error 时 1px `danger` 边框 + 字段下方 12px `danger` 文案（**错误贴着字段，不放页面顶部**）；Disabled `surface-2` + `meta` 字。高度 32px，圆角 4px。

### 卡片 / 面板
`surface` 底 + 1px `border` + 圆角 6px + 内边距 16px。**无阴影**。
可点击的整卡，hover 只给两样：`transform: translateY(-1px)` 抬起 + 边框提到 `--border-hover`。
**不动底色** —— 卷卡片选中后要和下方趋势面板同底色，底色一变接缝当场断（见下一节）。

### 卷卡片（总览页顶部那排）— 2026-11-17 定稿
选中卡与趋势面板**同底色**（都是 `--surface`），靠三样表达，不加整圈彩框：
顶边 2px `accent`、盘符方块实心、底角削平后往下长 15px 坐进面板。

拆成两个类，别合并：
- `.on` —— 顶边条 + 盘符方块，任何情况都成立
- `.on.connect` —— 「长进面板」那套几何，**只给最后一行的选中卡**。换行时第一行那张一长出去就压到第二行卡片的顶边上了；面板顶角要不要拉平按实际边缘算，不按 index。

宽度：列数 = `min(盘数, 4, 按可用宽度放得下几列)`，卡片宽度只由列数决定。
没换行时铺满后封顶 365px（2 块盘不被拉成一根条）；换行了取消封顶吃满剩余宽度。

阈值：85 / 95 两档，条、百分比、盘符方块共用。**阈值色优先于选中色** —— 快满的盘被选中时条和数字仍是橙 / 红，选中身份交给顶边条和盘符方块。
盘符方块未选中用 `--warn-soft` / `--danger-soft` 打底，选中换实色。

趋势面板常驻：再点一次已选中的卡不做任何事（2026-11-17 起取消「取消选中 / 收起面板」）。

### 列表行
- Top 应用榜 40px：16px 类别图标 / 应用名（600 字重，14px）/ 占比条 / 占用（tabular-nums，右对齐）/ 近 7 天（带 `+` `−`）。
- 目录树 / 大文件 26px（密集，`--row-dense`）：缩进 16px/层，chevron 16px，路径为主列。
- 选中行：`surface-2` 底 + **左侧 2px accent 竖条**（允许，因为它是选中态指示而非装饰边条；但同屏只允许一个选中态）。
- 禁止：`border-left: 3px solid accent` 这种彩色装饰边条。

### 虚拟磁盘说明（VhdNote）— 2026-10-28 新增，v1.0 必须有的兜底

**背景（这是真实盲区，不是边角）**：Docker Desktop（WSL2 后端）的占用几乎全在一个 `ext4.vhdx` 文件里。我们能正确给出「Docker ≈ 70 GB」—— 这恰恰是我们相对 WinDirStat 类工具的优势（它们会把这 70 GB 塞进用户目录名下）—— 但**下钻到底只有一行，看不到里面是哪些镜像 / 层**。

v1.0 **不承诺穿透**，但**必须明确识别并说明**，否则用户会认为是我们算错了。**答错比不答更糟。**

两层渲染：

| 层 | 位置 | 形态 |
|---|---|---|
| 文件级 | 大文件视图行 / 目录树文件行 | 文件名后一个**纯文字 chip** `虚拟磁盘`（`--surface-2` 底 + 1px `--border` + 4px 圆角 + 11px `--fg-2`，**不带图标** —— 密集行里多余图标是噪音）。完整说明在抽屉里 |
| 容器级 | 任一列表底部（Top 榜抽屉的应用目录列表 / 目录树上一层 / 大文件筛选结果） | 一行 `--surface-2` 底 + 16px `hard-drive` 图标 + 文案（11px `--fg-2`） |

文案三层，缺一不可：

- `这是虚拟磁盘文件，它在 NTFS 上占的就是这个数。`
- `里面的内容（镜像、层、发行版根分区）无法枚举，所以这里看不到下文了。`
- 数量 > 1 时补一行：`其中 N 个虚拟磁盘文件共 XXX GB，占本层 YY%。`

规则：

1. **扩展名清单由宿主规则层下发**（`.vhdx` / `.vhd` / `.vdi` / `.vmdk` 等），**前端不硬编码** —— 与「类别由 Core.Rules 动态渲染」同源。
2. 第一句必须说清「**这个数本身是对的**」。只说「无法枚举」会让用户以为是缺失值，而它其实是一个准确的 NTFS 占用数。
3. **不许**写「即将支持」「敬请期待」「我们正在优化」—— 不承诺的事不写在 UI 上。
4. **删除二次确认必须额外加一句**：`这是虚拟机或容器的虚拟磁盘，删掉会连带删掉里面的全部内容。`（回收站路径不变，仍然没有硬删）
5. **不许**给虚拟磁盘任何特殊颜色或占比条，也**不许**把它算作「磁盘」进卷切换器 —— 它是文件，不是卷。

### 徽标 / Chip
圆角 4px 或 pill，12px 字，高度 20px。类别 chip = 1px 类别色描边 + 类别色图标，底色透明（不做实底 chip，避免彩虹）。

### 进度
扫描进度条高 3px，贴窗口顶部（工具栏下沿），`accent` 填充。旁边一行 12px 文案给**枚举计数**（`65,700 / 81,000 个目录`），不是百分比装样子。

### Toast / Banner
- Toast：右下角，`surface` + 1px border + `shadow-menu`，160ms 进场，4s 自动消失，可手动关。
- Banner（持久）：扫描降级、delta 不可比这类「结果有瑕疵」的信息，用**常驻 banner**（不是 toast），`warn-soft` 底 + 1px `warn` 描边 + 16px AlertTriangle，直到下次成功的完整扫描才消失。

### 图标（Lucide，锁定一套）
- 24×24 网格，`stroke-width: 1.5`，`stroke-linecap/linejoin: round`，`stroke: currentColor`，`fill: none`。
- 渲染尺寸只有 **16 / 20 / 24** 三档。离线内联（走 `lucide-static` 原始 path，打进 EmbeddedResource），不引 CDN，不混第二套。
- 图标名以锁定的 lucide-static 版本目录为准；Lucide 0.4xx 有批量改名（如 `alert-triangle` → `triangle-alert`，`help-circle` → `circle-help`），实现时按版本核对，语义按下表锁死：

| 语义 | 首选名 | 旧名（若版本较老） | 尺寸 |
|---|---|---|---|
| 首次扫描 | `scan-search` | `search` | 20（按钮内） |
| 重新扫描 | `refresh-cw` | `refresh-cw` | 16 |
| 打开位置 | `folder-open` | `folder-open` | 16 |
| 查看明细 | `eye` | `eye` | 16 |
| 展开 / 折叠 | `chevron-right` / `chevron-down` | 同 | 16 |
| 移到回收站（强制非硬删） | `trash-2`（若版本有 `recycle` 则用 `recycle`） | `trash-2` | 16 |
| 增长 / 缩减 | `trending-up` / `trending-down` | 同 | 16 |
| 磁盘切换 | `hard-drive` | `hard-drive` | 16 |
| 智能复核 | `sparkles` | `sparkles` | 16 |
| 待归属（未识别） | `package-open` | `package-open` | 16 |
| 复核队列 | `list-todo` | `list-todo` | 16 |
| 设置 | `settings` | `settings` | 20 |
| 搜索 / 筛选 | `search` / `filter` | 同 | 16 |
| 警告 | `triangle-alert` | `alert-triangle` | 16 |
| 加载中 | `loader-2` | `loader-2` | 16 |

类别图标（12 类 + 兜底）：云同步占位 `cloud`、硬件驱动 `cpu`、缓存与临时 `archive`、社交与通讯 `message-circle`、办公与文档 `file-text`、影音与图像 `film`、游戏 `gamepad-2`、浏览器 `globe`、开发工具 `terminal`、系统工具与安全 `shield`、系统组件 `blocks`、用户数据 `folder-open`、其他 `package-open`。
**类别总数未定**：UI 必须按数据动态渲染类别（来自 Core.Rules），不得硬编码 18 个格子；没有图标映射的类别回退到 `package-open` + `--cat-other`。

## 5. Layout & Spacing（布局与间距）

- 间距基准 **4px 网格**：`4 / 8 / 12 / 16 / 20 / 24 / 32 / 40 / 48 / 64`。禁止 5 / 13 / 22 这类值。
- 圆角：`2 / 4 / 6 / 8 / pill`。**8px 是硬上限**（卡片不得超过，避免 AI 味过圆）。
- 窗口：默认 1360×800（启动尺寸，之后页面宽度跟窗口走），最小 820×560 —— 都是 CSS 像素，树面板高度跟窗口走，实现在 `docs/design/shell/windows-shell.md`。内容左右内边距 16px，窗口 ≥1280px 时 24px。
- **不分栏导航**：没有左侧 Sidebar。导航只有一行「视图切换器」（应用榜 / 目录树 / 大文件，WinUI 的 SelectorBar 形态），36px 高，左对齐，位于环比条下方。设置走右上角齿轮。
- 首屏垂直节奏（900px 客户区内**不滚动**，这是硬指标）：
  `工具栏 44 → 卷头 84 → 环比条 56 → 视图切换 36 → 榜头 28 → Top 8 × 40 = 320 → 待归属 76 → 状态栏 28`，合计约 700px + 间距。
- 窗口宽度断点（按窗口宽度，不按设备）：`≥1440` 三列（榜 + 右侧明细抽屉常驻）/ `1024–1439` 两列 / `720–1023` 单列，待归属折叠为一行 / `<720` 不允许（系统最小窗口宽）。
- 栅格：内容区不用 12 列网格；表格用 `grid-template-columns` 显式列（路径 `1fr` 可伸缩，数值列固定 `96px` / `112px`）。

## 6. Depth & Elevation（深度与阴影）

- **层级靠底色差，不靠投影**（Windows tonal elevation）。`bg → surface → surface-2 → surface-3` 四级足够。
  深色下这四级都是**半透明白**叠在整窗渐变上，读作「同一张底上盖了几层白」，颜色跟着所在位置的
  背景走（左上偏紫、右下偏青）；浅色保持不透明白，四级差靠边框和阴影承担。
- **透明度叠不出遮挡**。浮层、弹窗、吸顶表头必须用 `--surface-solid`；「拿面板色擦掉一条边框」
  这类写法也得用实色，半透明会叠两次 alpha，擦不掉反而多一道亮线。
- **整屏表格页（规则页）例外，整块用实色面板**。那一页里是吸顶表头（必须不透，行会从底下滚过）、
  输入框、次要按钮、计数标签 —— 全是实色中性灰。面板一透，每一样都比面板暗一档，
  表头成一条横贯整行的深色带，输入框成一片带淡边的黑洞。概览 / 详情页的卡片是信息块，
  透出渐变有意义；规则页是工作面，稳定压倒透。
- 阴影只有两个值：`--shadow-menu`（右键菜单、下拉）、`--shadow-modal`（对话框、抽屉）。
- 卡片、列表、面板**零阴影**。
- z-index：`sticky 10 / dropdown 100 / drawer 200 / scrim 290 / modal 300 / toast 400`。
- Acrylic / 毛玻璃：只用于**宿主绘制的瞬时浮层**（右键菜单、下拉）。WebView 内容区不做 `backdrop-filter`。

## 7. Do's & Don'ts（设计守则）

### Do
1. 首屏第一行是这台机器的真实数据（`C 盘还剩 319 GB`），不是欢迎语。
2. 每个数字旁有可追问的解释入口（口径、硬链接重复计量、为什么偏小）。
3. 扫描中、UAC 被拒、delta 不可比，一律明说，不用完整结果的措辞。
4. 数字 tabular-nums + 统一单位 + 右对齐。
5. 类别靠图标，颜色只做 6 族二级分组。
6. 所有删除都写「移到回收站」，二次确认里写清数量与大小。
7. 键盘可达：Ctrl+K 命令面板、Ctrl+F 筛选、↑↓ 移动、→ 展开、← 折叠、Enter 打开位置、F5 扫描、Esc 取消。
8. 骨架屏是静态块（不做 shimmer 动画，8 万行扛不住）。

### Don't
1. 不用 emoji 当功能图标（零例外）。不引第二套图标库。
2. 不用渐变（主视觉、按钮、卡片、文字都不用；`background-clip: text` 禁用）。
3. 不用紫→粉任何组合，不用默认靛蓝 `#6366F1` 当强调色。
4. 不用 `border-left: 3px` 彩色装饰边条；不用发光边框；不用装饰性毛玻璃。
5. 不用卡片套卡片、不用「图标 + 标题 + 正文」的等尺寸卡片网格无限重复。
6. 不写「欢迎使用 Panz」「一站式磁盘管理」「智能化分析」这类空洞占位。
7. 不用 `cubic-bezier(0.68,-0.55,0.265,1.55)`，也不用任何 >200ms 的动效。
8. 不只靠颜色区分增长与缩减（必须带 `+` / `−`）。
9. 不出现横向滚动条；不写死像素宽度；不禁用文本缩放。
10. 不用全屏/整面板遮罩 spinner 阻塞交互。

## 8. Responsive & Accessibility（响应式与无障碍）

- **主题**：默认深色，三态可选（跟随系统 / 浅色 / 深色）。宿主下发 `setMode('auto' | 'light' | 'dark')`，前端用 `prefers-color-scheme` 解析 auto 并监听系统切换；宿主自己只在启动瞬间读 `AppsUseLightTheme` 来定标题栏颜色，不参与页面配色。设置提供三态，切换不重绘整页，只换 CSS 变量。
- **DPI**：宿主声明 Per-Monitor DPI Awareness v2；WebView2 自动按缩放比渲染，前端**不得**按 DPI 手动改 px。位图/托盘图标按 `1x/1.25x/1.5x/2x` 出多档。
- **文本缩放**：Win11 的系统文本缩放（100–225%）**不传给 WebView2**（未定：宿主能否读到 `UISettings.TextScaleFactor` 并注入，需架构确认）。UI 侧提供自己的三档密度：紧凑（正文 13px）/ 标准（14px）/ 宽松（16px + 行高 34px），写在设置里。
- **对比度**：正文对底色 ≥ 4.5:1，图标与 UI 组件 ≥ 3:1。深色主题下 `--muted #8A929E` 对 `--bg #14161B` 约 6.4:1，`--accent #59A7E8` 约 6.9:1。
- **焦点**：`:focus-visible` 用 2px accent 环，鼠标点击不出现。命令面板与对话框内焦点锁定，Esc 关闭并把焦点还给触发元素。
- **高对比度**：`@media (forced-colors: active)` 下所有 token 落回 `CanvasText / Canvas / Highlight / GrayText`（已在 design-tokens.css 内实现）。
- **动效**：`prefers-reduced-motion: reduce` 下全部降到 1ms（已在 CSS 内实现）。
- **触摸**：`@media (pointer: coarse)` 下命中区 32px → 44px，密集行 26px → 32px。
- **五态覆盖**：每个视图（应用榜 / 目录树 / 大文件 / 复核队列 / 设置）都必须有 Loading / Empty / Error / Populated / Edge 五态设计（见 `states/interaction-states.md`）。
- **键盘焦点顺序**：工具栏 → 卷头操作 → 视图切换 → 列表（单行 tab stop + 方向键漫游，不是每行一个 tab stop）。

## 9. Agent Implementation Guide（实现指南）

### 前端（web/，原生 JS，零 CDN，产物打进 EmbeddedResource）
1. 先引 `design-tokens.css`，再写组件样式。**样式里不允许出现裸 hex**（`#fff` / `#000` 除外），CI 可加一条正则卡。
2. 图标：从 `lucide-static` 取 path，**离线内联成 SVG symbol 表**（一个 `<svg><symbol>` 表 + `<use>` 引用），避免 8 万行场景里重复大段 path 字符串。
3. 虚拟滚动自己写：固定行高（`--row-dense` 26px）+ `scrollTop / rowHeight` 算窗口 + 上下各 20 行 buffer + `contain: strict`。不引框架（ADR 要求单文件、离线、AOT 包体）。
4. 榜单重排用 FLIP（先记录 `getBoundingClientRect`，改 DOM 后用 `transform: translateY` 反向补偿再过渡），只用 `transform`，**不动 `top / height / margin`**。
5. 流式更新节流：宿主每 200ms 推一批增量；前端收到后只改数字与顺序，**每帧最多一次 DOM 写入**（`requestAnimationFrame` 合并），禁止每条数据一次重排。
6. 所有进出 WebView2 的数字用 `Intl.NumberFormat` 格式化，单位换算放在宿主侧（口径是产品命门，前端不自己算 GB）。
7. 已知坑：8.1 万目录一次性 JSON 约 10 MB 会卡死 Chromium 主线程，**任何单批消息体不得超过 200 条 / 256 KB**；超了必须分页（ADR-001 硬约束）。

### 宿主（Panz.App，Win32）
见 `shell/windows-shell.md`：标题栏、托盘、DPI、右键菜单、窗口状态持久化。

### 与口径相关的实现红线
- 前端**不得**自行做 `占用 − 硬链接` 这类减法（ADR-001 坑 2）。
- 前端**不得**在 `delta === null` 时自己猜一个值，必须渲染「本次变化量不可比」（NFR-6）。
- 前端**不得**把「大小」和「占用」两个词混用，UI 文案统一叫 **占用**。
