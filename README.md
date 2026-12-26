# Panz

[![build](https://github.com/winshirhq/panz/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/winshirhq/panz/actions/workflows/build.yml)

Windows 磁盘占用分析。扫描磁盘目录，按归属分类，还原每个软件的真实占用。支持历史扫描对比，看清这段时间谁在涨。

体积小，占用低，装上就能用。界面离线，数据只存在本机。

![Panz 主界面：顶部是各卷当前快照与四张概览卡（目录树合计、NTFS 元数据、预留存储、隐藏的目录），中间是占用增长与缩减各前五名，下面是按主体归类的明细表](docs/images/overview.png)

## 它解决的问题

磁盘满了，资源管理器只会按文件夹告诉你大小。你真正想知道的是：

- 这 300 GB 是哪些软件的 —— 一个软件的数据散在 `Program Files`、`AppData\Local`、`AppData\Roaming`、`ProgramData`，加起来才是它的真实体积
- 这个月 C 盘多了 20 GB，是谁涨的

别的磁盘分析工具把目录树做到了极快，但看到的还是文件夹。Panz 默认按主体看，第一眼回答的是「磁盘都是谁占的」。

## 怎么用

1. **装** —— 下安装包双击装；或者下免安装 zip，解压到任意目录直接跑 `Panz.exe`。Win10 1809+ 或 Win11。需要 Edge WebView2 Runtime：Win11 自带，Win10 装过 Edge 就有。缺了或者版本太旧，程序会提示去哪下载
2. **扫** —— 点上面的「扫描」按钮，选权限（见下）
3. **看四张卡** —— 目录树合计 / NTFS 元数据 / 预留存储 / 隐藏的目录·大小。四张加起来就是「已使用」，每张卡右上角「?」有口径
4. **归类** —— 扫描只知道目录占多少，不知道它属于谁。标题栏「规则 → 待复核」里逐条定形态 / 主体 / 分类。归完切到「按主体」，整块盘就变成一张按软件排的表 —— 谁占了多少，一眼看完
   - 大部分目录不用手工点：内置了一批常见目录规则和推导算法，系统和应用的目录会先自动归好
   - 剩下拿不准的交给 AI 取证 —— 它自己去找证据（版本信息、卸载项、快捷方式这些线索），给出归属建议，你确认就行
5. **看变化** —— 每次扫描存一份快照，只追加不覆盖。卷详情上方开「对比」，选一份基线看两个时间点之间谁涨了谁降了

完整走法在标题栏「帮助」里，六节，从零开始。

## 权限

扫描前问一次，两种：

- **管理员权限** —— 能读到系统目录，扫描也快得多 —— 提权后直接读 NTFS 的文件索引表，几秒钟扫完普通权限需要几分钟的盘。会弹一次 UAC，需要点「是」
- **普通权限** —— 不弹窗直接扫，但很多系统目录读不到，那部分算进「隐藏的目录 / 大小」，扫描比管理员权限慢。

两种权限扫出来的快照**不能直接对比**，所以尽量固定用一种，别来回换。

## 接入模型（可选）

不配也能用，整套归类可以纯手工做。

配了之后多两件事：

- **AI 生成概述** —— 把这份快照的变化数字写成一段人话
- **AI 取证** —— 给判不出归属的目录找证据，给出形态 / 主体 / 分类的建议

两个功能首次使用都会弹一次隐私说明，写明给模型提供什么、不提供什么。同意后不再弹。

配置在「设置 → 模型配置」，两档可选：

- **自定义**：填接口地址、模型名、API Key，支持 OpenAI 兼容接口（请求带 `model`），保留「测试连接」；
- **免费试用**：只填授权码（`pz_live_…`，小程序「接入」页复制），走 Panz 免费通道
  （`https://panzapi.winshir.com/ai/relay`，请求不带 `model`），没有测试连接，保存自动生效。

高级功能在标题栏「高级」页：激活 / 取消激活、规则库升级（打开不自动联网检查，点按钮才联网）。命令行工具 `panzcli.exe` 随客户端安装包装在应用目录，随客户端一起更新、卸载，不用另外装。

## 数据在哪

扫描数据在 `%LOCALAPPDATA%\Winshir\Panz`，只存本机，不上传。删掉这个目录等于清空全部扫描历史；备份就是关掉程序，拷这一个目录。

自定义档的模型配置是单独一份，在 `%USERPROFILE%\.panz\model.json`（接口地址、模型名、API Key，明文保存）。卸载程序不会删它 —— 要清自己删。

里面还可以手写三个隐藏的取证预算字段（**默认生成的 `model.json` 不写、设置界面不显示**；只对自定义档生效，免费试用档恒用默认 6 / 3 / 12 并忽略它们）：`maxRounds`（复核最多几轮，默认 6，合法 1–20）、`maxCallsPerRound`（单轮最多取证调用次数，默认 3，合法 1–10）、`maxEvidenceCalls`（整条复核累计最多取证调用次数，默认 12，合法 1–60）。缺失 / 非数字 / 超界一律回落该字段默认值；保存其它配置时手写的字段原样保留。

免费试用的档位（`ai.mode`）与授权码（`ai.trialKey`）在数据目录的 `settings.json`。

程序出网都要你主动触发：点「关于 → 检查更新」；在标题栏「高级」页点激活 / 取消激活 / 升级规则库 / 免费领取激活码 / 获取；以及配好模型后在「设置 → 模型配置」里主动使用 AI 功能。完整说明见 [`PRIVACY.md`](PRIVACY.md)。

## 代码签名

安装包、`Panz.exe`、`Panz.Helper.exe`、`panzcli.exe` 都用 Certum 的 OV 云签名证书签了名，发布者显示 Shanghai Wenxun Information Service Co., Ltd.。证书刚启用，Windows SmartScreen 在声誉积累起来之前仍可能提示一次，选「更多信息 → 仍要运行」。

每个版本的产物 SHA256 公布在发布页的 `SHA256SUMS.txt`，可以自己核对。

## 从源码构建

需要 .NET 10 SDK 和 Visual Studio 2022 Build Tools 的 C++ 工作负载 —— NativeAOT 要后者。

```bash
dotnet build Panz.sln -c Release     # 只编译，不出 exe
cmd //c "tools\publish_all.bat"       # 依次出 panzcli.exe、Helper、Panz.exe 和安装包
dotnet run -c Release --project tests\Panz.Cli.Tests\Panz.Cli.Tests.csproj   # CLI 单测
```

`cmd //c` 只有 Git Bash 需要。打安装包要先装 Inno Setup 6：`winget install JRSoftware.InnoSetup`。
发布目录里 `e_sqlite3.dll` 只有一份，`Panz.exe` / `Panz.Helper.exe` / `panzcli.exe` 共用。本地构建不签名；签名只在 CI 发版时做（需要 SimplySign 凭据）。

## 文档

- 用法教程 —— 程序里标题栏「帮助」
- 规格、决策记录、设计稿 —— `docs/`，索引在 `docs/README.md`
- 开发纪律 —— `AGENTS.md`，改代码前读一遍

## 许可证

Apache-2.0，见 `LICENSE`。

## 联系

- 报 bug、提建议 —— 开 issue，附一张出问题时的界面截图，比文字描述省事
- 合作、咨询 —— <hello@winshir.com>
- 安全漏洞 —— <security@winshir.com>，请不要开公开 issue
