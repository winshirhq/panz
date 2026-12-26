# AGENTS.md —— 在这个仓库里干活的纪律

> 使用说明在 `README.md`，设计在 `docs/`。这里只放做法。
> 人和 agent 都适用；别处说法冲突时以这里为准。

## 1. 测试分级

**先说一条会白跑半小时的**：受限环境（CI / agent 沙箱）里，Chromium 自带的渲染进程沙箱和宿主的作业对象冲突 —— 进程照常起来、`paint erase` 正常、`input window ok` 正常，**只有页面不渲染**：窗口一片深色，日志里没有「导航完成」，或者直接 `webview 导航失败：COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_ABORTED`。很容易被误判成「启动慢」或「新 exe 卡死」。

**程序不自动重跑，但失败时会把这行解法打出来**（2026-12-14）：导航失败时控制台 / 报告出现 `[sandbox] 导航失败…带上这个变量重跑：` 和一条可直接复制的完整命令。**关掉渲染进程沙箱是对安全边界的让步，不该由程序自己决定**，所以只提示、不自动降级；产品正常启动也不降级。

自己从外部脚本跑就带：

```bash
WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS="--no-sandbox" Panz.exe --data-dir "$T" --eval "..."
```

判据：不带 → `--self-test` 出 `FAIL: navigation failed` **加上面这条提示**；带上 → `document.title = PANZ_SELFTEST_OK`。它只用于界面验证，**不进发布脚本、不改默认启动**。

| 场景 | 用什么 | 耗时 |
| --- | --- | --- |
| 改 CSS / 表格列宽对齐 | `node tools/layout_probe.js`（headless Edge，不开窗、不碰库） | ~3 s |
| 改 CSS / 小交互 / 量一个数字 | `Panz.exe --data-dir <临时目录> --eval "<js>"` | ~3 s |
| 单个功能点的回归 | 同一段 `--eval`，或临时写个脚本 | ~5 s |
| **改推导规则（`Rules/Derive`）** | `dotnet run --project tools/Panz.DeriveCases` | 3 s ~ 1 min |
| **准备交付** | `Panz.exe --smoke <目录>` 整套 | ~55 s |
| **对账门禁** | `Panz.exe --smoke` 里的 `reconDom`（三视图 DOM 求和 + 四卡之和），红了改退出码 | 含在上面 |

推导回归跑的是真实机器：库里的真实目录树与类别表、真实证据索引、真实 exe 版本资源扫描；**用户规则和出厂指纹条目默认都不参与**（见下）。夹具 `tools/Panz.DeriveCases/cases.local.json` 是本机绝对路径，**不进版本库**；换台机器抄 `cases.example.json`，只填 `path`，用 `--emit` 导出一份当前结果，再人工改掉明显不对的行 —— 那些行才是待修的规则。

**默认就是隔离跑**：库复制到 `%TEMP%\panz-derive-test` 并**清空 `appmap_rules`**，证据在那里现采，日志也落那里，一行不碰生产目录。想直接读生产库加 `--no-temp` —— 那种跑法会往生产 `logs` 写 `derive-accept`。

**指纹条目默认禁用**（`--fingerprint` 开对照）：那批出厂知识留着会让「推导判出来」和「指纹直接给答案」混在一起。禁的只是条目匹配，`traits`（安装区 / 缓存名单）照常生效 —— 那是算法参数。

第一次跑会慢，热了之后整轮不到 1 秒。耗时差异是磁盘缓存，不是推导不确定：同一份夹具跑两次，结果必须逐字一致。

`--eval` 会正常开窗、加载页面、注入数据，等 1.6 s（首屏数据在页面第一帧后才推），跑完打印 `[eval] <返回值>` 退出。想点按钮就 `.click()`，看样式用 `getComputedStyle`，看数据用 `JSON.stringify`。

纯布局问题（列宽、对齐）不必开窗，用 `tools/layout_probe.js`：CSS 和表结构从 `web/dashboard.html` 现抽，交给本机 Edge 的 headless 模式量，列右边界差 0 才算过。

不要为了一个小改动跑 `--smoke`。里面有全盘扫描、规则增删、主题重载——那是交付前最后一道。跑完 `report.txt` 末尾有分段耗时表，总时长变长时先看落到哪一段。

新判据要不要并进冒烟，三条标准：用户真实使用中会踩到；**不用固定 `Task.Delay` 等结果**（用 `WaitAsync` 轮询，快机器几十毫秒就走，等待超时会往报告写 `[wait]`）；数据不够时调 `Skip(名字, 原因)`，别让它冒充通过。

## 2. 测试一律用临时数据目录

光把库指到临时位置不够——日志、证据缓存、概述、设置、WebView2 用户数据全跟库放在一起，只换库等于一半写进正式数据。

**路径写绝对路径，且必须单独成一个参数。** `--data-dir` 收到相对路径、或者值里带着 `--data-dir` 自己，会直接报错退出（退出码 2），不会建目录：

```bash
# cmd
Panz.exe --data-dir %TEMP%\panz-test --eval "<js>"
set PANZ_DATA_DIR=%TEMP%\panz-test
# Git Bash —— %TEMP% 在这里不展开，写成 /c/... 还会被解析成 C:\c\...
./Panz.exe --data-dir "$TEMP/panz-test" --eval "<js>"
export PANZ_DATA_DIR="$TEMP/panz-test"
```

为什么会定这么死：相对路径按**当前目录**解析，从仓库根跑就等于把库和日志写进源码目录。2026-11-21 在 `client\` 下真建出过 `--data-dir\verify-prompt`——值被拼成了 `--data-dir/verify-prompt`，一个空库在那儿躺了六天没人发现（`.gitignore` 还替它挡着）。同类事故 2026-11-15 也有一次，冒烟把 `--data-dir` 当成了截图目录，往仓库根写了 26 张图。

优先级：`--data-dir` > `PANZ_DATA_DIR` > `%LOCALAPPDATA%\Winshir\Panz`。
覆盖 `panz.db` / `logs` / `evidence` / `summaries` / `native` / `cache` / `rules` / `WebView2` / `settings.json` / `client.json`。路径唯一出口是 `Panz.Core.AppPaths`，代码里不许再拼 `Path.Combine(LocalApplicationData, "Panz", ...)`。

这不是洁癖：2026-11-01 用 `--db` 指向库副本跑 `store prune`，它按副本的快照列表清孤儿概述，而概述目录是写死的全局路径——正式库里当天生成的概述被当成孤儿删了。

`--smoke` 自带这一条：不传 `--data-dir` 时它写 `%TEMP%\panz-smoke\panz.db`，跨轮复用（第二轮能验「已有数据」的路径），每轮裁到 30 份；传了 `--data-dir` 就用 `<data-dir>\panz.db`（一轮一库，不碰固定的 `%TEMP%\panz-smoke`）。`~/.panz/model.json` 是例外，放家目录，因此永不进版本库。

### 2.1 临时产物一律进 `%TEMP%`

截图、探针库、夹具目录、对比用的 html —— 全部写到 `%TEMP%\panz-xxx`。取目录用 `mktemp -d`，它在这个 shell 里直接给 Windows 路径：

```bash
T="$(mktemp -d "$TEMP/panz-XXXXXX")"    # 得到 C:\Users\...\Temp\panz-xxxxxx
./Panz.exe --smoke "$T" --data-dir "$T"
```

**不许写 `/tmp`。** 同一个字符串在两套解释里指向两个地方：

| 谁 | `/tmp/x` 指向 |
| --- | --- |
| Git Bash 自己（`cp`、`mv`、`>` 重定向） | `%TEMP%\x` —— 就是真临时目录，`/tmp` 和 `%TEMP%` 是同一个 inode |
| cmd / PowerShell / .NET / node（含**作为参数传给 exe**） | **当前盘根下的 `tmp`** —— `D:\tmp\x`、`C:\tmp\x` |

所以「在 bash 里写 `/tmp` 一直没事」这条经验，一旦被带进参数就变成事故：`--out /tmp/x.js`、`node shot.js --out /tmp/y.png` 全都在盘根建 `tmp\`。

**也不在盘根造夹具目录。** `D:/tmp-panz-case`、`D:/tmp-ac` 这类「tmp + 后缀」是同一类错误：`tmp-ac` 那个探针库 428 MB，`tmp` 里 75 个调试截图，横跨 11-21 → 11-26 的多次会话，清了两回。造三例对照、复制库做探针，一律 `%TEMP%\panz-xxx`。

判据：**同一条命令换个 shell 重跑，产物还落在同一个地方吗？** 不落就是错的。

## 3. 反斜杠别写字面量

heredoc 会把 `\\` 折成 `/`。C# 里写 Windows 路径：

```csharp
var p = "C:" + (char)92 + "PanzSmoke" + (char)92 + "PendProbe";
```

踩过两次，都是判据永远 false。代码注释里偶尔见到 `Dw.*.ps1`，那是更早一版实现的来源说明，文件不在本仓库，不构成依赖。

## 4. 交付 = publish 目录里的 exe

改完桌面端必须跑 `tools\publish_all.bat`。顺序是 CLI → Helper → App → 安装包：`Panz.App` 的项目文件会把 `Panz.Helper.exe` 与 `panzcli.exe` 拷进自己的发布目录，单独发 App 不报错，只是包**静默降级成普通权限扫描**或缺 `panzcli.exe`。命令行工具 `panzcli` 的开发纪律、单测入口与必须覆盖的分支见 [`docs/CLI.md`](docs/CLI.md)。

判据：`src\Panz.App\bin\Release\net10.0\win-x64\publish\Panz.exe` 的时间戳和 md5 变了。`bin\...\Panz.dll` 也是新代码，但那是 apphost 形态、几百个文件，用户不会去点。**build 通过不等于交付完成**——2026-11-02 只 build 没 publish，用户跑的还是旧的。

`publish\` 里只放交付物：`Panz.exe`、`Panz.Helper.exe`、`panzcli.exe`、`e_sqlite3.dll`（三个 exe 共用的一份，都不内嵌，`SqliteNative` 优先从 exe 同目录加载）、`app.ico`。`*.pdb` 由脚本移到同级的 `symbols\`——`Panz.pdb` 一个就有 50 MB，跟着安装包发出去纯属白胖，还带完整方法名和行号。崩了要看堆栈就把 `symbols\` 喂给调试器。

`publish_all.bat` 是四步：`[1/4]` CLI → `[2/4]` Helper → `[3/4]` App → `[4/4]` 安装包。任一步失败、或发布目录缺 `panzcli.exe` / `Panz.Helper.exe` / `e_sqlite3.dll` 都会非 0 退出，不会静默跳过；第四步找不到 Inno Setup 会打印提示并 `exit /b 3`（skip 掉的包等于没交付）。

**签名是环境变量开关**：设了 `PANZ_SIGN_SHA1`（证书 SHA1 指纹）才签，`signtool` 必须在 PATH 上、SimplySign Desktop 会话必须活着（本地默认不设，产物不签，不会和正式包混）。顺序卡死在脚本里：`[3/4]` 之后、`[4/4]` 之前签 `Panz.exe` / `Panz.Helper.exe` / `panzcli.exe`，打完安装包后再签 `dist\Panz-<版本>-x64-setup.exe`。每个 PE 的 Authenticode 签名各管各的，安装包的签名传不给里面的 exe，所以必须先把 exe 签好再让 ISCC 打包；`e_sqlite3.dll`、`app.ico` 不签。签名失败 exit 5/6，验签失败 exit 7，都会终止发布。

```
dist\Panz-<版本>-x64-setup.exe    ← dist/ 已 gitignore
```

版本号默认取 `installer\Panz.iss` 里的 `#define AppVersion`，要覆盖就 `set PANZ_VERSION=0.2.0` 再跑。同一个 `VERARG` 同时传给 CLI 与 App 的 `-p:Version=`（`panzcli.exe` 没有独立版本号，跟随客户端版本）—— **两处必须一致**：exe 里的版本（「关于」显示的就是它）来自程序集元数据，安装包来自 `.iss`，只改一个就会出现「装的是 0.2.0、程序说自己 0.1.0」，检查更新会一直提示有新版本。为什么装到 `%LOCALAPPDATA%\Programs` 而不是 `Program Files`、为什么几个 exe 必须一起装 —— 见 `installer/README.md`。

在 agent 环境里直接 `cmd //c "tools\publish_all.bat"`，别自己拼 `envfix` 的变量：漏 `MSVC` / `WINSDK` 会让 MSBuild 退回查注册表，撞上 `reg.exe` 拦截后中断。

## 5. 一个任务一个提交

改完就 `git commit`。开发时常有多个会话并行改，未提交的改动最容易被 `reset --hard` / `checkout` 连带清掉——2026-11-01 回滚卡顿改动时，整个下午的工作是靠「每批都提交过」才重放回来的。

- 一个任务一个提交，别把「修 bug + 加功能 + 改文案」混成一条
- **push 之前必须跑一遍 `--smoke`，看到 `RESULT: SMOKE_OK` 才算过**（2026-12-14 用户定）。里面有对账门禁 `reconDom`，红了会写 `RESULT: FAIL` 并让退出码变 1，**不许把 SKIP 当 PASS** —— SKIP 要在报告里写清为什么（数据不全 / 行数超渲染上限）。理由：冒烟是唯一覆盖页面渲染的回归，本地不跑就等于没验
- **提交前先编译**：`dotnet build src\Panz.App\Panz.App.csproj -c Release`；环境变量残缺的 shell 里改成 `cmd //c "tools\envfix.bat" build src\Panz.App\Panz.App.csproj -c Release`。不提交编译不过的版本
- **要消 CA1416 警告，别动 TFM**：四个程序集各自在 `Properties\PlatformSupport.cs` 里用 `[assembly: SupportedOSPlatform("windows10.0.17763.0")]` 声明平台（理由是 TFM 保持 `net10.0`，见 ADR-001「版本锚定」）。把 TFM 改成 `net10.0-windows` 会把 WinRT 投影拉进来；`NoWarn` 则连真信号一起关掉
- 标题写做了什么，正文写为什么，分点，一条一句
- 不改已提交的历史（`--amend` / `rebase`）。公开仓库改写历史会让别人的 fork 对不上
- 只提交源码和文档

判据：`git status --short` 为空，`git log -1` 是刚做的那件事。

## 6. 提交前扫一遍：注释、文档、记忆

**改代码会让别处的陈述变成假话。** 注释里写着「顺序是 A→B→C」，代码改成 A→C→B 而注释不动，下一个读代码的人（或 AI）就会照着假话改，改错了再返工。

这条不是洁癖，是踩出来的：`Deriver.cs` 的类注释漏写了最前面的 `RuleDataDir`，`SPEC-derive-layering.md` 里曾写着「顺序由六个 `if` 块表达」——实现早就拆成 9 层了。照着这两处任何一处改，都会漏掉一层。

提交前把这次 diff 涉及的东西过一遍：

| 扫哪里 | 什么最容易失实 |
| --- | --- |
| 代码注释（`///` 摘要、行内「为什么」） | 常量值、调用顺序、被点名的符号、参数语义 |
| `docs/` 的规格与 ADR | 数据流、等式、字段含义、状态机 |
| `README.md` / `AGENTS.md` | 命令示例、默认值、目录结构、进度描述 |
| 本地记忆（不进库，但跨会话生效） | 口径等式、符号名、工具名、`已完成 / 未接` 这类状态 |

具体的失实类型，改完对号入座：

- **常量 / 阈值 / 版本号**变了 → 注释里写死的那个数字
- **函数改名、挪位、拆分、删除** → 注释和文档里点名的符号、路径
- **执行顺序**变了 → 注释里的顺序描述（这类最容易漏，因为它不影响编译）
- **默认值 / 参数名**变了 → README 的示例、`--help` 输出
- **口径定义**变了 → 记忆里的等式、`docs/README.md` 的约定

做法很简单，`git add` 之后先看清这次动了哪些文件，再全仓搜一遍被改掉的名字：

```bash
git diff --cached --stat
grep -rn "<改掉的旧符号或旧数值>" --include=*.cs --include=*.md .
```

**判据：这次提交里不能出现「代码改了、说它的那段话没改」。** 文档更新和代码改动进同一个提交，不要留到「下次一起整理」——下次不会有人记得。

## 7. 开源仓库的额外约束

仓库以 **Apache-2.0** 发布。下面几条公开之后才成立，也最容易被忽略。

**代码来源**：自己写的不加版权头（Apache-2.0 不要求）。整段抄自别处（论坛、其他项目、生成的成品模块）必须在文件头写明来源和许可证。不收 GPL / AGPL / SSPL 的代码，混进来整个仓库的许可证就说不清了。

**依赖**：加包前确认许可证，MIT / Apache-2.0 / BSD / MS-PL 可以。判据是 `dotnet list package --include-transitive` 里没有 GPL 系。依赖增减写进提交正文——审查者只会逐行看这里。

**不能进仓库**：

| 路径 | 原因 |
| --- | --- |
| `/benchmark/` | 对账产物与截图，含真实目录结构 |
| `data/` `logs/` `*.db` `*.ndjson` | 运行时数据 |
| `bin/` `obj/` `dist/` `publish/` | 构建产物 |
| 本地记忆 / 交接笔记 | 含本机绝对路径和开发进度 |
| `~/.panz/model.json` 及任何 key | 密钥 |

新增目录前先想一遍：这份东西公开后，陌生人能读出什么。

文档里也别写工作区布局：这个工作区里有几个仓库、记忆目录挂在哪一层、谁和谁并列 —— 那是这台机器的摆法，别人的克隆里不存在，写了只会让人照着找一个没有的目录。判据一句话：**这句描述对别人的克隆还成立吗。** 不成立就只留在本地，不进 `docs/`、`README.md`、`AGENTS.md`。

**提交前脱敏**：文档里写路径用 `C:\Users\me\...` 或 `<user>`。本机路径在本地无害，进了公开历史就删不掉，force push 也追不回 fork 和归档站。

```bash
git diff --cached | grep -nE "C:\\\\Users\\\\[^<]|@qq\.com|sk-[A-Za-z0-9]{16,}"
```

**外部贡献**：外部 PR 必须维护者看过再合，不把别人的提交显示成自己的。大功能先开 issue 说清解决什么，再动代码。

**发布与签名**：每个版本打 tag，tag 指向通过编译的提交。构建必须能在 CI 复现——这不只是习惯，代码签名的前提就是「产物由可信构建系统从这份源码构建出来」，本地编的包拿不到签名。签名流程已落地（2026-12-26）：只在 CI 的 tag 构建里签，本地默认 `PANZ_SIGN_SHA1` 不设、不签。

## 8. 编码与行尾

**默认 UTF-8 无 BOM + LF。** 只有两类文件例外：

| 类型 | BOM | 行尾 | 为什么 |
| --- | --- | --- | --- |
| `.ps1` | **要有** | CRLF | Windows PowerShell 5.1 读无 BOM 的 UTF-8 会按 ANSI 解析，中文全变乱码。这一条不能为了"统一"去掉 |
| `.isl` | **要有** | LF | Inno Setup 的语言文件，编译器同样靠 BOM 判 UTF-8，没有就是整个安装界面乱码 |
| `.bat` `.cmd` | 不要 | CRLF | 多行 `if` / `for` 在纯 LF 下偶尔抽风；外加**只能写 ASCII**（`envfix.bat` 头注释里写着 `KEEP ASCII ONLY`，中文注释在 GBK/UTF-8 代码页下会炸） |
| 其余全部 | 不要 | LF | `.cs` `.csproj` `.sln` `.md` `.js` `.html` `.json` `.sql` `.py` `.txt` `.iss` |

`.gitattributes` 只管行尾（`* text=auto eol=lf`，`*.bat` / `*.cmd` / `*.ps1` 单独设 `eol=crlf`），**管不了 BOM** —— BOM 是文件内容的一部分。所以 BOM 只能靠这条约定加自查。

提交前跑一遍，应该零输出：

```bash
git add -A --dry-run | sed "s/^add '//;s/'$//" | while read -r f; do
  case "$f" in *.ps1) continue;; esac
  [ "$(head -c3 "$f" 2>/dev/null | od -An -tx1 | tr -d ' \n')" = "efbbbf" ] && echo "多余 BOM: $f"
done
```

改 `.bat` 时会踩的坑：**编辑器（含 AI 写文件）常常把 CRLF 折成 LF**。改完必须复核：

```bash
python -c "import sys,glob;[print(p,'CRLF=',open(p,'rb').read().count(b'\r\n'),'裸LF=',open(p,'rb').read().count(b'\n')-open(p,'rb').read().count(b'\r\n')) for p in glob.glob('tools/*.bat')]"
```

裸 LF 必须为 0。

### 自动检查（pre-commit）

上面这些规则由 `tools/hooks/pre-commit` 兜底。**每份克隆装一次**：

```bash
git config core.hooksPath tools/hooks
```

`core.hooksPath` 存在 `.git/config` 里，不随仓库分发 —— 别人克隆下来不设这条，钩子就不生效。

它检查什么：

| 级别 | 项 |
| --- | --- |
| **拒绝** | 非 `.ps1` 带 BOM、`.ps1` 缺 BOM 且有非 ASCII、`.bat` 有裸 LF、`.bat` 有非 ASCII、疑似密钥（qq 邮箱 / `sk-` / `ghp_` / AKIA）、`*.dll/.exe/.pdb/.lib/.zip/.nupkg` |
| **提示** | 单文件 > 1 MB、疑似本机用户路径、改了 `web/` 提醒重编、改了 `src/` 没改文档 |

设计原则：**只有零误报的规则才允许拒绝提交**。瞎报的钩子活不过一周，然后大家一律 `--no-verify`，等于没有。所以"疑似本机路径"只提示不拦。

确属误报时用 `git commit --no-verify`，但那种情况一般说明钩子该改。

## 9. 判 wide 的纪律：它不是「保守的兜底」

wide（容器）判错**不写错数字**，但代价落在人身上：一旦某层判 wide，它下面每个有归属价值的子目录都会浮到待复核；而自动归档只覆盖靠卸载项 / AppX 强证据的一小部分（`exe` 那档全是 85 分，过不了 app 的 88 门槛），剩下的大头要人一条条点。**判错一条 wide，可能带回几十条待复核。**

所以：

- 判 wide 的正当前提只有两条：① 结构公理（`AppData` 系列等，子目录确实各归各的主）；② 子目录之间确实互不相干。
- 子目录能并进一个共同主题（开发仓库 / 下载 / 媒体库 / 游戏库 / 备份归档）→ 整棵判**主体**，不要判 wide。
- 看不出共同主题、又判不出主体 → 判 **nonapp**，不要退而求其次判 wide。
- `ContainerCheck` 里那几道反向守卫（数据目录名 / 日期目录 / 层数范围）是**必须**的，不是可选保险。
- `AutoClassify` 的三档门槛 2026-11-26 已统一到 **90**（旧值 wide 80 / app 88 / nonapp 90）。门槛只留一条「够不够硬」的线，**档位差异由判据分数承担**：判错之后浮出来的东西能不能被自动归档覆盖，覆盖得住才给高分。
- 看到容器候选自动落盘时，先问一句「它的子目录是不是都能被自动归档覆盖」—— 有一条认不出，就不该在 90 以上。

**分数不按出口名给，按「子目录能不能自己落盘」给**（2026-11-26 用户定，`ContainerCheck.WideScore`）：

| 子目录情况 | 分 |
|---|---:|
| 全部达到门槛（90） | 92 |
| ≥3 个子目录，只缺 1 个且它不是容器 | 90 |
| 其余（不达标的全不是容器） | 85 |
| 不达标里**有容器** | 76 |

同一个壳，子目录靠卸载项认出来 → 92，靠 exe 认出来 → 85。出口只是这个结果的近似指标。

完整口径：`docs/SPEC-firstscan-autoclassify.md` §FR-1；与 AI 取证提示词同源（`Llm/ReviewPrompt.cs`：「wide 是最后手段，不要轻易用……这是所有结论里最贵的一种」）。
