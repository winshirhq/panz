# installer — 安装包

`Panz.iss` 是 [Inno Setup](https://jrsoftware.org/isinfo.php) 脚本，产物落在仓库根的 `dist/`（`.gitignore` 已排除）。

## 编译

`tools\publish_all.bat` 已经串好四步：CLI → Helper → App → 安装包，平时不用单独碰这个脚本。

```bash
cmd //c "tools\publish_all.bat"
```

产物在 `dist/`。找不到 Inno Setup 时脚本会提示并 `exit /b 3`——不会静默跳过，跳过的包等于没交付。

产物已经就绪、只想重打安装包时：

```bash
"%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" installer\Panz.iss
```

`ISCC.exe` 的位置看怎么装的：`winget install JRSoftware.InnoSetup` 装到 `%LOCALAPPDATA%\Programs\Inno Setup 6\`（用户级，不弹 UAC）；官方安装包默认装到 `C:\Program Files (x86)\Inno Setup 6\`。找不到就 `where iscc`。

版本号从命令行传，不用手改脚本：

```bash
set PANZ_VERSION=0.2.0
cmd //c "tools\publish_all.bat"
```

不设 `PANZ_VERSION` 就是本地手工构建：产物叫 `Panz-latest-x64-setup.exe`，程序集版本 `0.0.0-latest`，安装包内部版本 `0.0.0`。这样本地包的文件名不可能和已发布版本撞上。

`.iss` 里 `AppVersion` 和 `AppLabel` 是两个变量：前者进版本资源、保持数字，后者只喂文件名和显示串，可以是 `latest`。程序集版本走另一条限制 —— `-p:Version` 要过 NuGet 的 semver 校验，裸 `latest` 会让 restore 直接失败，所以给 `0.0.0-latest`。

**在 Git Bash 里跑 setup.exe 要过一层 cmd。** 直接调会把 `/VERYSILENT` 当成 Unix 路径转成 `C:/.../PortableGit/VERYSILENT`，安装器解析不了参数直接中止——而且静默参数失效后会**弹出图形安装界面**：

```bash
cmd //c "dist\Panz-latest-x64-setup.exe /VERYSILENT /DIR=%TEMP%\panz-test"
```

## 几个刻意的决定

**装到 `%LOCALAPPDATA%\Programs\Winshir\Panz`，不是 `Program Files`。**
`PrivilegesRequired=lowest`，装的时候不弹 UAC。扫描要提权是另一件事，由 `Panz.Helper.exe` 自己触发——用户能理解「扫全盘要权限」，装个软件还要管理员就没必要了。代价是多用户机器上每人一份。目录名多一层 `Winshir`，与数据根 `%LOCALAPPDATA%\Winshir\Panz` 的「发布者\产品」两层结构保持一致。

**`AppPublisher=Winshir`，不写个人账号名。**
「应用和功能」的发布者列回答的是「谁对这个软件负责」，企业做软件白名单核对的就是这一格，个人昵称会被当成第三方重打包版。同时要与安装目录、域名 `winshir.com`、以及未来的代码签名主体保持同一口径，四处对不上就会互相打脸。改这个字段不影响升级识别——Inno 判「同一个软件的新版本」看的是 `AppId`。

**`Panz.exe`、`Panz.Helper.exe`、`panzcli.exe` 和 `e_sqlite3.dll` 必须一起装。**
少了 Helper 不报错，只会静默降级成普通权限扫描：23 个拒访目录和卷影副本相关内容全丢，用户看不出来。这是做安装包而不是发 ZIP 的主要理由。少了 `panzcli.exe`（被删 / 被安全软件隔离）时「高级」页的激活、取消激活、规则库升级都用不了，宿主会提示重新安装客户端，不联网补装。少了 `e_sqlite3.dll` 三个 exe 都开不了库——这份 dll 是三者共用的一份，不再内嵌进 exe，`SqliteNative` 从 exe 同目录加载它（找不到才回退旧版数据根 `native\` 里的残留）。

**`app.ico` 单独带一份。**
AOT 下 `LoadIcon` 读不到 exe 内嵌资源，窗口和任务栏图标靠这个文件，不是装饰。

**开始菜单给两个入口**：主程序 + 卸载。文件夹里只放一个快捷方式的话，用户要点两下才启动，没意义；补上卸载入口，也省得他跑去「应用和功能」里翻。

卸载快捷方式指向 `{uninstallexe}`，**不能写 `{app}\unins000.exe`** —— 那个文件在安装阶段还不存在，`[Icons]` 解析路径时会失败。

**`AppMutex=Local\Panz.SingleInstance`**
和 `Program.cs` 的 `ClaimSingleInstance()` 用同一个互斥量名。升级时程序开着，Inno 据此认出「它在运行」并请用户关掉，否则覆盖 `Panz.exe` 会失败。

**卸载时把「数据怎么处置」放进确认窗体，不另外弹框。**
Inno 的卸载器**不是向导**（`wpUninstallWelcome` 这类页面 ID 根本不存在，写上去编译就报未知标识符，已实测），没有页面能插控件。所以 `InitializeUninstall` 自己建了一个窗体替掉默认确认框：单选「保留数据（推荐）」/「删除数据」，各带一行说明，按钮「卸载」/「取消」，**默认焦点在「取消」上**——直接回车不该把卸载推进下去。

静默卸载（`/VERYSILENT`）不建窗体，一律按「保留数据」处理。无人值守时不能替用户做破坏性决定。

**「保留数据」不代表一点都不删。**
选择保留时，卸载器只清掉五个能由客户端重建的目录：`cache/`（派生视图缓存）、`evidence/`（卸载项 / AppX / 快捷方式，本身就有 7 天 TTL）、`logs/`、`native/`（旧版解压的 SQLite 原生库；现行版本 `SqliteNative` 从 exe 同目录加载 `e_sqlite3.dll`，不再生成 `native/`，卸载仍清理旧残留）、`WebView2/`。`panz.db`、`summaries/`、`rules/`、`settings.json` 一个不动——重装后历史、规则、界面偏好都还在。清掉的目录里，`native/` 是旧版残留不会再生成，其余四个下次启动自动重建，代价只有首屏重算一次。删不掉的（WebView2 子进程还没退）只写进卸载日志，不弹错误框：它们本来就会重建。

删不掉一般是 WebView2 的子进程还占着 `Panz\WebView2`，此时会弹一条提示让用户手动删。

**删数据时连同空的发布者层一起清。** 数据根是「发布者\产品」两层，只删 `Panz` 会在 `%LOCALAPPDATA%` 里留一个空的 `Winshir`。`RemoveDir(ExtractFileDir(DataDir))` 只在目录为空时成功，将来 Winshir 出了第二个产品，这里自动什么都不做。

## ChineseSimplified.isl

Inno Setup 6.5 之前的官方安装包**不带简体中文**（自带的那批语言里没有 zh）。这里放的是官方仓库的语言文件：

```
https://raw.githubusercontent.com/jrsoftware/issrc/main/Files/Languages/ChineseSimplified.isl
```

文件头写着 `Inno Setup version 6.5.0+ Chinese Simplified messages`，随 Inno Setup 本体按同一许可分发（Inno Setup 是自由软件，修改版 MPL）。

**改动只有一处：补了 UTF-8 BOM。** 上游文件没有 BOM，而 Inno 编译器靠 BOM 判 UTF-8，不补的话安装界面中文全是乱码。除此之外一个字没动——要更新就重新下载再补 BOM，别手工编辑，不然和上游对不上。
