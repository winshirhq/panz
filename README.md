# Panz

Windows 磁盘占用分析工具。扫描卷上的每个目录，算出真实占用，按主体归类，记录每次扫描的变化。

.NET 10 + NativeAOT 编译成单个 exe，不依赖运行时。界面是嵌进 exe 的离线 HTML，不联网也能用。

唯一的运行期依赖是 **Microsoft Edge WebView2 Runtime**。Win11 自带；Win10 要看有没有装过 Edge。缺了程序会弹框说明并给出下载页，不会静默退出。

**状态**：能扫描、能归类、能比快照。安装包尚无代码签名。进度台账在 `docs/PLAN-rule-layer.md` §0。

---

## 解决什么问题

磁盘满了，资源管理器只告诉你哪个文件夹大。你真正想知道的是：

- 这 300 GB 是哪个软件占的？一个软件的数据散在 `Program Files`、`AppData\Local`、`AppData\Roaming`、`ProgramData`，加起来才是它的真实体积
- 这个月 C 盘多了 20 GB，是谁长的
- 这个目录为什么读不到，少算了多少

WizTree 这类工具解决了目录树那一层，很快，但明确不做按软件的汇总（官网功能表 `Application sizes` 一栏是 No）。Panz 默认就按主体看，第一列回答的是「这 300 GB 是谁的」。

## 三条口径

数字要经得住追问，这三条是底线：

**占用 = 资源管理器「占用空间」。** 逐个文件打开句柄读全部数据流，各自取整到簇再相加。目录枚举拿到的 `AllocationSize` 只覆盖主数据流，会漏掉命名流（ADS）占的簇。`du` 更不能信，它在 NTFS 上读 `st_blocks`——实测 `C:\Program Files\dotnet`：`du` 报 507.7 MB，逐流相加是 1011.9 MB。

**硬链接只算一次。** 同一文件的多个路径按字典序排，第一条算占用，其余记为链接，总数不重复计。这不是差异化功能（WizTree 也做对了），是必须做对。

**没统计到的单独记，但卷影副本算。** 系统还原点（`System Volume Information`）是磁盘上实打实占着的一块，资源管理器藏起来，但它归「系统还原点」这个主体，计入已统计总量。真正没算进去的是无权限目录、NTFS 元数据、以及卷上的预留存储（系统更新预留 + NTFS 满盘保护）——单独成栏，不混进总数。

所以「主体 + 未归类 + 容器 + 杂项 + 零散目录 = 已统计总量」，已统计加上那三项未计入的，才等于卷已用。任何一版都不会出现两个对不上的数字。

## 界面

一页到底，从上往下：

| 区块 | 内容 |
|---|---|
| 趋势 | 历次扫描的占用曲线，按卷分开画 |
| 概览 | 卷容量、已统计、未统计（无权限 / NTFS 元数据 / 预留存储） |
| 快照概述 | 每次扫描的摘要，选了哪份就看哪份 |
| 增减 Top5 | 比上一次，哪些主体在长、哪些在缩 |
| 占用明细 | 三种模式切换：目录树 / 按主体 / 按类别 |

**「按主体」是默认视图。** 主体指一棵有单一主人的子树——一个软件（不管它散在几个目录）、一个系统组件、一块还原点。判不出主人的判成「容器」（子目录各自判），整棵都说不清的判成「杂项」，没规则命中的小块判成「零散目录」——这三类都沉下去，不抢注意力。

规则视图单独一块，五个页签：待复核 / 自动归档 / 规则 / 指纹库 / 分类。判不准的目录进「待复核」，不会硬塞一个错的类别；确认过的规则会记住，下次不再问。

可以接入自备的模型做批量建议（OpenAI 兼容接口，配置在 `%USERPROFILE%\.panz\model.json`）。不接也能用，纯手工复核。

## 权限

默认普通权限运行，能看到大部分目录。管理员权限能读到被拒目录的内容和卷影副本的明细，代价是每次启动的 UAC 弹窗。

扫描前问一次，选哪个都行。少算的部分在界面上标出来，不假装统计完整。

## 构建

需要 .NET 10 SDK，以及 Visual Studio 2022 的「使用 C++ 的桌面开发」工作负载（NativeAOT 要 MSVC 链接器）。

```bash
git clone <repo> && cd Panz
tools\publish_all.bat
```

产物在 `src\Panz.App\bin\Release\net10.0\win-x64\publish\`，两个 exe 必须同目录：`Panz.exe` 和 `Panz.Helper.exe`。

顺序不能反：`Panz.App` 的项目文件会把 `Panz.Helper.exe` 拷进自己的输出目录，反过来做不报错，只是装出来的包静默失去提权能力。`publish_all.bat` 已经按正确顺序串好。

| 现象 | 原因 |
|---|---|
| `LNK1181: 无法打开输入文件 advapi32.lib` | 环境变量残缺，MSBuild 找不到 MSVC |
| `Cross-OS native compilation is not supported` | `%OS%` 不是 `Windows_NT` |
| `NU1301 ... proxy tunnel ... 502` | 继承了不可用的 HTTP 代理 |

后三种情况用 `tools\envfix.bat` 包一层：`cmd //c "tools\envfix.bat" publish ...`。它补 `ProgramData` / `ProgramFiles` / `SystemRoot` / `OS` 这些变量、手工摆 `INCLUDE` / `LIB`（`vcvars64.bat` 依赖的 `reg.exe` 在受限环境里会被拦），再转发给 `dotnet.exe`。正常机器上不需要它。

本机实测工具链：SDK 10.0.403 / MSVC 14.44.35207 / Windows SDK 10.0.26100.0 / WebView2 Runtime 157.0.4341.46（运行时随系统更新，这个数字会变）。

## 锁定的依赖

| 包 | 版本 | 为什么锁 |
|---|---|---|
| `WebView2Aot` | 1.7.0 | AOT 兼容的 WebView2 COM 绑定。官方 `Microsoft.Web.WebView2` 的**程序集**在 AOT 下不可用 |
| `Microsoft.Web.WebView2` | 1.0.4314.35 | **只**用来取原生的 `WebView2Loader.dll`，`ExcludeAssets="all"` 挡掉它自带的程序集 |
| `Microsoft.Data.Sqlite` | 10.0.14 | AOT 下可读写 |
| `SQLitePCLRaw.bundle_e_sqlite3` | 3.0.5 | 必须显式 `Batteries_V2.Init()`，模块初始化器会被 AOT 裁掉 |

## 四条硬约束

踩过的坑，改宿主代码前先读：

1. **窗口必须和消息循环在同一条 STA 线程上创建。** 消息队列按线程划分，窗口消息只进创建它的那条线程。分两个线程就是：`PostMessage` 返 True、循环在跑、消息永远收不到。
2. **必须装 `SynchronizationContext`。** 不装的话 `await` 续体落线程池，调 WebView2 普通 COM 方法（`ExecuteScriptAsync` / `Bounds` / `Navigate`）抛 `COMException 0x802A000C`。`CreateXxxAsync` 是例外。最小实现在 `spike/S1b-WebView2/Program.cs`。
3. **UI 线程上不许 `.GetAwaiter().GetResult()`。** WebView2 创建 controller 时要向宿主窗口发消息并等回应，阻塞唯一能泵消息的线程就是死锁。
4. **`GetFunctionPointerForDelegate` 拿到的窗口过程，委托必须用 `static readonly` 字段钉住**，否则被 GC 回收后指针悬空——这类崩溃不报错、位置随机。

还有两条跟打包有关：`SQLitePCL.Batteries_V2.Init()` 不能省（已收进 `Core/Store/SqliteRuntime.EnsureInitialized()`，不要绕开它直接开连接）；原生库一律 `EmbeddedResource` 嵌进 exe，不旁挂。两个原生库都**从 NuGet 包取、仓库里不放二进制**：`WebView2Loader.dll` 来自 `Microsoft.Web.WebView2`（`WebView2LoaderSource`），`e_sqlite3.dll` 来自 `sqlite/3.53.4`（`SqliteNativeSource`）。版本都写死在 `Panz.App.csproj`，包一升级构建立刻报错。运行时由 `NativeLibs.EnsureSqlite()` 解到 `%LOCALAPPDATA%\Winshir\Panz\native\` 再 `NativeLibrary.Load`。

## 命令行

```bash
panzcli.exe scan "C:\" --top 50              # 按占用排序的目录
panzcli.exe scan "C:\" --dump dirs.tsv       # 7 列 TSV，用于对账
panzcli.exe map appmap.json "C:\Program Files" "C:\Windows"   # 单路径归属，--tsv 机器可读
panzcli.exe label appmap.json --dirs dirs.tsv                  # 整表归属，规则层硬门禁
```

`scan` 输出目录数、文件数、卷根占用、分段耗时、自证计数（`fast` / `handle` / `unreadable` / `zeroAlloc`）。`alloc` 含硬链接重复，`unique` 是去重值，`size` 是逻辑大小。

`label` 输入 dirs 表的 7 列（`path / size / alloc / files / cloud / denied / link`），输出 `path / app / cat / sub / label`，末尾是 `# gone` / `# pending` / `# totals`。加 `--previous` 才算已删路径。**回归判据按名字比，不按下标**——下标依赖排序，名字才是真结果。

测试时用 `--data-dir <临时目录>`，别碰 `%LOCALAPPDATA%\Winshir\Panz` 里的正式数据。

## 验证

改完宿主（窗口 / WebView2 / 消息泵）跑一遍自检：

```bash
cd src/Panz.App/bin/Release/net10.0/win-x64/publish
./Panz.exe --self-test
cat "$TEMP/panz-selftest.txt"   # 期望 OK: title=PANZ_SELFTEST_OK
```

它初始化 WebView2 → 导航 → 用 `ExecuteScriptAsync` 读回 `document.title` → 比对锚点。退出码 0/1。因为是 `WinExe` 没有控制台，结论同时落盘到 `%TEMP%\panz-selftest.txt`。

**单文件验证**：把 `Panz.exe` 单独拷到一个空目录，删掉 `%LOCALAPPDATA%\Winshir\Panz\native\` 再跑自检。能打出 `sqlite = 3.53.4` 才说明 `e_sqlite3.dll` 是从 exe 里解出来的，不是在旁边捡到的。

扫描口径的对账方法见 `docs/impl/scan-baseline.md`。

## 文档

- `docs/` — 规格、决策记录、设计稿、实测。索引在 `docs/README.md`
- `AGENTS.md` — 开发纪律，提交前读一遍
- `docs/decisions/ADR-005-license-and-open-source.md` — 为什么开源、为什么不签名

## 许可证

Apache-2.0，见 `LICENSE`。

## 关于未签名

安装包目前没有代码签名。第一次运行会看到 SmartScreen 的「未知发布者」，选「更多信息 → 仍要运行」。

签名要一张受信任的证书，正在走开源项目的免费申请流程，下来后补上。在那之前每个版本的 SHA256 公布在发布页，可以自己核对。

## 联系

- **报 bug、提建议**：直接开 issue，附一张出问题时的界面截图。截图里有版本、快照时间和你看到的数字，比文字描述省事
- **合作、咨询**：hello@winshir.com
- **安全漏洞**：security@winshir.com，请不要开公开 issue —— 公开的漏洞报告会在修复前先被利用
