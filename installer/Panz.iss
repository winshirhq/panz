; Panz 安装包 —— Inno Setup 6.3+
;
; 编译：
;   cmd //c "tools\envfix.bat" publish "src/Panz.App/Panz.App.csproj" -c Release -r win-x64
;   "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\Panz.iss
;
; 版本号可覆盖，发布脚本就不用手改这个文件：
;   ISCC.exe /DAppVersion=1.2.3 /DAppLabel=1.2.3 installer\Panz.iss
;
; 两个变量分工不同，不要合并：
;   AppVersion  进版本资源（VersionInfoVersion）和卸载项的 DisplayVersion。
;               实测 Inno 6 允许把它写成 latest，编译也不会失败，但产物的
;               ProductVersion 会变成字符串 "latest"、卸载项版本列同样显示
;               latest，Inno 自己再也拿不到可比较的数字 —— 所以保持数字。
;   AppLabel    只影响产物文件名和「Panz x.y.z」这个显示串，任意字符串都行。
; 本地手工构建传 AppVersion=0.0.0 / AppLabel=latest，产物叫
; Panz-latest-x64-setup.exe，不会和已发布的同名包混在一起。

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

#ifndef AppLabel
  #define AppLabel "latest"
#endif

#define AppName "Panz"
#define AppExe "Panz.exe"
#define PublishDir "..\src\Panz.App\bin\Release\net10.0\win-x64\publish"

[Setup]
; AppId 一旦发布就不能再变：Windows 靠它判断「同一个软件的新版本」还是「另一个软件」。
AppId={{DF32155F-A264-4A28-8705-2EB278BC6B30}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppLabel}
; 显示在「应用和功能」的发布者一列。这一列的语义是「谁对这个软件负责」，
; 企业做白名单核对的就是这一格，所以写公司品牌名，不写个人账号名。
; 与安装目录 Winshir、域名 winshir.com、未来的签名主体保持同一口径。
AppPublisher=Winshir
DefaultDirName={localappdata}\Programs\Winshir\Panz
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=yes

; 用户级安装：装的时候不弹 UAC。
; 扫描要提权是另一回事 —— 那由 Panz.Helper 自己触发，用户能理解「扫全盘要权限」；
; 装个软件还要管理员就没必要了。代价是多用户机器上每人一份，占几十 MB。
PrivilegesRequired=lowest

ArchitecturesAllowed=x64compatible

OutputDir=..\dist
OutputBaseFilename=Panz-{#AppLabel}-x64-setup
SetupIconFile=..\src\Panz.App\app.ico
UninstallDisplayIcon={app}\{#AppExe}
; 显示名只放产品名。AppVerName 带版本号，直接拿来当卸载列表的显示名会变成
; 「Panz 0.1.0」，而 Win11 本来就在下一行单独显示版本号，排版和系统自带条目对不齐。
UninstallDisplayName={#AppName}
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
; 随包 CLI panzcli.exe：与主程序同目录（高级页按 exe 同目录找它）；随客户端一起装、一起更新、一起卸载。
Source: "{#PublishDir}\panzcli.exe"; DestDir: "{app}"; Flags: ignoreversion
; e_sqlite3.dll：Panz.exe / Panz.Helper.exe / panzcli.exe 三个 exe 共用这一份旁挂原生库
; （都不内嵌）；SqliteNative 从 exe 同目录加载，缺了三个 exe 都开不了库。
Source: "{#PublishDir}\e_sqlite3.dll"; DestDir: "{app}"; Flags: ignoreversion
; AOT 下 LoadIcon 读不到 exe 资源，窗口和任务栏图标靠这个文件
Source: "..\src\Panz.App\app.ico"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
; {uninstallexe} 是 Inno 的内置常量，指向生成的卸载器 —— 写 {app}\unins000.exe
; 会在安装阶段解析失败，那时卸载器还没生成。
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[CustomMessages]
; 卸载器的 UI 只有「确认框 → 进度窗 → 完成框」，不是向导，没有页面能插控件。
; 所以这里用一个自定义确认窗体替掉 Inno 默认那个 —— 「数据怎么处置」和
; 「确认卸载」合成一次交互，不用卸完再弹一个框问。
en.UninstallDataCaption=Remove Panz
en.UninstallDataIntro=Program files will be removed. What about your scan data?
en.UninstallKeep=Keep the data (recommended)
en.UninstallKeepHint=History, snapshots and rules stay. Cache, logs and temp files are removed.
en.UninstallDelete=Delete the data
en.UninstallDeleteHint=The folder shown above is removed permanently. This cannot be undone.
en.UninstallGo=Uninstall
en.UninstallCancel=Cancel
en.DeleteDataFailed=Could not remove the folder - some files are probably still in use.%n%nDelete it manually:%n%n%1

zh.UninstallDataCaption=卸载 Panz
zh.UninstallDataIntro=程序文件会被移除，扫描数据要怎么处理？
zh.UninstallKeep=保留数据（推荐）
zh.UninstallKeepHint=历史、快照、规则留着；缓存、日志、临时文件清掉。
zh.UninstallDelete=删除数据
zh.UninstallDeleteHint=上面那个目录会被永久删除，不可恢复。
zh.UninstallGo=卸载
zh.UninstallCancel=取消
zh.DeleteDataFailed=删不掉，可能有文件还被占用。%n%n请手动删除：%n%n%1

[Code]

var
  DeleteDataChosen: Boolean;

// AutoSize=False + WordWrap=True 才能让长句自动折行；Height 要手动给够，
// 不然第二行会被裁掉。
procedure LayoutHint(Lbl: TNewStaticText; ALeft, ATop, AWidth, AHeight: Integer);
begin
  Lbl.Left := ALeft;
  Lbl.Top := ATop;
  Lbl.Width := AWidth;
  Lbl.Height := AHeight;
  Lbl.AutoSize := False;
  Lbl.WordWrap := True;
end;

function InitializeUninstall(): Boolean;
var
  Form: TSetupForm;
  LblIntro, LblPath, LblKeepHint, LblDeleteHint: TNewStaticText;
  RbKeep, RbDelete: TNewRadioButton;
  BtnGo, BtnCancel: TNewButton;
  DataDir: String;
begin
  DeleteDataChosen := False;

  // 静默卸载不弹窗，按「保留数据」处理 —— 无人值守时不能替用户做破坏性决定
  if UninstallSilent then
  begin
    Result := True;
    Exit;
  end;

  Result := False;
  DataDir := ExpandConstant('{localappdata}\Winshir\Panz');

  // 440x250：内容到 190，按钮在 212。之前给 340 高，下面空一大片。
  Form := CreateCustomForm(ScaleX(340), ScaleY(250), False, True);
  try
    Form.Caption := ExpandConstant('{cm:UninstallDataCaption}');
    Form.Position := poScreenCenter;
    Form.BorderStyle := bsDialog;

    LblIntro := TNewStaticText.Create(Form);
    LblIntro.Parent := Form;
    LayoutHint(LblIntro, ScaleX(14), ScaleY(14), Form.ClientWidth - ScaleX(28), ScaleY(44));
    LblIntro.Caption := ExpandConstant('{cm:UninstallDataIntro}');

    LblPath := TNewStaticText.Create(Form);
    LblPath.Parent := Form;
    LayoutHint(LblPath, ScaleX(14), LblIntro.Top + LblIntro.Height + ScaleY(6),
               Form.ClientWidth - ScaleX(28), ScaleY(18));
    LblPath.Caption := DataDir;

    RbKeep := TNewRadioButton.Create(Form);
    RbKeep.Parent := Form;
    RbKeep.Left := ScaleX(14);
    RbKeep.Top := LblPath.Top + LblPath.Height + ScaleY(14);
    RbKeep.Width := Form.ClientWidth - ScaleX(28);
    RbKeep.Caption := ExpandConstant('{cm:UninstallKeep}');
    RbKeep.Checked := True;

    LblKeepHint := TNewStaticText.Create(Form);
    LblKeepHint.Parent := Form;
    LayoutHint(LblKeepHint, ScaleX(32), RbKeep.Top + RbKeep.Height + ScaleY(1),
               Form.ClientWidth - ScaleX(46), ScaleY(30));
    LblKeepHint.Caption := ExpandConstant('{cm:UninstallKeepHint}');

    RbDelete := TNewRadioButton.Create(Form);
    RbDelete.Parent := Form;
    RbDelete.Left := ScaleX(14);
    RbDelete.Top := LblKeepHint.Top + LblKeepHint.Height + ScaleY(8);
    RbDelete.Width := Form.ClientWidth - ScaleX(28);
    RbDelete.Caption := ExpandConstant('{cm:UninstallDelete}');

    LblDeleteHint := TNewStaticText.Create(Form);
    LblDeleteHint.Parent := Form;
    LayoutHint(LblDeleteHint, ScaleX(32), RbDelete.Top + RbDelete.Height + ScaleY(1),
               Form.ClientWidth - ScaleX(46), ScaleY(30));
    LblDeleteHint.Caption := ExpandConstant('{cm:UninstallDeleteHint}');

    BtnGo := TNewButton.Create(Form);
    BtnGo.Parent := Form;
    BtnGo.Width := ScaleX(84);
    BtnGo.Height := ScaleY(26);
    BtnGo.Top := Form.ClientHeight - ScaleY(12) - BtnGo.Height;
    BtnGo.Left := Form.ClientWidth - ScaleX(14) - BtnGo.Width * 2 - ScaleX(8);
    BtnGo.Caption := ExpandConstant('{cm:UninstallGo}');
    BtnGo.ModalResult := mrOk;

    BtnCancel := TNewButton.Create(Form);
    BtnCancel.Parent := Form;
    BtnCancel.Width := ScaleX(84);
    BtnCancel.Height := ScaleY(26);
    BtnCancel.Top := BtnGo.Top;
    BtnCancel.Left := Form.ClientWidth - ScaleX(14) - BtnCancel.Width;
    BtnCancel.Caption := ExpandConstant('{cm:UninstallCancel}');
    BtnCancel.ModalResult := mrCancel;
    BtnCancel.Cancel := True;

    // 默认焦点给「取消」：直接回车不该把卸载推进下去
    Form.ActiveControl := BtnCancel;

    if Form.ShowModal = mrOk then
    begin
      DeleteDataChosen := RbDelete.Checked;
      Result := True;
    end;
  finally
    Form.Free;
  end;
end;

// 保留数据时也要清掉的子目录。五个都由客户端下次启动重建：
//   cache     派生视图缓存，重算一份首屏（约 1 秒）
//   evidence  卸载项 / AppX / 快捷方式缓存，本身就有 7 天 TTL
//   logs      app-yyyyMMdd.log，ErrorLog 只留 30 天
//   native    旧版解压 e_sqlite3.dll 的目录（2026-12-25 起共用 {app}\e_sqlite3.dll，
//             不再生成；保留清理旧数据根里的残留）
//   WebView2  Chromium 用户数据；界面偏好存在 settings.json，删了不丢主题
// 名字必须和 Panz.Core/AppPaths.cs 里的目录名逐字一致。
function RegenDirName(Index: Integer): String;
begin
  case Index of
    0: Result := 'cache';
    1: Result := 'evidence';
    2: Result := 'logs';
    3: Result := 'native';
    4: Result := 'WebView2';
  else
    Result := '';
  end;
end;

procedure PurgeRegenerable(DataDir: String);
var
  I: Integer;
  Sub: String;
begin
  for I := 0 to 4 do
  begin
    Sub := AddBackslash(DataDir) + RegenDirName(I);
    if DirExists(Sub) then
    begin
      // 删不掉（WebView2 的子进程可能还没退）就留着：这几个目录都会重建，
      // 残留几个文件不影响数据，没必要为一个缓存目录弹错误框。
      if DelTree(Sub, True, True, True) then
      begin
        // DelTree 只保证内容删掉，空目录本身未必跟着走，补一刀
        RemoveDir(Sub);
        Log('purged ' + Sub);
      end
      else
        Log('could not purge ' + Sub);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;

  DataDir := ExpandConstant('{localappdata}\Winshir\Panz');
  if not DirExists(DataDir) then
    Exit;

  // 不删数据不等于一点都不删：库、概述、规则、设置留下，能重建的缓存清掉。
  if not DeleteDataChosen then
  begin
    PurgeRegenerable(DataDir);
    Exit;
  end;

  // 删不掉通常是 WebView2 的子进程还占着 Panz\WebView2
  if not DelTree(DataDir, True, True, True) then
    MsgBox(FmtMessage(CustomMessage('DeleteDataFailed'), [DataDir]), mbError, MB_OK)
  else
  begin
    RemoveDir(DataDir);   // 同上：别在 LocalAppData 里留一个空的数据根
    // 数据根是「发布者\产品」两层，产品目录走掉后发布者那层就空了。
    // RemoveDir 只在空目录时成功 —— 将来 Winshir 出了第二个产品，这里自动什么都不做，
    // 不会把别人的数据一起端掉。
    RemoveDir(ExtractFileDir(DataDir));
  end;
end;
