# ctfmon 累积与崩溃

反复开关客户端，若干轮之后 `ctfmon.exe` 崩掉，那几秒整个桌面收不到键盘输入。这里记的是从复现到根治的全过程：30 多轮排除、两次归因错误、以及为什么最后的答案是换 controller 类型。

先说结论，后面的过程可以当证据看。

## 结论

窗口型 controller 下，Chromium 有一个**真实尺寸的子窗口**。它被激活、收到 `WM_SETFOCUS` 时，Windows 的文本服务框架（TSF）为它建一个 document context，ctfmon 因此多认约 **4 MB** 且永不释放。每建一个 controller 一份，攒到十几份就足以让它 fail-fast。

换成 `ICoreWebView2CompositionController`（visual hosting）之后，WebView 不再有可见子窗口，页面画在宿主提供的 DirectComposition visual 上。那条路径整个不存在，ctfmon 一次都不涨。

**这不是缓解，是根治。** 实测：窗口型每会话 +7.4 / +7.4 / +5.0，composition +0.0 / +0.1 / +0.0；Panz 本体连续 8 轮不归零，私有堆 5.2 → 5.1，ctfmon PID 全程不变。

## 现象

逐个开关（每个新进程、新 WebView2 controller），25 → 30 → 40 MB，然后崩。崩溃码 `0xc0000602`（`STATUS_FAIL_FAST_EXCEPTION`），模块 `CoreUIComponents.dll`。

崩溃栈（`cdb` 的 `.ecxr; kb 60`，`!analyze -v` 在符号不匹配时会给空栈）：

```
CoreMessaging!CoreUICallSend                    ← 消息泵
TextInputFramework!tsfGetKeyboardState+0x1a6b4
InputService!UninitializeService+0x195ad
CoreUIComponents!DllCanUnloadNow+0x3d5b5        ← 调 RaiseFailFast 的点
KERNELBASE!RaiseFailFastException+0x188
```

（`DllCanUnloadNow+0xNNNN` 是 cdb 在没有 PDB 时给的「最近的导出符号 + 偏移」，**不代表真的在那个函数里**。）

进程里 74 个模块全是系统输入栈（InputService / CoreUIComponents / TextInputFramework / CoreMessaging / msctf / imm32 …），**没有任何 Chromium 或 WebView2 模块**，栈上也没有它们的帧。

结论：ctfmon 在自己的输入栈里做一次查找、拿到空结果、主动 `_invalid_parameter_noinfo_noreturn`。WebView2 没往它里面注入代码 —— 这也解释了为什么在宿主侧做的一切清理都无效。

## 为什么难查

两个坑，都骗了整整一天。

**一、崩溃次数不能用事件日志数。** Windows 对重复崩溃节流，每 3 次才写 1 条 WER 记录。所有按「12 轮 / 24 轮」得出的结论都被这个骗过，包括一次「已修」的误判。唯一可信的判据是 **ctfmon 的 PID 有没有变**。

**二、把三个变量绑在一起量。** 早期每轮都「新建 controller + 重新激活窗口」，于是「controller 数量」「激活次数」「同步还是异步调 MoveFocus」三个变量永远同时变化。看起来像「按 controller 计费」，实际计费的是窗口收到焦点那一下。这一绑就是 30 轮全否。

拆开之后一眼就通了。

## 已排除（30+ 轮，别再走）

宿主侧清理全部实测无效：

- `MoveFocus` 的各种时机（建完立刻 / `WM_SETFOCUS` / 首次 `WM_ACTIVATE`）、焦点交还、blur、卸载 DOM、导航到空白页再关
- 最小化、`IsVisible` 切换、各种 Dispose 顺序、`TF_ImeSupport`
- `--disable-gpu`、`--disable-renderer-accessibility`、`CoreWebView2Settings` 三条开关、`RasterizationScale`
- 空库和 408 MB 的库，行为一样

窗口形态全部无关：自绘标题栏（`WM_NCCALCSIZE` 返回 0）与标准非客户区、`WS_EX_TRANSPARENT` / `WS_EX_CONTROLPARENT` / `WS_TABSTOP` / `WS_CLIPSIBLINGS` / `WS_CLIPCHILDREN` / `CS_DBLCLKS`、`Application.Run` 消息循环。

绑定层换不掉：官方 `Microsoft.Web.WebView2` + 裸 Win32 自绘，四组各 4 轮，`plain` / `transparent` / `visible-first` / 叠加，**全部 +5.3**；加 `--frame standard` 退回系统标题栏，**全部 +5.2~5.3**。

有一门特别记一下，因为它看着最像答案：

**`--disable-features=TSFImeSupport`**。12 轮交替，每轮先杀 ctfmon 归零，判据是私有提交：

| 组 | 轮数 | 私有堆平均增量 |
|---|---|---|
| 基线 | 6 | **+4.18** |
| 带 flag | 6 | **+4.12** |

差 0.06 MB，在分辨率噪声内，且每轮都从 `Win32_Process.CommandLine` 核实过 flag 真的进了浏览器进程。**Chromium 的 TSF 接入关不掉** —— 那 4 MB 不是 Chromium 主动注册文本服务造成的，是窗口被激活时 MSCTF 自己建的输入上下文，任何 TSF 客户端都会产生，客户端侧没有运行时开关能绕。

四条折中方案，也全部否掉：

1. 关闭只隐藏、5 分钟后退出 —— 隐藏态仍占 143 MB 专用工作集
2. `TrySuspendAsync` —— 142.2 → 148.0 MB，不降反涨
3. 只留宿主壳、每次重建 controller —— 泄漏照旧
4. 进程驻留 + 每次重建 controller —— 25 → 30 → 40 → 崩

还有一条「换官方 SDK 就好了」的传闻，实测站不住：官方 SDK + WinForms 的 Form 控件确实测出零增量（4 轮 +0.4/+0.4/+0.4/+0.3，累计 9/9 轮），但同期裸 API 是 +5.3。差异在 WinForms 控件对象的内部实现，十一形态逐个复刻都到不了。而换官方 SDK 的代价是安装包 21.75 MB → 181 MB，泄漏一分不改善，结论是不要换。

## 判据纪律

这一节比结论更值得抄。

- **崩溃判定只用 PID 变化。** 事件日志会节流；WER 也一样。
- **每轮必须杀 ctfmon 归零**，否则工作集不线性累积，会把结论带偏。
- **归零采样点在建 controller 之前**，否则漏掉创建阶段的增量，会量出假零。
- **归零必须核 PID 变了。** `taskkill /F /IM` 和 `Stop-Process` 在某些环境根本杀不掉（PID 一直没变），于是量出「composition 也 +4.9」这种假数据。可靠的只有 `Process.Kill()`。
- **ctfmon 增量只在页面真被鼠标点中时才算数。** 每轮要核对页面侧确实收到 `mousedown`，点空白 body 不算。
- **工作集不能单独当判据**：不线性、会自己回收。同一份代码，低水位 62 MB 连跑 3 轮 0 涨，高水位 123 MB 一轮 +5。要看私有提交。
- **IME 判据不能掺英文**：先打 `abc` 再打双拼会得到 `abcnihc`，不是合法拼音串，组不了词，结论作废。

## 真正的触发条件

不是「开了几个 controller」，而是：

> **页面被真实鼠标点击过**（任意时刻）**+ 之后一次失焦→恢复**

每会话恰好一次 +4 MB。恢复的方式随便：点窗口、`SetForegroundWindow`、MoveFocus 都算。

拆分实验（Panz 本体，每会话内多次失焦→激活，不归零）：

| 条件 | 会话 1 | 会话 2 | 会话 3 |
|---|---|---|---|
| 调 MoveFocus，每轮点正文 | 0 | **+4.0** | 0 |
| 不调 MoveFocus，每轮点正文 | **+4.1** | 0 | 0 |
| 全程 `SetForegroundWindow`，不点页面 | 0 | 0 | 0 |
| 点一次，不失焦再点 | 0 | — | — |

看第二行：**关掉 MoveFocus 也照样 +4，只是触发挪到了第一次失焦→恢复。** 这 4 MB 是 Chromium 里 `TSFTextStore::CreateDocumentAndContext` 的固定成本，每个 WebView 一次，建好之后 ctfmon 不释放。

这也解释了为什么「在 `WM_ACTIVATE` 里 Post 一个 `MoveFocus`」只算半个答案：它把记账推迟到「点过页面后的第一次切换」，压掉的是「切回」那一下，压不掉点击之后那次创建。当时按每条路径只测一次失焦→激活，探针刚好停在记账之前，于是误判成修好了。

## 根治：换成 composition controller

`ICoreWebView2CompositionController` 把页面画进宿主提供的 visual，WebView 不再有可见子窗口。窗口树里只剩一个 **0×0** 的 `Chrome_WidgetWin_0`，它拿焦点、收真实按键、跑中文输入法全都正常，但不触发那次创建。

spike 验证的关键三条（这三条任意一条不过，方案就不可用）：

- **鼠标**：宿主 WndProc 收消息 → `SendMouseInput`，页面 DOM 真的收到了（`clicks=3`）
- **键盘不用转发**：焦点落在那 0×0 的窗口上，`keybd_event` 发的真实按键直接进 Chromium
- **中文输入法**：双拼 `nihc` → `value="你好"`，与窗口型逐字一致

## 落地代价

`WebView2Aot` 1.7.0 已经带全部 ABI（`CreateCoreWebView2CompositionControllerAsync`、`SendMouseInput`、`CursorChanged`、`NonClientRegionChanged`），WebView2 侧不用写绑定。要自己补的是 DirectComposition：D3D11 → `DCompositionCreateDevice2` → `CreateTargetForHwnd` → `CreateVisual` → `SetRoot` → `Commit`，再把 visual 交给 `RootVisualTarget`。

三个 AOT 相关的硬约束：

- **`ComImport` 在 NativeAOT 下不可用**，得换 `[GeneratedComInterface]` 或手写 ComWrappers。DirectComposition 的接口 IID 从 `dcomp.h` 抄，别凭记忆写。
- **别手写 vtable 索引**。`IDCompositionDevice` 前三个槽是 IUnknown，所以 `Commit=3`、`CreateTargetForHwnd=6`、`CreateVisual=7`。数错一位会调到 `WaitForCommitCompletion` —— 它返回 `S_OK` 但什么都不写，表现是 **hr=0 且输出指针=0**，极难看出来。用 `[GeneratedComInterface]` 让生成器算。
- `WebView2Aot` 的 `ExecuteScript` 是异步回调式，没有同步返回；事件订阅要继承它自己的 handler 基类，直接实现 `ICoreWebView2*EventHandler` 会在 `add_*` 处抛「无法把托管对象转成 COM 接口」。

## 接入之后的四个坑

**1. `WM_NCHITTEST` 的 `lParam` 是屏幕坐标。** 必须先 `ScreenToClient`。写成原始坐标去问 Chromium 的 `GetNonClientRegionAtPoint`，恒返回 CLIENT，表现是**标题栏拖不动、双击不最大化，但四边缩放正常** —— 因为缩放那几行用的是转换后的坐标。和「`app-region` 没生效」一模一样，很容易查错方向。

`GetNonClientRegionAtPoint` 收的是**物理像素**，与 `Bounds` 同一坐标系，不是 CSS 像素。

**2. `WM_ACTIVATE` 和 `WM_LBUTTONDOWN` 里不能同步 `SetFocus(hwnd)`。** 在激活流程中间把 Win32 焦点从 Chromium 抢回宿主、再由 Post 的 `MoveFocus` 还回去，这一抢一还会把 Chromium 的 TSF 输入状态搞坏，中文候选框失去锚点、跑到窗口左上角。别的 WebView2 宿主项目也踩过同一个坑，根因在 WebView2 侧，宿主只能绕。

**3. `ClientBorder` 归 0。** composition 下 WebView2 摆 visual 的方式和 `Bounds` 的字面语义对不上：留 6px 边框时实际会多留出一圈，那圈既没被页面画、也没被宿主画，就是黑缝。四边缩放用独立的 `ResizeBorder`，已经和 `ClientBorder` 解耦，归 0 照样能拖。

排查这个黑缝时栽过一次：截图工具的 `grab()` 给物理像素，`ClientToScreen` / `SetCursorPos` 给虚拟坐标，DIP 缩放差 1.25 倍，按虚拟坐标裁剪一路截偏，看了半天的「黑缝」其实在窗口外。**截图前先算 `物理 = 虚拟 × dpi / 96`。**

**4. 鼠标移出窗口，页面收不到 mouseleave。** `WM_MOUSEMOVE` 首次进入时挂 `TrackMouseEvent(TME_LEAVE)`，`WM_MOUSELEAVE` 转发 `SendMouseInput(LEAVE)`，而且**每次进入都要重新挂**（只生效一次）。`TRACKMOUSEEVENT.cbSize` 写死 24，不要用 `Marshal.SizeOf<T>` —— NativeAOT 下它要运行时类型信息。

## 复现与度量工具

仓库里有四个脚本，都在 `tools/`：

| 脚本 | 用途 |
|---|---|
| `repro-ctfmon.ps1` | 冒烟：开客户端 → 失焦 → 聚焦 → 关，N 轮，不归零 |
| `repro-ctfmon-ctl.ps1` | 严格对照：每轮杀 ctfmon，五组配置（含官方 SDK 与 AOT 两种绑定） |
| `repro-ctfmon-mimic.ps1` | 控件 vs 裸 API 二分跑批 |

两个脚本细节必须保留，删了就会测出假数据：

- 脚本进程先 `SetProcessDPIAware()`，否则 `GetWindowRect` 给逻辑坐标、`SetCursorPos` 收物理坐标，对不上。
- 托盘过滤不能写成「类名含 Tray」—— `Shell_TrayWnd` 自己就含 Tray。要精确排除 `TrayNotifyWnd`，而且扫两遍。

spike 工程在 `spike/` 下：`S2-ControllerCycle`（同进程反复建毁 controller）、`S3-OfficialCycle`（官方 SDK + 裸 Win32 宿主）、`S4-Composition`（composition 验证）、`S5-AotComposition`（NativeAOT 下跑通同一条链）。

抓崩溃 dump 用 LocalDumps：`HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\ctfmon.exe`，`DumpType=2`。**抓完必须关掉**，否则每次崩都写 150 MB。
