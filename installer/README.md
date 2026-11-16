# installer — 安装包

`Panz.iss` 是 [Inno Setup](https://jrsoftware.org/isinfo.php) 脚本，产物落在仓库根的 `dist/`（`.gitignore` 已排除）。

## 编译

先出发布产物，再打安装包：

```bash
cmd //c "tools\envfix.bat" publish "src/Panz.App/Panz.App.csproj" -c Release -r win-x64
"%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" installer\Panz.iss
```

`ISCC.exe` 的位置看怎么装的：`winget install JRSoftware.InnoSetup` 装到 `%LOCALAPPDATA%\Programs\Inno Setup 6\`（用户级，不弹 UAC）；官方安装包默认装到 `C:\Program Files (x86)\Inno Setup 6\`。找不到就 `where iscc`。

版本号从命令行传，不用手改脚本：

```bash
"%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" /DAppVersion=0.2.0 installer\Panz.iss
```

不传就是脚本里 `#define AppVersion` 的默认值。

**在 Git Bash 里跑 setup.exe 要过一层 cmd。** 直接调会把 `/VERYSILENT` 当成 Unix 路径转成 `C:/.../PortableGit/VERYSILENT`，安装器解析不了参数直接中止：

```bash
cmd //c "dist\Panz-0.1.0-x64-setup.exe /VERYSILENT /DIR=%TEMP%\panz-test"
```

## 几个刻意的决定

**装到 `%LOCALAPPDATA%\Programs\Panz`，不是 `Program Files`。**
`PrivilegesRequired=lowest`，装的时候不弹 UAC。扫描要提权是另一件事，由 `Panz.Helper.exe` 自己触发——用户能理解「扫全盘要权限」，装个软件还要管理员就没必要了。代价是多用户机器上每人一份。

**`Panz.exe` 和 `Panz.Helper.exe` 必须一起装。**
少了 Helper 不报错，只会静默降级成普通权限扫描：23 个拒访目录和卷影副本相关内容全丢，用户看不出来。这是做安装包而不是发 ZIP 的主要理由。

**`app.ico` 单独带一份。**
AOT 下 `LoadIcon` 读不到 exe 内嵌资源，窗口和任务栏图标靠这个文件，不是装饰。

**`AppMutex=Local\Panz.SingleInstance`**
和 `Program.cs` 的 `ClaimSingleInstance()` 用同一个互斥量名。升级时程序开着，Inno 据此认出「它在运行」并请用户关掉，否则覆盖 `Panz.exe` 会失败。

**卸载不碰用户数据。**
扫描库、设置、日志都在 `%LOCALAPPDATA%\Panz`，不在安装目录下，卸载器不会删。要彻底清干净得手动删那个目录。

## ChineseSimplified.isl

Inno Setup 6.5 之前的官方安装包**不带简体中文**（自带的那批语言里没有 zh）。这里放的是官方仓库的语言文件：

```
https://raw.githubusercontent.com/jrsoftware/issrc/main/Files/Languages/ChineseSimplified.isl
```

文件头写着 `Inno Setup version 6.5.0+ Chinese Simplified messages`，随 Inno Setup 本体按同一许可分发（Inno Setup 是自由软件，修改版 MPL）。

**改动只有一处：补了 UTF-8 BOM。** 上游文件没有 BOM，而 Inno 编译器靠 BOM 判 UTF-8，不补的话安装界面中文全是乱码。除此之外一个字没动——要更新就重新下载再补 BOM，别手工编辑，不然和上游对不上。
