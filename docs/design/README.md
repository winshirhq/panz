# 设计文档索引

2026-10-27 · 寄存器 Product / 平台 windows-desktop / 三轴 Variance=3 Motion=2 Density=7

## 交付清单

| 文件 | 内容 | 前端/宿主是否必读 |
|---|---|---|
| `design-tokens.json` | 全部 token 的机器可读定义（`$shared` 与 `$themes.dark/light`） | 前端必读，构建期可校验 |
| `design-tokens.css` | CSS 变量 + 基础应用（焦点、滚动条、reduced-motion、forced-colors、pointer:coarse） | 前端必读。**变量名与 `dashboard.html` 一致**（2026-11-16 对齐）；实现是抄进页面的 `<style>`，不是 `@import` —— 页面要嵌进 exe，多一个外部文件就多一条加载路径 |
| `DESIGN.md` | 9 节设计契约（主题 / 色彩 / 排版 / 组件 / 布局 / 层级 / 守则 / 无障碍 / 实现指南） | 全员必读 |
| `shell/windows-shell.md` | 标题栏、DPI、托盘、右键菜单、文本缩放、键盘落点（宿主层） | 宿主（Panz.App）必读 |
| `states/interaction-states.md` | 扫描流式刷新 / UAC 被拒 / 空状态 状态机 + 五态矩阵 + **目录树懒加载交互解法** | 前端必读 |
| `pages/01-home.md` | 首屏（应用榜）+ 首屏优先级调整建议 | 前端必读 |
| `pages/02-scanning.md` | 扫描中（首屏进行时态） | 前端必读 |
| `pages/03-dirtree.md` | 目录树 | 前端必读 |
| `pages/04-bigfiles.md` | 大文件 | 前端必读 |
| `pages/05-review-queue.md` | 复核队列（三档 + 网络出口二次确认） | 前端必读 |
| `pages/06-settings.md` | 设置（5 组） | 前端必读 |
| `pages/07-first-run.md` | 首次运行引导（3 步，可跳过） | 前端必读 |
| `pages/08-trend-and-elevation-delta.md` | **趋势面板（两条权限序列 + engine 台阶）+ NFR-7 提权差额解释 + keycap 组件**（2026-10-28 补缺口，原为零覆盖） | 前端必读 |
| `AUDIT-p0-and-gaps.md` | P0 门禁机械扫描结果 + 缺口清单（G-1~G-6）+ 懒加载解法 + 待裁决项 R-1~R-6 | 全员 |

## 六条不可协商（改动前先找我）

1. **The Steel Accent Rule**：强调色是冷钢蓝（深色 `#59A7E8` / 浅色 `#1A6CB8`），刻意避开 `#6366F1` 与 `#2563EB`；每屏可见使用 ≤ 2 处。
2. **Sign Before Color Rule**：增长/缩减必须同时带 `+` / `−` 符号，颜色只是冗余通道。
3. **The Number Must Be Defensible Rule**：每个大写数字旁有可追问的解释入口（口径、硬链接重复计量、为什么偏小）。
4. **The Native Menu Split Rule**：文件操作类右键菜单由宿主用 Win32 原生菜单绘制；删除只有「移到回收站」一条路，全产品不出现硬删。
5. **The Icon Carries Category Rule**：类别靠 Lucide 图标形状识别，色相只分 6 族且只着 16px 图标，不做行底色、不做大色块。
6. **The Three-Tier Tree Rule**：目录树层级展开才请求 + 展开前显示子项总数 + 分批追加不重建列表（见 `states/interaction-states.md` §5）。

## 未定项（需要评审 / 架构裁决，UI 已留位）

| 编号 | 未定内容 | 影响 |
|---|---|---|
| U-1 | 类别总数到底是 18 还是现行 12+2（UI 已按动态渲染设计，不硬编码） | 类别下拉与图标映射表 |
| U-2 | 停止扫描时「保留已扫部分」是否落为 `mode=partial` 快照 | NFR-6 delta 可比性 |
| U-3 | 宿主能否读到 Win11 系统文本缩放 `TextScaleFactor` 并注入 CSS | 是否用系统值当默认密度档 |
| U-4 | 内置云端服务的**域名**与**留存策略** | 二次确认对话框必须显示，未定时显示「未定」，不得省略 |
| U-5 | Lucide 锁定版本里 `recycle` / `triangle-alert` / `circle-help` 是否存在 | 图标名映射（DESIGN.md §4 已给新旧双名） |
| U-6 | 是否接受「内容区用 Lucide、宿主菜单用系统图标」这一对 Fluent 规范的偏离 | 平台一致性 |

## 2026-10-28 接手增补（不改任何已锁定项）

- **补缺口**：NFR-7 提权差额解释 / 两条 mode 序列的趋势呈现 / engine 切换台阶 —— 原为零覆盖，已在 `pages/08-trend-and-elevation-delta.md` 补齐。
- **追加 token**：`--chart-grid` / `--chart-axis` / `--chart-point-hollow` / `--chart-band` / `--chart-h` / `--chart-h-compact` / `--keycap-h`。前四个是已有 token 的别名，**不引入新色相**。两个 token 文件均只追加，既有取值零改动。
- **新增第七条不可协商**：**The Shape Before Color Rule（趋势图）** —— 两条权限序列靠**形状 + 线型**区分（实心/空心、实线/虚线），不靠颜色；跨 mode 不连线并画断点标签。理由：颜色是唯一会被色觉障碍与单色打印同时打掉的通道，而本产品的核心资产是「这个数字能不能信」。
- **待裁决**：R-1 ~ R-6 见 `AUDIT-p0-and-gaps.md` §八。
