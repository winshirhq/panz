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
- 另加一个新东西：一个带 `WS_EX_TRANSPARENT` 的子窗口当 controller 宿主，以及
  controller 建完的那次 `MoveFocus`。这两条才是零增量配置的本体，跟换不换绑定无关
  —— 但**必须在官方绑定下才生效**。

## 还没验证的

**零增量只在官方 SDK 对照程序上验过**（controller 挂在 WinForms 的 Panel 上，
顶层是 WinForms Form）。Panz 的顶层是自绘窗口（`WM_NCCALCSIZE` 返回 0），中间加一层
透明子窗口后是不是同样零增量，没验过。真要动手，第一步应该是这个，而不是直接换架构。

## 结论

- 换绑定的**代码代价很小**（一个文件 + 三个配置）。
- 代价全在**分发形态**：要么 181 MB（×8.3），要么要求用户装运行时。
- 启动只慢 68 ms，不是决策因素。
- 所以问题不是「改不改得起」，是「为了修一个上游进程的泄漏，值不值得让安装包涨 8 倍」。
  在没验证 Panz 本体也能零增量之前，这个价钱不该先付。
