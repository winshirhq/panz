# S1 / S3 门禁实测结果

日期：2026-10-28
执行目录：仓库根
工程文件：`spike/S1a-HelloAot` · `spike/S1b-WebView2` · `spike/S3-SqliteAot`

---

## 结论

三条门禁全过。但 **ADR-001 的降级链要改**：降级链第 1 条（官方 `Microsoft.Web.WebView2` 包）实测在 NativeAOT 下不可用，直接落第 2 条 `WebView2Aot`。这不再是"待验证的风险"，是已经踩死的路。

| 门禁 | 内容 | 结果 | 单文件体积 |
|---|---|---|---|
| S1a | NativeAOT 基础链路 | **通过** | 911 KB |
| S1b | Win32 窗口 + WebView2 渲染 | **通过**（换 WebView2Aot） | 3.20 MB |
| S3 | SQLite 在 AOT 下读写 | **通过** | 2.46 MB + 1.88 MB dll |

---

## 一、先说环境坑，否则后面什么都跑不了

这个 Agent 运行环境启动的**所有进程都有一个残缺的环境块**。不是 Git Bash 的问题 —— 从 `cmd.exe` 启动也一样：

| 变量 | 实际值 | 后果 |
|---|---|---|
| `ProgramData` | 空 | NuGet 初始化崩：`Value cannot be null (path1)` |
| `ProgramFiles` | 空 | 找不到工具链 |
| `SystemRoot` | 空 | 同上 |
| `LOCALAPPDATA` | 空 | NuGet 回退路径失效 |
| **`OS`** | **空** | **MSBuild `$(OS) != Windows_NT` → NativeAOT 报 `Cross-OS native compilation is not supported`** |
| `HTTP_PROXY` | `127.0.0.1:62060` | NuGet 走它，CONNECT 隧道返回 **502**；nuget.org 直连可用（302 / 0.37 s） |

解决方案是 `tools/envfix.bat`：`setlocal` 里补齐全部变量、清空代理，再转发给 `dotnet.exe`。**所有构建都必须过这个包装器**：

```bash
cmd.exe //c "tools\\envfix.bat" publish "spike\\S1b-WebView2\\S1WebViewAot.csproj" -c Release -r win-x64
```

第二个坑：`vcvars64.bat` 内部要调 `reg.exe`，被安全策略直接拦掉（`PROGRAM BLOCKED BY SECURITY POLICY`），所以 vcvars 完全用不了。`INCLUDE` / `LIB` 只能像 memokit 那样手工摆：

```
MSVC     = C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.44.35207
WINSDK   = C:\Program Files (x86)\Windows Kits\10
WINSDKVER= 10.0.26100.0
```

不摆 `LIB` 的表现是 `LINK : fatal error LNK1181: 无法打开输入文件"advapi32.lib"`。

---

## 二、S1a：AOT 基础链路

| 项 | 值 |
|---|---|
| SDK | .NET **10.0.403** |
| MSVC | 14.44.35207 |
| Windows SDK | 10.0.26100.0 |
| 产物 | `S1HelloAot.exe` **932,864 字节** |
| 附带文件 | 无（只有 pdb） |
| 运行 | `Hello, World!` |

publish 耗时约 5 s —— 这是**包已缓存的热态**，不含首次下载 ILCompiler。冷启动要另测。

---

## 三、S1b：Win32 + WebView2（重点）

### 3.1 官方 `Microsoft.Web.WebView2` 1.0.4314.35 —— 不可用

编译、publish 都成功（1.68 MB exe + 194 KB `WebView2Loader.dll`）。运行即崩：

```
System.NotSupportedException: COM Interop requires ComWrapper instance registered for marshalling.
   at System.Runtime.InteropServices.ComWrappers.ComInterfaceForObject(Object)
   at System.Runtime.InteropServices.ComWrappers.ComInterfaceForObject(Object, Guid)
   at Microsoft.Web.WebView2.Core.CoreWebView2Environment
        .CreateCoreWebView2EnvironmentWithOptions(...)
```

连 `CreateAsync` 第一步都过不去。

已经试过、**都无效**的两个开关（都确认写进了 `runtimeconfig.json`）：

```xml
<BuiltInComInteropSupport>true</BuiltInComInteropSupport>
<EnableGeneratedComInterfaceComImportInterop>true</EnableGeneratedComInterfaceComImportInterop>
```

```
"System.Runtime.InteropServices.BuiltInComInterop.IsSupported": true
"System.Runtime.InteropServices.Marshalling.EnableGeneratedComInterfaceComImportInterop": true
```

结论：官方包的手写 `[ComImport]` handler 类在 AOT 下没有可用的 ComWrappers 实例，这不是配置问题。**这条路关闭。**

顺带记一条：官方包会把 `Microsoft.Web.WebView2.Wpf.dll` 一起拉进来，导致 `WindowsBase` 4.0 / 5.0 版本冲突警告（MSB3277）。就算能跑也是白带包袱。

### 3.2 `WebView2Aot` 1.7.0 —— 可用

| 项 | 值 |
|---|---|
| 包 | `WebView2Aot` **1.7.0** |
| 作者 | Simon Mourier（DirectN 系列作者），非微软官方 |
| **License** | **MIT**（包内 `LICENSE` 文件实读，不是"字段缺失"） |
| 依赖 | `DirectNAot` 1.7.1 + `DirectNAot.Extensions` 1.7.1 |
| TFM | `net10.0`（不是 `net10.0-windows`，不需要 WinRT 投影） |
| 产物 | `PanzS1bWebViewAot.exe` **3,386,368 字节**（2026-11-16 改名并重测，初版 3,355,648） |
| 附带文件 | **无**。`WebView2Loader.dll` 作为 `EmbeddedResource` 嵌进 exe |

运行输出（2026-10-29 修正后的真实日志，`tid` 是线程号）：

```
== S1b stage2: Win32 + WebView2Aot ==
WebView2 runtime = 156.0.4314.50
hwnd ok (tid=2)
env ok, browser = 156.0.4314.50 (tid=2)
ui thread: pumping messages
controller ok (tid=2)
  [event] NavigationCompleted success=True navId=2 tid=2
navigation completed, success=True (tid=2)
script roundtrip ok (tid=2)
document.title = [S1B_OK]
RESULT: RENDER_OK
```

全部 `tid=2`，说明 `await` 续体被正确送回 UI 线程；`script roundtrip` 那一行是 `ExecuteScriptAsync` 的往返，即 JS 桥可用。

`document.title` 是从渲染后的 DOM 里读回来的，不是自己写死的字符串 —— 这一条才证明 Chromium 真的跑起来了。

ADR 里担心的 License 问题可以划掉：**MIT，有据可查**。

---

## 四、S3：SQLite

| 项 | 值 |
|---|---|
| `Microsoft.Data.Sqlite` | **10.0.14** |
| `SQLitePCLRaw.bundle_e_sqlite3` | **3.0.5** |
| sqlite 版本 | 3.53.4 |
| 产物 | 2,577,408 字节 + **`e_sqlite3.dll` 1,972,224 字节（独立文件）** |
| 2000 行插入 | **10 ms** |

```
rows=2000 alloc=2046976000 files=1999000
lookup = C:\probe\dir01234 / 1263616
RESULT: SQLITE_OK
```

三个数字都跟手算对得上（`sum(i*1024, i=0..1999) = 2046976000`，`sum(i) = 1999000`）。

两条必须记住：

1. **`SQLitePCL.Batteries_V2.Init()` 不能省。** JIT 时靠模块初始化器自动做，AOT 下会被裁掉，不调就在运行期报 "You need to call SQLitePCL.raw.SetProvider()"。
2. **`IncludeNativeLibrariesForSelfExtract=true` 没能把 `e_sqlite3.dll` 嵌进去。** 它只管 `NativeLibrary` 项，不管 NuGet 包的 native asset。想要真单文件得照 WebView2 的做法：`EmbeddedResource` + 启动时解压。目前接受"exe + 1 个 dll"。

---

## 五、踩过的四个坑

**1. 阻塞 UI 线程必死锁。**
第一版用 `InitWebViewAsync(hwnd).GetAwaiter().GetResult()` 在 UI 线程等，结果卡在 `env ok` 之后。原因：创建 controller 期间 WebView2 要向宿主窗口发消息并**等回应**，而唯一能泵消息的线程正被 `.GetResult()` 占着。

**2. `GetFunctionPointerForDelegate` 的委托必须保持强引用。**
`lpfnWndProc` 用 `Marshal.GetFunctionPointerForDelegate(WndProc)` 拿函数指针，委托本身没人引用就会被 GC 回收，窗口过程指针悬空。要用 `static readonly` 字段钉住。

**3. 窗口必须和消息循环在同一线程（这是根因，坑 3 和坑 4 都是它的假象）。**
第一版在 `Main` 线程 `CreateWindowExW` 建窗口，另起一条 STA 线程跑 `GetMessage` 循环。表现是：`PostMessage` 返回 True，循环也在跑（能收到 `0x0219` 这类系统消息），但永远收不到自己发的那条；`WM_USER+1` 和 `WM_APP+1` 都一样。

**原因是 Windows 的消息队列按线程划分，窗口消息投递到「创建它的线程」的队列。** 窗口在主线程，`PostMessage` 就进了主线程队列 —— 而主线程正阻塞在 `Done.Wait()` 上，根本没人处理。换消息号不会有任何变化。

改成「窗口创建、消息循环、WebView2 初始化全在同一条 STA 线程」之后，一切正常。这也解释了为什么 `controller ok` 有时能打印有时不能。

（顺带一条纪律：自定义消息仍应放在 `WM_APP + n`，`WM_USER + n` 属于窗口类作者，别抢。）

**4. 必须有 SynchronizationContext，否则 await 续体落在非 UI 线程，碰 WebView2 就炸。**
无上下文时实测：`await navDone.Task` 的续体跑到 `tid=3`（线程池），紧接着调 `ExecuteScriptAsync` 抛

```
COMException (0x802A000C): Unexpected HRESULT has been returned from a call to a COM component
```

WebView2 的 COM 对象是 STA 亲和的，普通方法（`ExecuteScriptAsync` / `Bounds` / `Navigate`）必须在创建 controller 的线程上调。**例外**：`CreateXxxAsync` 系列内部是同步完成的，紧跟其后的代码仍停在原线程 —— 这也是为什么用官方示例的写法（只 await 两个 Create）看不出这个问题。

**所以「事件回调里干活，不 await」只是权宜之计，不是正确形状。** 正确形状是装一个能把续体送回 UI 线程的 `SynchronizationContext`；本 spike 的实现（`PostMessage(WM_APP+1)` + `ConcurrentQueue`）在窗口同线程的前提下工作正常，`ExecuteScriptAsync` 往返后 `tid` 仍是 2。

---

## 六、对 ADR 的修正

| ADR 原记录 | 实测后应该改成 |
|---|---|
| 降级链：官方包 → WebView2Aot → WinForms | 官方包**实测不可用**，直接从 WebView2Aot 起。WinForms 保留为最后退路 |
| WebView2Aot License「页面字段缺失，不能默认 MIT」 | **MIT**，包内 LICENSE 实读确认 |
| 「AOT + WebView2 能不能成」是待验证风险 | **已解决**，3.20 MB 单文件可运行 |
| WinForms 单文件 12.3 MB / 132 ms（此前调研数据） | 本次未复测。S1b 实际 3.20 MB，已经比它小 |
| .NET 10 SDK 版本未锚定 | **10.0.403**，`global.json` 已钉 |
| SQLite 版本未定 | `Microsoft.Data.Sqlite 10.0.14` + `SQLitePCLRaw.bundle_e_sqlite3 3.0.5` |

体积对照（都是 release + AOT + 单文件）：

```
911 KB   Hello World                （只有 BCL）
2.46 MB  + SQLite                  （+ e_sqlite3.dll 1.88 MB 独立）
3.20 MB  + WebView2                （loader 已嵌入）
```

WebView2 那 3.20 MB 里 ILCompiler 的基础开销约 900 KB，剩下 2.3 MB 是 WebView2Aot + DirectNAot 的绑定代码。**这个数字直接推翻了"必须退到 WinForms 12 MB"的假设。**

---

## 七、还没解决的

1. ~~自写 `SynchronizationContext` 的 Post 消息丢失~~ —— **已解决（2026-10-29）**。根因是窗口建在主线程、消息循环跑在另一条线程，改成同线程后 `Post` 正常，`ExecuteScriptAsync` 往返也在 UI 线程。原来的"事件回调里干活"只是权宜之计，现在可以正常 `await` 了。详细过程见坑 3 / 坑 4。
2. **`e_sqlite3.dll` 没嵌进单文件** —— 需要做资源释放 + `NativeLibrary.Load` 预加载。
3. **3.20 MB 的构成没拆解** —— 只知道基础盘 900 KB。想知道能不能裁，得看 ILC 的 `--stats` 输出。
4. **冷启动编译时间没测** —— 上面所有耗时都是包已缓存的热态。新机器第一次 publish 要下载 ILCompiler + runtime pack，量级未知。
5. **`Send` 跨线程未实现** —— 当前 `UiSynchronizationContext.Send` 在非 UI 线程直接抛。正式客户端若需要同步回 UI（比如扫描进度回调里读共享状态）得补，实现要点是「投递 + 等一个事件，同时别把消息泵憋死」。

---

## 八、下一步

按依赖顺序，只有三件：

1. **读 DirectN `Application` / `Window` 的实现**，确认它的消息泵怎么处理 await（解决第 1 条未解决项，这是正式客户端的地基）
2. **补一份 `S4` spike：8.1 万目录的枚举 + 打标 + 落库** —— 这是性能门禁，跟 S1/S3 完全不同的风险面
3. **回填 ADR-001 / OPEN-DECISIONS**，把上表六条改掉

第 3 件是纯文档工作，可以顺手做。第 1、2 件需要新的验证周期。
