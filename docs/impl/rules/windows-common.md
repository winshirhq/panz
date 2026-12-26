# Windows 10 / 11 公共规则表

> 用途：目录归属判定的公共基线。换台 Windows 机器仍成立的部分才写进来。
> 与脚本版 `common_rules.md`（293 行，不在本仓库内）的关系：那份是 AI 复核的第一参考，这份是**扩展版**，多了系统目录全表、官方自带应用清单、第三方应用安装路径。
> **当前不参与运行时** —— `Deriver` 用的是 `VolumeAxioms` + `fingerprints.json`（含 `appCategoryRules`），这份表是给人看和给规则层补数据用的。
> 生成时间 2026-11-01。

## 0. 依据等级

每条路径都标了来源。**不要把所有条目当成同等可信**：

| 标记 | 含义 | 用法 |
|---|---|---|
| `实测` | 本机卸载项 `InstallLocation` 或目录枚举确认（Windows 11 26200） | 可直接建规则 |
| `官方` | 微软文档 / winget manifest / 厂商安装包默认值 | 可直接建规则 |
| `常见` | 广泛使用的默认值，但本机没装、没实测 | 建规则前先看卸载项，别硬编码 |

**桌面软件没有权威的「安装量排名」数据。** 公开可查的只有两类：浏览器份额（StatCounter）和微软官方自带应用清单。下面第 3 节的排序是「装机常见程度」的经验分组，不是统计排名，别当数字引用。

另外两条贯穿全表的规律，比任何清单都重要：

- **一切以卸载项的 `InstallLocation` 为准**。这里的路径是默认值，用户装到 D 盘、绿色版、便携版全都绕开它。
- **目录形态看子树有没有单一主人，不看名字像不像**。`Program Files\<厂商>` 是容器，`Program Files\<厂商>\<产品>` 才是主体。

## 0.1 形态名：主体 / 容器 / 杂项

2026-11-02 改名，旧名是「应用 / 容器 / 非应用」。

| 中文名 | 代码值 | 判据 | 报表里的样子 |
|---|---|---|---|
| **主体** | `app` | 整棵子树有单一主人 | 合并成一行，挂在主人名下 |
| **容器** | `wide` | 本层没有主人 | 本层不出行，子目录各自出 |
| **杂项** | `nonapp` | 不归任何主体 | 归进「无主」，仍然统计占用 |
| *未归类* | `none` | 还没判过（没有任何规则命中，也没被杂项祖先覆盖） | 「按主体」视图里单独一行；「按类别」里挂在「无主」大类下 |

前三行是**规则形态**；`none` 不是规则 —— 它是「这里还没人判过」，所以只出现在报表里，不写进规则表。
杂项会向下传染（`Temp` 判了杂项，它整棵子树都是杂项）；容器不传染（子目录本来就要各自判，没判的就落进「未归类」）。

**「无主」不是分类表里的一行**（2026-11-02 摘掉），它是合成出来的：所有 `app_id` 为空、
`category_id` 也为空的目录，报表里按「类别下标 &lt; 0」归成这一档。分类表只剩真类别
（具体清单以 `AppMapSeed.DefaultCategories` 为准，别信文档里的数字）。
「无主」回答「归谁」，三个形态回答「判成什么」—— 两者是不同维度，别混着叫。

**「主体」比「应用」宽。** 判据是「这棵子树有没有单一主人」，不是「它是不是一个软件」。
`C:\Windows` 归「Windows 系统组件」这个主体，`DriverStore` 归「硬件驱动」，`$Recycle.Bin` 归「回收站」，
`System Volume Information` 归「系统还原点」—— 它们都不是应用，但都是主体，整棵子树只归它一个。

下表「形态」列沿用代码值 `app` / `wide` / `nonapp`：这些值要直接对上 `appmap.json` 和库里的 `form` 字段，
写中文反而对不上。看见 `app` 就读作「主体」。

## 1. 卷根

| 路径 | 形态 | 应用 | 类别 | 依据 |
|---|---|---|---|---|
| `C:\Windows` | app | Windows 系统组件 | 系统组件 | 实测 |
| `C:\Program Files` | wide | — | — | 实测 |
| `C:\Program Files (x86)` | wide | — | — | 实测 |
| `C:\ProgramData` | wide | — | — | 实测 |
| `C:\Users` | wide | — | — | 实测 |
| `C:\Users\Default` | app | 其他或公共用户数据 | 数据仓 | 实测（不是当前用户就算这里，见 §5.1） |
| `C:\$Recycle.Bin` | app | 回收站 | 数据仓 | 实测 |
| `C:\System Volume Information` | app | 系统还原点（卷影副本） | 系统组件 | 实测 |
| `C:\Recovery` | app | 系统恢复镜像 | 系统组件 | 实测（空机器只有 WindowsRE；整机厂有 `OEM` / `customizations` 出厂镜像，见过 4.9 GB） |
| `C:\PerfLogs` | nonapp | — | — | 实测 |
| `C:\inetpub` | app | Windows 系统组件（IIS） | 系统组件 | 实测 |
| `C:\Documents and Settings` | 跳过 | — | — | 实测（junction，指向 `C:\Users`，建规则会双算） |
| `C:\$WinREAgent` | nonapp | — | — | 常见（升级残留，通常 0 字节） |
| `C:\$Windows.~BT` / `~WS` / `~WS.~` | nonapp | — | — | 常见（功能更新临时目录） |
| `C:\Config.Msi` | nonapp | — | — | 常见（MSI 事务日志，隐藏） |
| `C:\OneDriveTemp` | nonapp | — | — | 实测 |
| `pagefile.sys` / `swapfile.sys` / `hiberfil.sys` / `DumpStack.log.tmp` | 文件，不计目录 | — | — | 实测 |

占用的坑：`pagefile.sys` + `hiberfil.sys` 常有 10–40 GB，它们在卷级 `used` 里，但不在任何目录里 —— 这部分会落进 hidden，不是漏扫。

## 2. `C:\Windows` 下

| 路径 | 形态 | 应用 | 类别 | 依据 |
|---|---|---|---|---|
| `WinSxS` | app | Windows 系统组件 | 系统组件 | 官方 |
| `System32` / `SysWOW64` | app | Windows 系统组件 | 系统组件 | 实测 |
| `assembly` / `Microsoft.NET` | app | Windows 系统组件 | 系统组件 | 实测 |
| `servicing` | app | Windows 系统组件 | 系统组件 | 实测 |
| `SoftwareDistribution` | app | Windows 系统组件 | 系统组件 | 官方 |
| `Installer` | app | Windows 系统组件 | 系统组件 | 官方（MSI 缓存） |
| `System32\DriverStore` / `FileRepository` | app | 硬件驱动 | 硬件驱动 | 实测 |
| `System32\config` | app | Windows 系统组件 | 系统组件 | 常见（注册表 hive） |
| `System32\LogFiles` / `System32\winevt\Logs` | nonapp | — | — | 实测 |
| `Temp` / `SystemTemp` / `CbsTemp` | nonapp | — | — | 实测 |
| `Logs` / `Panther` / `debug` / `Minidump` / `LiveKernelReports` | nonapp | — | — | 实测 |
| `Prefetch` / `WDI` / `diagnostics` / `tracing` / `PLA` / `Performance` | nonapp | — | — | 实测 |
| `Fonts` | app | Windows 系统组件 | 系统组件 | 实测 |
| `Boot` | app | Windows 系统组件 | 系统组件 | 实测 |
| `Vss` | app | Windows 系统组件 | 系统组件 | 实测 |
| `Web`（壁纸） | app | Windows 系统组件 | 系统组件 | 实测 |
| `System32\WindowsPowerShell` | app | Windows 系统组件 | 系统工具与安全 | 实测（PowerShell / 终端 2026-12-26 口径统一到系统工具与安全） |
| `Windows Defender` / `Windows Defender Advanced Threat Protection` | app | Windows 安全中心 | 系统工具与安全 | 实测 |
| `SystemApps` / `SystemResources` / `ShellExperiences` / `ImmersiveControlPanel` | app | Windows 系统组件 | 系统组件 | 实测 |
| `Globalization` / `Registration` / `schemas` / `PolicyDefinitions` / `appcompat` / `apppatch` | app | Windows 系统组件 | 系统组件 | 实测 |

**WinSxS 的占用不能直接信。** 微软官方说明：WinSxS 里大量文件是指向 `System32` 等其他位置的硬链接，资源管理器算出来的体积包含这些重复部分，实际独占要小得多。这就是本项目「占用按路径排序后第一个算、其余记 link」那条口径的由来。

## 3. `C:\Program Files` 下的系统组件

这些是随系统分发的，不装在 `C:\Windows` 下，但永远归「Windows 系统组件 / 系统组件」（PowerShell / 终端按 2026-12-26 口径归系统工具与安全）。两个 Program Files 都可能有对应目录。

| 目录 | 应用 | 类别 | 依据 |
|---|---|---|---|
| `Windows NT` / `Internet Explorer` / `Windows Media Player` / `Windows Photo Viewer` | Windows 系统组件 | 系统组件 | 实测 |
| `WindowsPowerShell` | Windows 系统组件 | 系统工具与安全 | 实测（PowerShell / 终端口径） |
| `Windows Mail` | Windows 系统组件 | 系统组件 | 实测 |
| `Windows Defender` / `Windows Defender Advanced Threat Protection` | Windows 安全中心 | 系统工具与安全 | 实测 |
| `Common Files\Microsoft Shared` / `Common Files\System` | Windows 系统组件 | 系统组件 | 常见 |
| `ModifiableWindowsApps` | wide | — | 实测（商店应用可写区） |
| `Reference Assemblies` / `Microsoft.NET` / `MSBuild` / `dotnet` | .NET | 开发工具 | 实测 |
| `Microsoft SDKs` / `Windows Kits` | Windows SDK | 开发工具 | 实测 |
| `Windows App Certification Kit`（在 ProgramData） | Windows SDK | 开发工具 | 实测 |
| `WSL` | WSL | 虚拟机与容器 | 实测 |
| `Application Verifier` | Windows SDK | 开发工具 | 实测 |
| `Microsoft Visual Studio` / `Microsoft Visual Studio\2022\BuildTools` | Visual Studio | 开发工具 | 实测 |

`Program Files (x86)\Microsoft` 是 **wide**，不是 app：Edge、VS、SDK、.NET 都塞在下面，各自判。

## 4. `C:\ProgramData` 下

| 路径 | 形态 | 应用 | 类别 | 依据 |
|---|---|---|---|---|
| `Package Cache` / `Intel Package Cache {GUID}` | nonapp | — | — | 实测（安装缓存，几十个厂商的 msi 堆一起） |
| `Packages` | wide | — | — | 实测（UWP 应用数据） |
| `Microsoft` | wide | — | — | 实测（先排除微软独立产品，见下） |
| `Microsoft\Windows\WER` | app | Windows 系统组件 | 系统组件 | 常见 |
| `Microsoft\Windows Defender` / `Windows Security Health` | app | Windows 安全中心 | 系统工具与安全 | 实测 |
| `USOShared` / `USOPrivate` | app | Windows 系统组件 | 系统组件 | 实测（更新协调器） |
| `regid.1991-06.com.microsoft` | app | Windows 系统组件 | 系统组件 | 实测（Office / MSI 注册） |
| `Microsoft\VisualStudio` / `Microsoft\EdgeUpdate` / `Microsoft\NetFramework` | 归各自 app | Visual Studio / Edge / .NET | 开发工具 / 浏览器与商店 / 开发工具 | 实测 |

`ProgramData\Microsoft` 下要先剔除微软独立产品再判系统目录。已知独立产品：Visual Studio、Edge、Office、ClickToRun、Teams、OneDrive、VS Code、NuGet、SQL Server、Azure、PowerShell、.NET、Skype、WinAppRuntime、Windows Defender、Windows Security Health。

**`ProgramData\Windows Master Store` 不是 Windows 标准目录** —— 名字像系统组件，实际是第三方，必须查证再判。

## 5. 用户目录

| 路径 | 形态 | 依据 |
|---|---|---|
| `AppData` | wide | 实测 |
| `AppData\Local` / `Roaming` / `LocalLow` | wide | 实测 |
| `AppData\Local\Programs` | wide | 实测（用户级安装区） |
| `AppData\Local\Microsoft` | wide | 实测 |
| `AppData\Local\Packages` | wide | 实测（UWP 数据） |
| `AppData\Local\Temp` | nonapp | 实测 |
| `AppData\Local\CrashDumps` / `D3DSCache` / `CEF` | nonapp | 实测 |
| `Downloads` / `Music` | 用户数据，非应用 | 实测 |
| `Pictures` | app「图片」/ 数据仓 | 见下 |
| `Videos` | app「视频」/ 数据仓 | 见下 |
| `Documents` | **不设 app，保持无主** | 见下（里面装的是游戏存档和软件数据，不是文档） |
| `Desktop` | app「桌面」/ 数据仓 | 见下 |
| `OneDrive` | OneDrive / 云盘与同步 | 实测 |
| `.vscode` / `.nuget` / `.cargo` / `.gradle` / `.m2` / `.conda` / `.ssh` | nonapp（开发缓存，没有独立产品） | 实测 |

**`Desktop` / `Pictures` / `Videos` 按位置归主体**（2026-12-03）。判据不是「里面是什么」，是「用户怎么找它」—— 往这些地方放东西的人按位置认，不按软件认。`fingerprints.json` 里各落一条，主体名分别是「桌面」「图片」「视频」，类别都是 `数据仓`，`vol: sys`，`s: 88`（和 `program files\cpuid` 同档：可能是产品，也可能不是）。

**`Documents` 是例外，不能设 app。** 实测本机 `OneDrive\文档` 底下 15 个子目录：`FromSoftware` / `Larian Studios` / `Koei` / `KoeiTecmo` / `My Games` / `DragonNest` / `NBGI` / `Frontier Developments` / `FLiNGTrainer` / `Cherry Fusion` / `FrameView` / `MuMu共享文件夹` —— 全是游戏存档和外设软件的数据目录，没有一个是真文档。微信的 `xwechat_files`、QQ 的 `Tencent Files` 默认也落在这里。设成 app 之后，`Labeler.cs:198` 的 `sealedOf[path] = appName.Length > 0` 会让这些子目录**全部继承「文档」**，微信几十 GB 会算进「文档」，「按软件看占用」这个核心能力直接失效。所以 `Documents` 保持无主：里面的软件目录照常走 `RuleDataDir` 归各自的应用，散文件进「未归类」。

**`Documents` 这一层在 `traits.excludePaths` 里**（路径级，精确匹配），推导见到直接放弃判断，不产生候选，留在待复核里等人自己定是**容器**还是**主体**。不这么做的话，它底下随便躺一个 exe（绿色小工具、游戏启动器），exe 层就会把整个 `Documents` 判成那个东西，连带微信几十 GB 一起归错。用户把它判成容器之后，子目录才会浮上来各自归位，那些 `xwechat_files` 那时才被 `RuleDataDir` 认成微信。详见 `SPEC-path-fingerprint.md` §2.1。

> `My Games` / `Saved Games` 现在**不排除**。它们在 `Documents` 被排除期间根本浮不上来；等它变成容器、
> 这两个真的进了待复核，如果确实被推成某个游戏名，再考虑加 —— **但只加到 `excludePaths`（路径级），
> 不恢复名字匹配**，那条误伤面太大。判据见 `SPEC-path-fingerprint.md` §2.1 的注。

三条规则的共同代价，改之前必须知道：

1. **`app` 形态整棵吞。** 桌面上的 `WeChat Files`、`Pictures\Tencent` 这类会被归成「桌面」「图片」而不是微信 —— `RuleDataDir` 在 derive 阶段跑，而指纹命中后这些目录根本不进 pending。想只吞一层做不到：`PathGlob` 的 `*` 跨反斜杠，没有「只认这一层」的写法。`Pictures` / `Videos` 敢开是因为里面基本都是同质数据；`Documents` 不敢开就是这个原因。
2. **只覆盖「目录没被 OneDrive 接管」的机器。** `users\<user>\onedrive` 是 `app`，`Labeler.cs:165` 的 `parentSealed` 一旦为真，子目录连 `map.Match` 都不调用。所以 `users\<user>\onedrive\桌面` 这类条目**写了也永远轮不到**，不要加 —— 死规则比没有规则更难排查。开了 OneDrive 备份的机器上，这几个目录会整体归 OneDrive / 云盘与同步，这个是合理的（体积由同步决定）。
3. **归类 ≠ 能删。** 归到「数据仓」只让体积看得见，不解决「哪些能删」。东西放桌面，语义就是「我还要用」；判断能不能删得看文件类型（装完没用的 `.exe` / `.msi`），那是清理建议，不在指纹规则里。

### 5.1 多用户机器：其他用户的目录整棵归一个主体

`C:\Users\<其他用户名>` 整棵归主体 **「其他或公共用户数据」/ 类别 `数据仓`**（2026-12-03）。

判据在 `Deriver.IsOtherUserHome`：`c:\users\<name>` **恰好两层**，且 name 不是当前登录用户。
当前用户名取 `PathCanon.LocalUserName()`（`%USERPROFILE%` 的最后一段），**不是** `Environment.UserName` —— 改过名或微软账号登录时两者不一致。

命中后不再往下判，连 `RuleDataDir` 都不跑。理由两条：别人的 `xwechat_files` 判成「微信」，只是把一个跟当前用户无关的体积记到他可能没装的软件头上；而且多用户机器上这些目录的子目录量很大，逐个判会吃掉 exe 扫描预算（每轮上限 200 次），拖慢当前用户自己的归类。

**包含 `Default` / `Public`。** 它们不是「别人」，但同样不属于当前用户，归这里比散在「系统组件」「未归类」里更能回答「这块是谁占的」。`Default` 原来的指纹条目（判「Windows 系统组件」）因此删掉了。

`All Users` / `Default User` 是 junction，扫描器本来就不跟进（本机实测不在 `dirs` 表里），走不到这条判据，不会双算。

> ⚠️ **这件事没法用指纹规则做。** `PathCanon.For` 把 `users\<任何非保留名>` 一律换成 `<user>`，
> 规则层区分不了当前用户和其他用户（2026-12-03 查证）。只能在代码里判。
>
> ⚠️ **但只靠推导不够，会自动归档再补一层（2026-12-05）。** 推导只处理**进了待复核**的目录，
> 而待复核有 1 MB 门槛 —— 0 字节 / 几百 KB 的用户目录根本不进来。它自己没被 Judged 不要紧，
> 要命的是它的子目录会被 `users\<user>\desktop` / `pictures` / `videos` 这类指纹抢走：
> `<user>` 是「任意用户名」，于是**别人家的桌面被算成当前用户的桌面**。
>
> 所以 `AutoClassify.SeedOtherUserHomes` 在每次自动归档开头枚举 `%USERPROFILE%` 的父目录
> （`C:\Users`），把除当前用户以外的每个目录写成精确规则（`source=auto`，note 以
> 「自动 · 非当前用户的用户目录」开头），整棵封住。精确规则在 `AppMap.Match` 里排在指纹之前，
> 子目录于是继承，指纹没有机会。规则持久，换用户后要能自愈 —— 同一函数会删掉「当前用户那条
> 由它自己写的规则」（note + `source=auto` 双条件认领），用户手工改过的不碰。
>
> 于是同一条公理有两个出口：**规则表优先（常态）**，推导兜底（规则表没跑到时，例如 CLI 直接 derive）。

这条是硬公理：`AppData` 及其 `Local` / `Roaming` / `LocalLow` / `Local\Programs` / `Local\Microsoft` / `Local\Packages` 一律 wide，再深的层才靠证据。理由：`AppData\Local` 装着所有应用的数据，取最深处的 exe 命名必错（实测 15.2 GB 被判成「PowerToys (Preview)」）。

## 6. 系统自带应用（官方清单）

Windows 11 24H2 的安装介质自带 36 个商店应用（微软 Tech Community，2025-06 起的镜像）。它们装在 `C:\Program Files\WindowsApps\<包名>_<版本>_<架构>__<发布者哈希>`，数据在 `AppData\Local\Packages\<包名>_<发布者哈希>`。

清单：闹钟和时钟、应用安装程序、AV1 视频扩展、AVC 编码器扩展、Bing 搜索、计算器、相机、Clipchamp、跨设备体验主机、获取帮助、HEIF 图像扩展、HEVC 视频扩展、媒体播放器、Microsoft Store、Microsoft To Do、记事本、Office 中心、画图、手机连接、Power Automate、快速助手、原始图像扩展、截图工具、纸牌、录音机、便笺、商店购买应用、VP9 视频扩展、天气、Web 媒体扩展、WebP 图像扩展、Windows 安全中心、Windows Web 体验包、Xbox Game Bar、Xbox 语音转文本覆盖、Windows 小组件。

处理原则：

- 包名里的版本会变，**规则只写包名前缀**：`windowsapps\microsoft.windowsnotepad_*`
- 发布者哈希固定可认：`8wekyb3d8bbwe` = 微软商店包，`cw5n1h2txyewy` = Windows 系统包
- **没有友好名的包不建应用**。DisplayName 回退成包名（`Microsoft.VCLibs.*` / `Microsoft.UI.Xaml.*` / `WindowsAppRuntime.*`）的一律是运行时组件，建出来就是垃圾应用
- 媒体扩展（HEIF / HEVC / AV1 / VP9 / WebP / RAW / Web Media）单个几十 MB，归「系统组件」，别按名字拆成一堆应用
- **语音识别包 / TTS 音色包同理**，归「Windows 系统组件」，不按 locale × 音色逐个建主体 —— 这类包按语言和音色组合增长（en-US/Jenny、en-GB/Aria、zh-CN/Xiaoxiao…），逐个起名是打地鼠。两条前缀通配盖住：`microsoftwindows.speech.*`（识别）和 `microsoftwindows.voice.*`（合成）。**不能写成 `microsoftwindows.*`** —— 那样会把 `microsoftwindows.crossdevice_*`（归「手机连接」）一起吞掉
- **版本号会变的包用包名前缀通配（`包名.*`），不要用 `包名_版本号_*`。** 2026-12-04 实测：78 条 `windowsapps` 条目里 73 条把版本写死在键里，结果另一台机器上 `microsoft.ui.xaml` 的 2.1 / 2.4 / 2.6 / 2.7、`net.native.framework` 的 1.7、`windowsappruntime` 的 1.1 全部未命中 —— 基线里只有 2.8 / 2.2 / 1.3-1.8，版本一变就漏。改成 `microsoft.ui.xaml.*` / `microsoft.net.native.framework.*` / `microsoft.windowsappruntime.*` 三条前缀通配，一次管住所有版本和架构。`microsoft.vclibs.*` 一直是这个写法。**加包条目前先问一句：这个包的版本号会变吗？会变就走 `.*`。**
- **`应用安装程序`（`Microsoft.DesktopAppInstaller_*`，同时承载 `winget`）归「系统组件」**，不归「系统工具与安全」，也不归「开发工具」。它是双击 `.msix/.appx` 时执行安装的管道，用户不主动打开，也删不掉 —— 和 `vclibs` / `windowsappruntime` / `webview2` 同性质（都是 Store 投递的 Windows 组件），只是它是安装器而不是运行时。`winget` 命令行确实像开发工具，但那 22 MB 是包本体，不是使用痕迹。指纹 2 条、`appCategoryRules` 的 3 个关键词同批指向这里，规则层只留一个答案
- **整机厂的组件目录：厂商级通配 + 例外精确条目**（2026-12-05，华为）。`program files\huawei` 下一层十几个目录，各是一个服务（`hiview` 诊断 / `hms core` 推送 / `penkit` 手写笔 / `wucs` …），全归「华为服务组件」。**逐个写一条精确路径是打地鼠** —— 厂商换个版本就多两个目录。三条通配盖住（`program files\huawei\*` / `programdata\huawei\*` / `users\<user>\appdata\roaming\huawei\*`），16 条精确条目降到 3 条。**但同目录下真有独立主体的必须留精确条目压住通配**：`appgallery`（应用市场）/ `cloud`（云空间）/ `pcmanager`（电脑管家）。指纹匹配是**先精确后通配**（`FingerprintDb.cs:318`），所以 5 条精确条目仍在通配之前生效 —— 这是「通配省条目、精确保主题」的通用做法，不是华为专用。判据：**通配只能用在「这些子目录确实同属一个主体」的位置**，`huawei` 那一层同属，`appgallery` 不是

## 7. 高频第三方应用与安装路径

排序是装机常见程度的经验分组，不是统计排名。**同一应用常有 64 位 / 32 位两个落点，两个都要查。**

### 7.1 浏览器

这一节的主体归类别 **`浏览器与商店`**（2026-12-04 由「浏览器」改名）。Microsoft Store 也在同一个类别下 —— 见 §6 那张系统自带应用清单。两者都是「获取软件 / 内容」的入口，分开摆看不出这块体积的规模。

| 应用 | 默认路径 | 依据 |
|---|---|---|
| Google Chrome | `Program Files\Google\Chrome\Application`（64 位）/ `Program Files (x86)\Google\Chrome\Application`（32 位）/ 用户级 `AppData\Local\Google\Chrome\Application` | 常见 |
| Microsoft Edge | `Program Files (x86)\Microsoft\Edge\Application` | 实测 |
| Edge WebView2 Runtime | `Program Files (x86)\Microsoft\EdgeWebView\Application` | 实测 |
| Mozilla Firefox | `Program Files\Mozilla Firefox` / `Program Files (x86)\Mozilla Firefox` | 常见 |
| 360 安全浏览器 | `Program Files (x86)\360\360se6` | 常见 |
| QQ 浏览器 | `Program Files (x86)\Tencent\QQBrowser` | 常见 |
| 搜狗浏览器 | `Program Files (x86)\SogouExplorer` | 常见 |
| 夸克 | `AppData\Local\Programs\Quark` | 实测 |

浏览器份额（StatCounter 2026-09，桌面口径）：Chrome 65.1%、Edge 14.6%、Safari 8.1%（Windows 上没有）、Firefox 6.1%、Opera 2.4%。中国区桌面：Chrome 52.4%、Edge 26.8%、360 8.5%、QQ 3.7%、Firefox 3.3%、Safari 3.1%、搜狗 1.7%。

### 7.2 通讯与办公

| 应用 | 默认路径 | 依据 |
|---|---|---|
| 微信（4.x） | `Program Files\Tencent\Weixin` | 实测 |
| 微信（3.x 旧版） | `Program Files (x86)\Tencent\WeChat` | 常见 |
| QQ（NT 版） | `Program Files\Tencent\QQNT` | 常见 |
| QQ（旧版） | `Program Files (x86)\Tencent\QQ` | 常见 |
| 企业微信 | `Program Files (x86)\WXWork` | 官方（金山安装文档） |
| 钉钉 | `Program Files (x86)\DingDing` | 常见 |
| 飞书 | `AppData\Local\Feishu` / `Program Files\Lark` | 常见 |
| Microsoft Office（即点即用） | `Program Files\Microsoft Office\root\Office16`（32 位在 `Program Files (x86)`） | 常见 |
| WPS Office | `Program Files\WPS Office` / `AppData\Local\Kingsoft\WPS Office` | 常见 |
| Adobe Acrobat Reader | `Program Files\Adobe\Acrobat DC` / `Program Files (x86)\Adobe\Acrobat Reader DC` | 常见 |
| Telegram Desktop | `AppData\Roaming\Telegram Desktop` | 常见 |
| Discord | `AppData\Local\Discord` | 常见 |
| Zoom | `AppData\Roaming\Zoom` | 常见 |
| Microsoft Teams（经典） | `AppData\Local\Microsoft\Teams` | 常见 |

通讯类有个共同点：**数据目录和程序目录都是大头**。微信的 `Documents\WeChat Files` / `AppData\Roaming\Tencent` 往往比程序本身大一个数量级，归 app 时两边都要算。

### 7.3 开发工具

| 应用 | 默认路径 | 依据 |
|---|---|---|
| Git | `Program Files\Git` | 实测 |
| Node.js | `Program Files\nodejs` | 常见 |
| Visual Studio Code | `AppData\Local\Programs\Microsoft VS Code` | 实测 |
| Visual Studio | `Program Files\Microsoft Visual Studio\2022\<Edition>` / `Program Files (x86)\Microsoft Visual Studio\2022\BuildTools` | 实测 |
| .NET SDK / Runtime | `Program Files\dotnet` | 实测 |
| Python | `AppData\Local\Programs\Python\Python3xx` / `Program Files\Python3xx` | 常见 |
| JetBrains 系列 | `AppData\Local\Programs\<IDE>` / `Program Files\JetBrains` | 常见 |
| Docker Desktop | `Program Files\Docker\Docker` | 常见 |
| Neovim | `Program Files\Neovim` | 实测 |
| Windows SDK | `Program Files (x86)\Windows Kits` / `Program Files (x86)\Microsoft SDKs` | 实测 |
| WSL | `Program Files\WSL` | 实测 |

开发工具的重灾区是**包缓存**，它们都很大且一定判 nonapp：`AppData\Local\npm-cache`、`AppData\Local\pip`、`AppData\Roaming\NuGet`、`AppData\Local\NuGet`、`.cargo`、`.gradle`、`.m2`、`AppData\Local\uv`、`AppData\Local\Yarn`。

### 7.4 影音与游戏

| 应用 | 默认路径 | 依据 |
|---|---|---|
| PotPlayer | `Program Files\DAUM\PotPlayer` | 实测（`DAUM` 是厂商目录，wide） |
| VLC | `Program Files\VideoLAN\VLC` | 常见 |
| 网易云音乐 | `Program Files (x86)\Netease\CloudMusic` | 常见（`Netease` 是厂商目录） |
| QQ 音乐 | `Program Files (x86)\Tencent\QQMusic` | 实测 |
| Steam | `Program Files (x86)\Steam` | 常见（本机在别处） |
| Steam 游戏库 | `<任意盘>\Steam\steamapps\common\<游戏名>` | 实测 |
| Epic Games | `Program Files\Epic Games\<游戏名>` | 常见 |
| WeGame | `Program Files (x86)\WeGame` / `Program Files\Tencent\WeGame` | 常见 |
| 暴雪战网 | `Program Files (x86)\Battle.net` | 常见 |

**游戏库可以装在任何盘**，`F:\Games\Steam\steamapps\common` 这种路径实测存在。判归属认 `steamapps\common` 这个结构，不认盘符。

### 7.5 系统工具与安全

| 应用 | 默认路径 | 依据 |
|---|---|---|
| 7-Zip | `Program Files\7-Zip` | 实测 |
| WinRAR | `Program Files\WinRAR` | 常见 |
| Everything | `Program Files\Everything` | 常见 |
| Notepad++ | `Program Files\Notepad++` | 常见 |
| 火绒安全 | `Program Files\Huorong\Sysdiag` | 常见 |
| 360 安全卫士 | `Program Files (x86)\360\360Safe` | 常见 |
| 腾讯电脑管家 | `Program Files (x86)\Tencent\QQPCMgr` | 常见 |
| 卡巴斯基 | `Program Files (x86)\Kaspersky Lab` | 实测（`Kaspersky Lab` 是厂商目录） |
| 迅雷 | `Program Files (x86)\Thunder Network\Thunder` | 常见 |
| ToDesk | `Program Files\ToDesk` | 常见 |
| 向日葵 | `Program Files\Oray\SunLogin` | 常见 |
| PowerToys | `AppData\Local\PowerToys` | 实测（注意不在 `Programs` 下） |
| CPU-Z | `Program Files\CPUID`（厂商目录，wide；产品在 `CPU-Z` 子目录） | 实测 |

### 7.6 云盘与同步

| 应用 | 默认路径 | 依据 |
|---|---|---|
| OneDrive | `Program Files\Microsoft OneDrive` / `AppData\Local\Microsoft\OneDrive` | 实测 |
| 百度网盘 | `Program Files\Baidu\BaiduNetdisk` / `Program Files (x86)\Baidu\BaiduNetdisk` | 常见 |
| 阿里云盘 | `Program Files\AliyunDrive`（NSIS 安装器，也可能落到 `AppData\Local\Programs`） | 常见（未实测，以卸载项为准） |
| 坚果云 | `Program Files\Nutstore` | 常见 |
| Dropbox | `Program Files (x86)\Dropbox` / `AppData\Roaming\Dropbox` | 常见 |

**云盘目录必须传 `CloudRoots`**，否则重解析点（占位文件）整片跳过 —— 实测漏 84 GB。另外云占位目录的逻辑大小可观但分配大小接近 0，`-MinMB` 门槛按 `Size` 判，按 `Alloc` 会整棵漏掉。

### 7.7 输入法

| 应用 | 默认路径 | 依据 |
|---|---|---|
| 搜狗输入法 | `Program Files (x86)\SogouInput` | 常见 |
| 百度输入法 | `Program Files (x86)\Baidu\BaiduInput` | 常见 |
| 微软拼音 | 系统内置，`C:\Windows\InputMethod` | 实测 |
| 小鹤音形 | `Program Files\FlyPYInput` | 实测 |

输入法的用户词库在 `AppData\Roaming\<厂商>` 和 `AppData\Local\Low`，往往几百 MB。

## 8. 驱动与硬件套件（一律 wide）

`Program Files\NVIDIA Corporation`、`Program Files (x86)\NVIDIA Corporation`、`ProgramData\NVIDIA`、`ProgramData\NVIDIA Corporation`、`Program Files (x86)\Intel`、`ProgramData\Intel`、`Program Files (x86)\Realtek`、`ProgramData\Realtek`、`Program Files (x86)\AMD`、`ProgramData\AMD`、`Program Files\Samsung`、`Program Files (x86)\Samsung`、`Program Files\Corsair`、`ProgramData\Corsair`、`Program Files\Nefarius Software Solutions`、`Program Files\CPUID`。

判据是**厂商目录 vs 产品目录**，不看 Publisher（同厂商不同产品 Publisher 必然相同）：

- 产品名与卸载项 DisplayName 互为前缀（`NZXT CAM 4.76.6` / `NZXT CAM`）→ 产品目录，判 app
- 毫无关系（`Program Files\Netease` 下装「网易UU加速器」）→ 厂商目录，判 wide
- 最硬的证据是**共用根**：两个卸载项把同一目录写成 InstallLocation（`NVIDIA App` 与「NVIDIA 图形驱动程序」都指 `NVIDIA Corporation`）→ 必然容器

例外：厂商目录下 `Component=false` 只有 1 条、其余全是它的 `Component=true`，且 InstallLocation 或名字对得上子目录 → 整棵归那个产品。例：`(x86)\Samsung` 下「Samsung Magician」（false）+「RAPID Mode」（true，Magician 的组件）→ 整棵归 Samsung Magician。

## 9. 明确不进公理

这些只在部分机器上存在，写进公共基线会让规则表误判别的机器：

- 主板 / 外设专用：`C:\MSI`、`Program Files\ENE`、`Program Files\NZXT CAM`、`Program Files\Razer`、`Program Files\Logitech`
- 本机特有软件：`Program Files\Process Lasso`、`Program Files\Sunshine`、`Program Files\FlyPYInput`、`ProgramData\DuoduoIME4`
- 名字可疑的伪系统目录：`ProgramData\Windows Master Store`、`ProgramData\PC Manager Store`
- 任何带租户名 / GUID / 版本号的路径

## 10. 判定时的三个硬约束

1. **安装区内禁止判 nonapp**。`Program Files` / `Program Files (x86)` / `ProgramData` / `WindowsApps` / `AppData\Local\Packages` 下面的东西是软件，判 nonapp 会把整棵子树封死，里面真正的应用一起被吞进「无主」。
2. **有开始菜单快捷方式 ≠ 独立产品**。`Windows Kits\10\App Certification Kit` 有快捷方式，但卸载项全是 `Component=true`，它是 SDK 自带工具。判 wide 必须有 `Component=false` 的卸载项或 AppX 支撑。
3. **不要为少报 pending 去标 nonapp**。这个形态是封闭的，一次判错整棵子树都不再细分，而且不会报错。

## 11. 已知缺口

- **安装路径会变**：微信 3.x → 4.x 从 `WeChat` 改成 `Weixin`，QQ 从 `QQ` 改成 `QQNT`。清单里的路径是某一时刻的快照，判断逻辑不能写死字符串。
- **绿色版 / 便携版没有卸载项**，只能靠 exe 版本资源或开始菜单快捷方式。`Everything`、`CPU-Z`、`Notepad++` 这类经常这么装。
- **`C:\Windows\Installer` 里的 msi 与 `ProgramData\Package Cache` 重复**（同一份安装包两处），算占用时不要重复计。
- **WinSxS 硬链接**：这里的体积与 `System32` 重叠，跨目录求和会虚高。
