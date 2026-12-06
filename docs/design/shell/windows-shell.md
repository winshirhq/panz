# 桌面外壳规范（Win32 宿主层）

> 这一层不在 WebView2 里，前端写不到，但用户看得见。设计师给规格，架构/前端按此实现。
> 覆盖：窗口边框与标题栏、DPI、托盘、右键菜单、窗口状态持久化、通知。
> 依据：Windows apps 官方设计指引（标题栏 32px、Mica、Acrylic 只用于瞬时浮层、Win32 标题栏不自动跟随深色、文本缩放 225%、DPI epx）。

## 1. 窗口与标题栏

| 项 | 规格 | 理由 |
|---|---|---|
| 标题栏 | **保留系统绘制的非客户区**（不把 WebView 扩展进标题栏） | AOT + 纯 Win32 下自绘标题栏要重写命中测试、Snap Layouts 悬停、系统菜单、DPI 下的 caption 按钮布局，成本高且易碎。Snap Layouts 与系统菜单自动可用 |
| 标题栏高度 | 32px（系统值，不自定义） | Win11 标准 |
| 深色标题栏 | 启动时按系统主题设 `DWMWA_USE_IMMERSIVE_DARK_MODE`（Win10 1809+ 支持） | **Win32 标题栏不会自动跟随深色主题**，不处理就会出现「深色内容 + 亮色标题栏」 |
| 窗口图标 | 16×16（另备 32/48/256 用于 Alt-Tab 与任务栏） | 官方：窗口图标 16×16，距左 16px |
| 窗口标题 | `Panz`，后面不拼卷名（卷名在内容区工具栏里） | 标题栏文本随窗口宽度截断，不该承载状态 |
| 圆角 | 不自定义窗口边框与阴影（让系统自己圆角） | 自定义边框会让系统放弃圆角 |
| 默认尺寸 | 宽 = 页面内容 1360 CSS + 两侧各 40，再按 DPI 折成物理像素（150% 缩放下是 2160）；高 = 工作区 72%，且不小于设计值 800 CSS | 高的富余部分是可见行数，所以不封顶。比例 2026-11-22 由 78% 降到 72%（启动别占掉大半个屏）。**`CreateWindowExW` 收物理像素，页面是 CSS 像素，两者之间必须过一次 `GetDpiForSystem`**。2026-11-25 起页面不再限宽（`.wrap` 的 1360 上限已删），上面这两个数只决定**启动**窗口多大，拖宽之后页面跟着走 |
| 最小尺寸 | 820×560 CSS：`WM_GETMINMAXINFO` 里填 `ptMinTrackSize`，按 `GetDpiForWindow/96` 折成物理像素 | 宽再小顶栏会折行、卡片落不进两列。高度刻意留低：三视图面板的高度是 `.tree-wrap{max-height:calc(100vh - 230px)}`，跟着窗口走，窗口矮只是少显示几行，不会出现「滚到底面板还被切掉」，所以不需要用最小尺寸去硬保完整显示（1366×768 类机器会被顶出屏幕）。另外两处也夹一次下限 —— 启动尺寸被小屏等比压缩后、还原上次窗口状态后，因为 `SetWindowPos` 不套这个下限，只有用户拖窗口才走 `WM_GETMINMAXINFO`；工作区比下限还小时以工作区为准 |
| 状态持久化 | 关闭时记窗口位置/尺寸/最大化态/当前卷/当前视图，下次还原；多显示器下若坐标在已拔出的显示器上则回落到主屏居中 | 工具型应用每天开，位置记忆是体感的一部分 |

**工具栏放在内容区**（44px），不放标题栏。原因：标题栏里塞控件要处理非客户区命中测试，且在 720px 窄窗口下标题栏会挤爆；内容区工具栏可以随宽度折叠。

## 2. DPI 缩放

- 宿主声明 **Per-Monitor DPI Awareness v2**（`SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)`，Win10 1703+）。
- WebView2 会随 DPI 自动缩放内容，前端**不得**按 DPI 手动改 px / 不得用 `zoom`。
- 托盘图标与通知图标按 `16/20/24/32/40/48/64` 出多档位图（16 为基准，其余按系统要求）。
- 跨屏拖动时（100% → 150%）窗口尺寸按系统消息调整，内容区重排由 CSS 断点接住。

## 3. 系统托盘

- 图标：16×16（基准），单色 + 当前主题适配（深色浅色各一版）。
- **左键单击** = 显示 / 隐藏窗口（隐藏时保留进程，因为要接计划任务与后台采集）。
- **右键** = 系统菜单：`打开 Panz` / `扫描 C 盘` / `扫描 D 盘`（卷列表来自数据）/ `上次结果` / `退出`。
- 关闭按钮（标题栏关闭按钮）= **直接退出进程**。
  - 曾经改成过「只隐藏窗口、5 分钟后才退出」，想靠减少 WebView2 会话数来压 ctfmon 累积
    （当时归因成「每回收一次会话泄漏 4.3 MB」，这个归因 2026-11-30 被推翻，见下面「已根治」那段）。
    但隐藏驻留实测要占 143 MB 专用工作集（宿主 11 + WebView2 131），官方 `TrySuspendAsync`
    压不下去（142.2 → 148.0 MB）。2026-11-29 撤回。
  - 「只留宿主进程、每次重建 controller」实测也会让 ctfmon 涨（同一进程、每轮一个新 controller，
    25 → 30 → 40 MB 后崩，`spike/S2-ControllerCycle`）。现在知道那是每轮重新激活窗口、
    Chromium 每轮收 `WM_SETFOCUS` 导致的，不是 controller 数量本身。换 composition 之后这条也
    不成立了（同进程连续开关零累积），但「关了就走」保持不变 —— 隐藏驻留那 143 MB 本来就不划算。
  - ctfmon 累积（2026-12-01 **已根治**）：Chromium 为每个 WebView 建一次 TSF document context
    （约 4 MB、ctfmon 不释放），条件是「页面被真实鼠标点击过 + 之后一次失焦→恢复」，每会话恰好一次。
    窗口型 controller 下 Chromium 有一个真实尺寸的子窗口，它被激活收 `WM_SETFOCUS` 时触发这笔账；
    换成 **`ICoreWebView2CompositionController`（visual hosting）** 之后 WebView 不再有子窗口，
    页面画在 DirectComposition 的 visual 上，那笔账整个消失。
    实测（每轮外部归零、判据私有提交 + PID）：窗口型 S3 同页面同动作 +7.4/+7.4/+5.0；
    composition S4 +0.0/+0.1/+0.0；Panz 本体 4 轮点击+失焦聚焦 5.08 → 5.11，PID 不变；
    连续 8 轮不归零 5.2 → 5.1。
    11-30 的「每次 `WM_ACTIVATE` 后 Post `MoveFocus`」只是把记账推迟到「点过页面后的第一次切回」，
    不是根治；那条代码现在只负责「页面加载完拿到文档焦点」。
    11-30 及之前「按 controller 计费 / 宿主侧无解」的归因都不准，作废。
  - composition 之后原本由 Chromium 子窗口干的三件事落到宿主（`WebViewHost`）：
    **鼠标** `WM_MOUSEMOVE/LBUTTON*/RBUTTON*/MBUTTON*/WHEEL` → `SendMouseInput`（客户区物理像素）。
    **三个容易漏的东西**（2026-12-03 补，缺任何一个拖动类交互就不工作）：
    ① 键状态要如实传 `virtualKeys` —— 官方示例是 `GET_KEYSTATE_WPARAM(wParam)`，它和 Win32 的
    `MK_*` **位值不同**，必须逐位映射；② 按下后 `SetCapture`、松开 `ReleaseCapture`，判据一律用
    `GetCapture()`，别自己记标志；③ **有捕获时不许发 LEAVE**（`WM_MOUSELEAVE`、心跳兜底两处都要
    跳过），鼠标出窗转发 LEAVE 会让 Chromium 认为指针离开视口，拖动当场停在原地 —— 松手时再用
    `ResetAfterDrag` 按真实光标位置补一刀。少了这几样，滚轮 / 单击 / hover 都正常，只有
    「按住 + 移动」（滚动条拇指、文本拖选、页面内拖拽）出问题，表现特别像「滚动条坏了」。
    **光标靠 `CursorChanged` 事件推**（`CoreWebView2CompositionControllerEvents`），只靠
    `WM_SETCURSOR` 的话「页面自己改光标」的情况（中键自动滚动）要等鼠标再动一下才生效。
    取光标要**两条路都走**：`SystemCursorId` 配 `LoadCursorW(nullptr, IDC_*)`；为 0 时退回
    `Cursor`（HCURSOR）—— 中键自动滚动的四向箭头是 Chromium 自绘的（`kMiddlePanning`），
    **没有系统 ID**，只走前一条永远设不上。
    `WM_LBUTTONDBLCLK` 目前仍未转发，页面内 `dblclick` 没验过。
    **触摸 / 笔走 `WM_POINTER*` → `SendPointerInput`，不能拿鼠标那条路糊**：不处理
    `WM_POINTERDOWN` 时系统会把触点提升成一条合成的 `WM_LBUTTONDOWN`，手指一动提升立刻取消
    （它判定成滑动手势），表现是「点得动、拖不动、页面也不跟手滚」。处理了就必须 `return 0`
    （交回 `DefWindowProc` 等于告诉系统「我不要」，它会再合成一遍鼠标消息）；
    `pointerType == PT_MOUSE` 的要放过去，鼠标有自己的那条路。`ICoreWebView2PointerInfo`
    只能靠 `Environment.CreateCoreWebView2PointerInfo()` 造空壳再自己填（库里那个
    `...FromPointerId` 扩展要实验接口），字段从 `GetPointerInfo` 的 `POINTER_INFO` 原样搬。
    **但位置字段不能原样搬**：`ICoreWebView2PointerInfo` 要求所有 point / rect 都是
    **相对 WebView 的物理坐标**，`*Raw` 也不是屏幕坐标（只是「未对齐的原始采样」）。
    把屏幕值直接填进去，表现是「滑动正常、点击整体偏窗口在屏幕上的偏移量」——
    滑动只算增量所以看不出来。himetric 要先用 `GetPointerDeviceRects` 的两个矩形
    把客户区原点换成 himetric 再整体减；这两个 rect 同时要填进 `PointerDeviceRect` /
    `DisplayRect`（WebView2 拿它们替代 win32 的 `sourceDevice`）。
    **光标** `CursorChanged` → `SetCursor`；**非客户区命中测试** `WM_NCHITTEST` 先判四边缩放区、
    再问 `GetNonClientRegionAtPoint`，返回 `CAPTION` 就回 `HTCAPTION`（拖动、双击最大化、
    右键系统菜单仍是系统原生行为）。键盘不用转发 —— 焦点落在 Chromium 那个 0×0 的
    `Chrome_WidgetWin_0` 上，真实按键直接进 Chromium，中文双拼（`nihc` → 「你好」）与窗口型一致。
  - 踩过的坑：`WM_NCHITTEST` 的 `lParam` 是**屏幕坐标**，传给 `GetNonClientRegionAtPoint` 前必须
    先 `ScreenToClient`。写成屏幕坐标的表现是「标题栏拖不动、双击不最大化，但边框缩放正常」，
    和「`app-region` 没生效」一模一样。
    排查用 `--hit-scan`（在客户区顶部逐点问 Chromium，打印所有 CAPTION 点）或 `PANZ_HIT_TRACE=1`。
  - **页面铺满客户区（`ClientBorder = 0`）**：composition 下 WebView2 摆 visual 的方式和 `Bounds`
    的字面语义对不上，留 6px 边框时实际会多留出一圈 —— 那圈既没被页面画、也没被宿主画到，
    就是「右侧和底部各一条黑缝」。四边缩放用的是独立的 `ResizeBorder`(6)，和 `ClientBorder`
    已经解耦，归 0 之后照样能拖边框、双击最大化。
    顺带说明那 6px 当年是怎么来的：**不是视觉设计，是窗口型 controller 的技术限制** ——
    Chromium 的子窗口铺满客户区时，鼠标落在上面走子窗口的命中测试，父窗口根本收不到
    `WM_NCHITTEST`，边缘那圈必须留空给父窗口，否则拖不动也缩不了。换成 visual hosting 之后
    没有子窗口了，命中测试整个回到宿主，这圈空隙就再没有存在理由。
    宿主那套为对齐 6px 边缘而做的分段色表（32 / 16 / 16 / 32 段，逐像素从渲染结果采）
    也一并删了 —— 现在只剩整窗底色一个常量 `AppWindow.DarkBaseColor` / `LightBaseColor`。
  - **IME 候选框锚点**：`WM_ACTIVATE` / `WM_LBUTTONDOWN` 里**不能**同步 `SetFocus(hwnd)`。
    在激活流程中间把 Win32 焦点从 Chromium 抢回宿主、再由 Post 的 `MoveFocus` 还回去，
    这个一抢一还会把 Chromium 的 TSF 输入状态搞坏，中文候选框失去锚点、跑到窗口左上角
    （wry #1924 / WebView2Feedback #5799 同款，根因在 WebView2 侧，宿主侧只能绕）。
    这两句已经删了，但候选框**仍然错位** —— 那不是（唯一的）原因，见下面两条。
  - **`RasterizationScale` 必须自己设（composition 专属）**：官方控件会在 DPI 变化时维护它，
    裸接 `ICoreWebView2Controller` 没有这层；窗口型下 Chromium 有真实子窗口、系统按 DPI 摆好，
    所以以前不用管。visual hosting 只剩一个 0×0 的输入窗口，检测不到 DPI。
    2026-12-01 读回实测：`rasterScale=1.000` 而窗口是 120 DPI。也就是说 Chromium 按
    1 CSS px = 1 物理 px 排版和算坐标，页面视口、文本度量、**光标插入点坐标**全按错的比例来。
    修法：建 controller 后 `ICoreWebView2Controller3.RasterizationScale = dpi/96`，
    **要排在设 `Bounds` 之前**（`Bounds` 是物理像素，Chromium 除以 rasterScale 才是 CSS 视口），
    `WM_DPICHANGED` 里重设。接上之后读回 1.250，界面按设计尺寸（1440 CSS）重排 ——
    比之前一直偏小的那版大 25%。
  - **父窗口位置要主动通报**：`NotifyParentWindowPositionChanged()`。窗口型下子窗口跟着父窗口走，
    从来不需要它；visual hosting 下它是 IME 候选框、页面内下拉、上下文菜单落点的唯一依据
    （WebView2Feedback #5398 就是漏了这条）。`Show` 之后一次、`WM_MOVE` / `WM_SIZE` 各一次。
  - **候选框贴左上角 —— 已修**（`f8765c4` + `88f9748`），别再往「TSF 失锚」上想。
    判据：候选框**跟着窗口走**、落在客户区 (15,13) 附近 —— 窗口偏移是对的，错的是光标本身，
    Chromium 报给 TSF 的矩形就是原点。
    真因：Chromium 在宿主进程里的输入窗口 `Chrome_WidgetWin_0` 在 visual hosting 下是 **0×0**。
    报给 TSF 的 caret 矩形要经过一层「渲染坐标 → 根窗口坐标」的变换，根窗口就是它，
    0×0 把结果裁成空。
    修法：撑到客户区大小 + **子类化让 `WM_NCHITTEST` 返回 `HTTRANSPARENT`** ——
    它一有尺寸就盖住整个客户区，不透明的话鼠标全被它吃掉、宿主收不到
    `WM_MOUSEMOVE`/`LBUTTONDOWN`，页面直接不能交互（这两步必须一起做）。
    两个坑：① **设 `Bounds` 会把它重置回 0×0**，调用必须排在设 `Bounds` 之后；
    ② **不能用「上次设过多少」做短路** —— 最小化还原时客户区尺寸一样、缓存看着对，
    窗口其实已经是 0×0，短路正好挡掉唯一一次修复机会。只能 `GetWindowRect` 读回真实尺寸。
    五个时机：初始化末尾、每次 `Resize`（排在设 `Bounds` 之后）、导航完成、**每次 `WM_MOVE`**、
    `WM_DPICHANGED`。倒数第二条是用户报的「标题栏拖动窗口后再输入，候选框又回到左上角」——
    实测只改位置、不改尺寸，`Chrome_WidgetWin_0` 也会被缩回 0×0。拖动时 `WM_MOVE` 每帧一条，
    所以 `ParentMoved(force:false)` 里 80ms 节流，松手（`WM_EXITSIZEMOVE`）和尺寸真变时传 true。
    **这条尺寸不是稳态**，是每次抢回来一次：Chromium 有意维持 0×0，而宿主这边要它有尺寸。
    自测读回值：启动 1440×886 / 最小化中 0×0 / 还原 1440×886 / 最大化 2048×1232 / 再还原 1440×886。
    **承重的是 Chromium 的内部窗口类名，不是公开契约**（`69787a3`）。用户机器上的 WebView2
    Runtime 是 Evergreen 的、随 Edge 自动更新，同一个 exe 在不同机器上跑的是不同 Chromium 版本 ——
    改名或改结构的那天，子类化和撑大会静默跳过，表现只剩「候选框在左上角」，和「代码写坏了」
    分不出来。所以启动 4 秒后有自检（`VerifyInputWindowAsync`）：找不到就打 WARN，
    连同 runtime 版本、期望类名、**实际枚举到的子窗口及尺寸**一起记下来。
    看到 `input window ok` 说明这条路是好的；看到 `WARN 没找到` 就去比对日志里的实际类名。
    试过**无效**的（别再走）：对可编辑元素 `blur()`→60ms→`focus()` 重锚（正常/拖动/最大化/
    隐藏再显示四种场景全败，还导致拖动时输入框闪烁）、`MoveFocus`、
    `NotifyParentWindowPositionChanged`。`RasterizationScale` 是另一个独立的真 bug
    （composition 下停在 1.0），但不修候选框。
  - **最低 Runtime 123.0.2420.47**（`97f560e`）。Runtime 是 Evergreen 的、随 Edge 更新，用户机器上
    的版本分布很杂。低于门槛时 `ICoreWebView2CompositionController4.GetNonClientRegionAtPoint`
    拿不到，表现是**标题栏拖不动窗口**（`-webkit-app-region: drag` 的命中测试靠它），而且会一路
    走到建 controller 才炸，日志里看不出是版本问题。
    门槛来源（查官方 release notes 定的）：该接口引入于 SDK 1.0.2420.47，原文
    「requires WebView2 Runtime version 123.0.2420.47 or higher」。
    编号映射：SDK `1.0.<build>.<patch>` ↔ Runtime `<Edge大版本>.0.<build>.<patch>`
    （另两例印证：1.0.3800.47 ↔ 145.0.3800.47、1.0.3967.48 ↔ 148）。
    其余接口门槛更低：CompositionController / Controller2 / Controller3 全是 SDK 1.0.774.44。
    启动时三态判定：`Supported` 继续 / `TooOld` 记日志 + 弹框 + 退出码 2 /
    `Unparsed` **放行但留痕** —— 解析不了可能是实际版本格式变了，也可能是门槛常量自己写坏；
    挡住一个其实能用的用户等于「完全打不开」，放过去最坏是拖不动窗口，两边不对称，宁放不拦。
  - **root visual 的引用不归宿主释放**（`b2eff6b`）。`DirectComposition.CreateRootVisual` 返回的
    指针交给 `put_RootVisualTarget` 之后，所有权就转给 WebView 了，由它在 controller 销毁时释放。
    宿主这边**放早放晚都会炸**，两条都实测过：
    ① 拖到 controller 关闭之后再 `Marshal.Release` → 访问违例（NativeAOT 报成
    `NullReferenceException`，栈顶在 `WebViewHost.Dispose`）—— 那时对象已销毁，指针是野的；
    ② 改成 `SetRoot` 之后立刻 Release（标准「谁 Create 谁 Release」）→ **页面整片空白**，
    窗口在、内容全无，启动报 `ComWrappers.DetermineIdentityAndInner` → `ComObject.FromPointer`。
    结论：这条链上 DComp 的 `SetRoot` 和 WebView2 的 `put_RootVisualTarget` 没有按
    「每个持有者各 AddRef 一次」走，干脆不放。进程退出时未结算的 COM 引用由系统回收。
    `Dispose` 里留了 step1..step9 分段日志 —— 定位这条崩溃时 AOT 栈只有 IL 偏移没有行号，
    只能靠分段夹逼，下次再出问题不用重来。
  - 鼠标移出窗口要补 `TrackMouseEvent(TME_LEAVE)` + `WM_MOUSELEAVE` → LEAVE 给 WebView，
    否则页面收不到 `mouseleave`，hover 状态（和 `title` 弹的原生 tooltip）粘着不放。
    **这三条都要，前两条单独做不生效**（2026-12-01 实测，`5819e21` 只做前两条现象不变）：
    ① `WM_MOUSEMOVE` 里**无条件重挂**，不做「挂过没有」的布尔短路 —— TME_LEAVE 不只在收到
    LEAVE 时失效，拖窗口 / 拖缩放边框（系统内部 SetCapture）、弹模态框之后系统会把追踪悄悄
    取消，自带标志却还是 true，之后永远收不到 `WM_MOUSELEAVE`；
    ② 100 ms 心跳里按 `GetCursorPos` + 客户区矩形兜底，光标已在外面、宿主还认为在里面就补发
    LEAVE。100 ms 延迟对视觉无感，但能盖住所有「追踪被系统拿走」的场合；
    ③ **真正让 hover 消失的是这条**（`7227a87`）：`LeaveWebView` 先按 `_controller.Bounds`
    发一次坐标在视口外（`w+8, h+8`）的 MOVE，再补一次 LEAVE 兜底。visual hosting 下
    Chromium 看不见真实光标，一个协议层 `MOUSE_EVENT_KIND_LEAVE` 不会让它重算命中测试 ——
    它内部的 hover 还停在最后一次 MOVE 的坐标上。排查开关：`PANZ_MOUSE_TRACE=1` 会在日志里
    记下每次离开的来源（`WM_MOUSELEAVE` / `heartbeat`）和发出去的坐标。
  - 中间试过一版「启动重置」——每次正常启动在创建 controller 之前结束同会话 ctfmon。当天撤下：
    它无条件执行，冷启动时 ctfmon 本来就在基线、没有累积可归零；连续开关时只有第一次有收益，
    其余全是白杀。代价（那一瞬输入法状态重置、正在组词的字断掉）却是确定的。实现留在
    `src/Panz.App/Platform/CtfmonReset.cs` 作存档。
  - 排查边界（2026-11-29 收口，别再重复）：**不是窗口形态的问题**。自绘窗口（客户区=整窗）、
    标准窗口（系统标题栏+边框）、`WM_NCCALCSIZE` 两种写法、`WS_EX_TRANSPARENT` 透明子窗口宿主、
    建 controller 前后窗口是否可见——全部实测同样的每轮 +5 MB。也不是绑定层的问题：换成官方
    `Microsoft.Web.WebView2` 照样 +5.3（代价是安装包 21.75 → 181 MB，见
    `docs/impl/official-sdk-migration-cost.md`，结论是不要换）。
  - **窗口属性、消息循环、Settings、焦点时机也全部排除**（`spike/S3-OfficialCycle`，每轮 kill
    ctfmon 归零）：复刻 WinForms 的 `CS_DBLCLKS` / `WS_EX_CONTROLPARENT` / `WS_TABSTOP` /
    `WS_CLIPSIBLINGS` / `WS_CLIPCHILDREN`、改用 `Application.Run` 的消息循环、不设任何
    `CoreWebView2Settings`、在 `WM_SETFOCUS` 时才调 `MoveFocus`——全是 +5.3，私有堆 +5.0。
  - 早期唯一零增量的组合是官方 SDK 套在 **WinForms 的 Form/控件**上（4 轮复核 +0.4/+0.4/+0.4/+0.3，
    私有堆只 +0.1）。当时判成「差异在控件对象内部、没有公开 API 可搬」，这条 2026-12-01 被推翻：
    差异其实只在「控件在 `OnGotFocus` 里把文档焦点经 `MoveFocus` 转交」，而真正的根治是
    不用窗口型 controller（见上面 composition 那段）。
  - 完整的排查记录 —— 崩溃栈、30+ 轮已否清单、判据纪律、composition 的落地代价 —— 见
    `docs/impl/ctfmon-crash.md`。
  - **托盘图标尚未实现**：下面这节的托盘菜单是目标形态，当前版本还没有托盘交互。
- 通知（仅两类，避免骚扰）：
  1. **扫描完成**：`C 盘扫描完成 · 占用 612.4 GB · 较 7 天前 +18.4 GB`（点击 → 打开首屏）。
  2. **可用空间告警**：剩余 < 10% 或 < 20 GB 时，一天最多一次（`C 盘只剩 319 GB（12%）`）。阈值可在设置里改，默认关。
- 通知用系统 Toast（宿主发），不引 Web Notification API。

## 4. 右键上下文菜单（桌面原生要点）

**分工规则（The Native Menu Split Rule）**：

| 操作类型 | 由谁渲染 | 例子 |
|---|---|---|
| 涉及文件系统 / 与资源管理器一致的动作 | **宿主 Win32 原生菜单**（`TrackPopupMenu`） | 在资源管理器中打开、复制路径、属性、移到回收站、用 Panz 分析此文件夹 |
| 纯应用内状态操作 | **WebView 内自绘菜单**（1px border + `--shadow-menu`，160ms） | 归属到…、加入复核队列、设为忽略、改类别 |

理由：文件操作类菜单与资源管理器长得一样，用户不用重新学；并且原生菜单自动继承高对比度主题、DPI、键盘（Alt / 方向键 / Esc）、屏幕阅读器（MSAA/UIA），WebView 自绘菜单这些都要自己补。

菜单项规格：图标 16px、行高 32px、分隔线 1px `--border`、圆角 8px（Win11 浮层圆角）。禁用项用 `--meta` 字色。

**删除路径（产品硬要求）**：
- 全产品只有「**移到回收站**」一条路，UI 文本里不出现「永久删除」「彻底删除」。
- 宿主调 `SHFileOperation` / `IFileOperation` 走回收站（可恢复）。
- 二次确认对话框标题：`把 3 项移到回收站？`，正文列出路径与总大小，按钮文案 `移到回收站` / `取消`。**不用**「确定 / 取消」。
- 若 `IFileOperation` 失败（回收站不可用、文件在网盘且不支持回收站），提示具体原因并**不提供硬删兜底**，只提示「请在资源管理器中处理」。

## 5. 文本缩放与密度

- Win11 系统文本缩放（100–225%）**不会传给 WebView2**（未定：宿主能否读 `UISettings.TextScaleFactor` 并作为 CSS 变量注入，需架构确认；若能，应作为默认档位的来源）。
- UI 侧自给三档密度（设置 → 外观）：
  | 档 | 正文 | 行高 | 密集行 | 场景 |
  |---|---|---|---|---|
  | 紧凑 | 13px | 18px | 24px | 8 万行下钻 |
  | 标准（默认） | 14px | 20px | 26px | 通用 |
  | 宽松 | 16px | 24px | 34px | 高分辨率小字、长辈机 |
- 实现方式：只改 `:root` 的 `--text-base / --lh-base / --row-dense`，不写第二套样式表。

## 6. 键盘与无障碍落点

- 命令面板 `Ctrl+K`（内容区内实现），筛选 `Ctrl+F`，扫描 `F5`，设置 `Ctrl+,`，Esc 关闭浮层并把焦点还给触发元素。
- 列表用「单个 tab stop + 方向键漫游」（`role="tree"` 用 `aria-activedescendant`，`role="grid"` 用行列漫游），**不给每行一个 tab stop**（8 万行会让 Tab 变成灾难）。
- 所有无文字的图标按钮必须有 `aria-label`（例：`aria-label="重新扫描 C 盘"`）。
- 高对比度模式下宿主菜单自动继承；WebView 内容区靠 `forced-colors: active` 的 token 覆盖（已在 design-tokens.css 内实现）。

## 7. 窗口内浮层的边界

- 对话框（设置、复核、UAC 说明）在 WebView 内绘制，但**不得超过窗口客户区**，不做跨窗口的浮窗。
- 模态对话框必须有 scrim（`--scrim`）+ Esc 关闭 + 焦点锁定 + 焦点返回。
- 非模态（如「口径说明」popover）点击外部关闭，宽度上限 360px，最多 3 段文字，不放滚动条。
