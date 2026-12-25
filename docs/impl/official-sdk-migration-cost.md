# 换回官方 WebView2 SDK 的代价（2026-11-29 实测）

## 为什么评估这件事

ctfmon.exe 的泄漏**按 WebView2 controller 计费**：每建一个 controller，在它第一次被鼠标
点击激活时 ctfmon 私有堆 +4~6 MB，同一个 controller 之后不再涨。Panz 一次开关就是一个
controller，攒到 36~40 MB 就 fail-fast（c0000602 / CoreUIComponents.dll+0xb04b5），
崩的那几秒整个桌面收不到输入。

2026-11-29 找到一条零增量配置：

> host 窗口带 `WS_EX_TRANSPARENT`，controller 建完立刻 `MoveFocus`。
> 官方 SDK 对照程序每轮 kill ctfmon 归零，6/6 轮 +0.4（累计 9/9）；
> 同期裸 API 5/6 轮 +5.3。单独加透明（3.7）、单独 MoveFocus（2.8）都不够。

**这套在 WebView2Aot 上搬不动**：同一结构放到 AOT spike（`--transparent-host`）上，
default / transparent-host / minimal / minimal+transparent 四种形态全是 +7.8。
剩下唯一的差异是绑定层。官方 `Microsoft.Web.WebView2` 在 NativeAOT 下用不了
（CsWinRT 投影），所以「换回官方 SDK」等价于「放弃 NativeAOT」——ADR-001 的核心决定。

下面是买这条路要付的价钱。

## 体积（同一份代码，只换发布方式）

| 形态 | Panz.exe | Panz.Helper.exe | 合计 | 相比现状 |
| --- | --- | --- | --- | --- |
| **AOT 单文件（现状）** | 14.24 MB | 7.51 MB | **21.75 MB** | — |
| 非 AOT，自包含单文件 | 104.6 MB | 76.6 MB | **181.2 MB** | ×8.3 |
| 非 AOT，框架依赖 | 目录 38 MB | 含在内 | **38 MB** | ×1.7 |

说明：

- 计算口径是 `tools\publish_all.bat` 真正发的那两个 exe + `app.ico`（0.04 MB）；
  pdb 不参与分发，`panzcli.exe` 是开发工具，不在发布集里。
  （2026-12-25 起 `panzcli.exe` 随客户端安装包一起分发，发布集含 `panzcli.exe` 与共用的 `e_sqlite3.dll`；本文数值是测定时点的记录。）
- 框架依赖那 38 MB 里有 **21.8 MB 是 `DirectN.dll`**，它是 WebView2Aot 的依赖。
  换官方 SDK 后 DirectN 和 `WebView2.dll`（2.72 MB）都会消失，换成一个
  `Microsoft.Web.WebView2.Core.dll`。所以框架依赖形态实际会落到 **15 MB 上下**。
- 框架依赖的代价不是体积，是**用户必须装 .NET 10 Desktop Runtime**。安装包里塞一份
  运行时大约 +55 MB，等于又走回自包含那条路。

## 启动

同一台机器、同一个测试库（408 MB）、同一段 `--eval`，各跑 3 次取中位。

| 形态 | 首帧绘制完成 | 进程总耗时 |
| --- | --- | --- |
| AOT | 885 ms（825 / 829 / 904） | 2.91 s（2906 / 2924 / 2925） |
| 非 AOT 自包含 | 953 ms（929 / 953 / 974） | 3.10 s（3104 / 3148 / 3796） |

**首帧差 +68 ms（+7.7%）**，进程总耗时差 +190 ms（含 `--eval` 那条路径的 JIT）。

首帧这 885 ms 里，WebView2 环境 + controller 就绪占 451 ms、dashboard 首屏构建占 777 ms
（两者有重叠）——大头是数据构建，不是运行时。所以换掉 AOT 对用户感知的启动速度影响
比数字看起来更小。

## 代码改动面

出奇地小：

- `src/Panz.App/WebView/WebViewHost.cs` —— **唯一**引用 WebView2Aot 类型的文件，
  11 处 API 调用（创建环境、创建 controller、`CoreWebView2` 属性、事件订阅、
  `MoveFocus`、`IsVisible` / `Bounds`）。
- `src/Panz.App/Panz.App.csproj` —— 换包引用。
- `Directory.Build.props` —— 去掉 `PublishAot`（三个 exe 共用）。

## 验证结果：换绑定**不解决问题**（2026-11-29，`spike/S3-OfficialCycle`）

零增量原来只在「官方 SDK + WinForms 顶层窗口」上验出来过。为判断那到底是绑定层还是
WinForms 给的，写了个 S3 探针：官方 `Microsoft.Web.WebView2`、裸 Win32 自绘窗口
（`WM_NCCALCSIZE` 返回 0，Panz 的形态）、不 AOT。四组各 4 轮，每轮 kill ctfmon 归零：

| 形态 | ctfmon 工作集增量 |
| --- | --- |
| `plain`（controller 直接挂顶层窗口） | +5.4 / +5.2 / +5.3 / +5.2 |
| `transparent`（挂 `WS_EX_TRANSPARENT` 子窗口 + MoveFocus） | +5.3 / +5.2 / +5.3 / +5.3 |
| `visible-first`（窗口先显示并置前台，再建 controller） | +5.3 / +5.3 / +5.2 / +5.3 |
| `visible-first + transparent` | +5.3 ×4 |

**全是 +5.3，零增量一个都没复现。** 三条假设一起被证伪：

1. 零增量不是「官方绑定」给的 —— 换官方 SDK 照样涨；
2. 不是「建 controller 时窗口已可见 / 已在前台」给的；
3. 不是 `WS_EX_TRANSPARENT` 给的。

那个 9/9 零增量只存在于「官方 SDK + WinForms 顶层窗口」这一种组合里。Panz 是裸 Win32
自绘窗口，复刻不了。

## 结论

**换回官方 SDK 不修 ctfmon 的问题，不要付这个代价。** 安装包从 21.75 MB 涨到 181 MB
（×8.3）换不来任何泄漏改善，剩余的唯一"收益"是启动慢 68 ms 和一个关不掉的架构变更。

这份文档保留，是因为它同时记录了两件事的价值判断：换 SDK 在**体积**上要付什么
（上方表格，仍然有效），以及**为什么最后没换**（上面这一节）。下次有人提「要不换回
官方 SDK」时，先看这一节。
