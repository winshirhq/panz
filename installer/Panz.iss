; Panz 安装包 —— Inno Setup 6.3+
;
; 编译：
;   cmd //c "tools\envfix.bat" publish "src/Panz.App/Panz.App.csproj" -c Release -r win-x64
;   "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\Panz.iss
;
; 版本号可覆盖，发布脚本就不用手改这个文件：
;   ISCC.exe /DAppVersion=1.2.3 installer\Panz.iss

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

#define AppName "Panz"
#define AppExe "Panz.exe"
#define PublishDir "..\src\Panz.App\bin\Release\net10.0\win-x64\publish"

[Setup]
; AppId 一旦发布就不能再变：Windows 靠它判断「同一个软件的新版本」还是「另一个软件」。
AppId={{DF32155F-A264-4A28-8705-2EB278BC6B30}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
; 显示在「应用和功能」里，域名或公司名都行
AppPublisher=leevec
DefaultDirName={localappdata}\Programs\Panz
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=yes

; 用户级安装：装的时候不弹 UAC。
; 扫描要提权是另一回事 —— 那由 Panz.Helper 自己触发，用户能理解「扫全盘要权限」；
; 装个软件还要管理员就没必要了。代价是多用户机器上每人一份，占几十 MB。
PrivilegesRequired=lowest

ArchitecturesAllowed=x64compatible

OutputDir=..\dist
OutputBaseFilename=Panz-{#AppVersion}-x64-setup
SetupIconFile=..\src\Panz.App\app.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

; 程序开着的时候覆盖 Panz.exe 会失败。这个互斥量和 ClaimSingleInstance() 同名，
; Inno 能据此认出「它正在跑」，然后请用户关掉。
AppMutex=Local\Panz.SingleInstance
CloseApplications=yes
RestartApplications=no

[Languages]
; 简体中文那份来自 Inno Setup 官方仓库，见同目录 README.md
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zh"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#PublishDir}\Panz.exe"; DestDir: "{app}"; Flags: ignoreversion
; Helper 必须和主程序同目录。少了它不报错，只是静默降级成普通权限扫描 ——
; 23 个拒访目录和卷影副本相关内容全丢。所以这两个文件要一起装，不能拆。
Source: "{#PublishDir}\Panz.Helper.exe"; DestDir: "{app}"; Flags: ignoreversion
; AOT 下 LoadIcon 读不到 exe 资源，窗口和任务栏图标靠这个文件
Source: "..\src\Panz.App\app.ico"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[CustomMessages]
en.DeleteDataPrompt=It holds your scan history, snapshots, rules and settings.%n%n%1%n%nThis cannot be undone.
en.DeleteDataFailed=Could not remove the folder - some files are probably still in use.%n%nDelete it manually:%n%n%1
zh.DeleteDataPrompt=里面是扫描历史、快照、规则和设置。%n%n%1%n%n删了就找不回来。
zh.DeleteDataFailed=删不掉，可能有文件还被占用。%n%n请手动删除：%n%n%1

[Code]

// 卸载后问一句要不要连数据一起删。
//
// 数据和程序不在同一个目录（%LOCALAPPDATA%\Panz vs %LOCALAPPDATA%\Programs\Panz），
// 卸载器默认只删后者 —— 这是对的，扫描历史不该因为重装就没了。
// 但用户想彻底清干净时也得有个入口，不然只能自己翻 AppData。
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;

  DataDir := ExpandConstant('{localappdata}\Panz');
  if not DirExists(DataDir) then
    Exit;

  // 静默卸载不弹框。无人值守的时候不能替用户做破坏性决定 ——
  // 留着数据最多多占点盘，删错了找不回来。
  if UninstallSilent then
    Exit;

  // 默认按钮是「否」：手滑回车不该把几年的扫描历史清掉。
  if MsgBox(FmtMessage(CustomMessage('DeleteDataPrompt'), [DataDir]),
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
  begin
    // 删不掉通常是 WebView2 的子进程还占着 user data 目录
    if not DelTree(DataDir, True, True, True) then
      MsgBox(FmtMessage(CustomMessage('DeleteDataFailed'), [DataDir]), mbError, MB_OK);
  end;
end;
