; 夏种财务专业版 — Setup.exe 安装向导 (Inno Setup 6)
; 由 GitHub Actions windows-latest 构建：先 dotnet publish 服务器/客户端/服务器管理界面到 payload\server（含 XiazhangPro.ServerManager.exe）、payload\client，
; 再下载中文语言文件 ChineseSimplified.isl 到 Inno Setup 的 Languages 目录，最后 ISCC 编译本脚本。
; v0.4.3 新增「使用教程」组件（v0.4.8 补齐第 11 集）：workflow 先从本仓库 tutorial-assets-v1 Release 下载 11 集横竖双版 MG 教程（22 个 MP4）+中英文档包，
; 校验 SHA256 后组装到 payload\tutorial，装到 {app}\使用教程（横屏/竖屏/docs/教程图片/文档教程），桌面与开始菜单建「夏种财务使用教程」快捷方式。
; 覆盖安装与卸载均保留数据：服务器数据在 {app}\服务器\xiazhang-pro-data，客户端本地库在 {app}\客户端\xiazhang-pro-local.db。
#define MyAppName "夏种财务专业版"
#define MyAppVersion "0.4.8"
#define MyAppPublisher "韩晓寒"
#define MyAppURL "https://github.com/hanxiao2006a/xiazhang-pro"

[Setup]
AppId={{A4E95555-0258-4777-9095-C4BA27CE82C9}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
DefaultDirName=C:\XiazhangPro
DefaultGroupName=夏种财务专业版
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=XiazhangPro-Setup-v{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
MinVersion=10.0
UninstallDisplayName=夏种财务专业版 v{#MyAppVersion}
UninstallDisplayIcon={app}\app.ico
SetupIconFile=app.ico
InfoAfterFile=安装完成说明.txt
CloseApplications=yes
UsePreviousAppDir=yes
UsePreviousTasks=yes
UsePreviousSetupType=yes

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Types]
; 预设只是快捷勾选：安装时「服务器」与「员工版（客户端）」可同时勾选，也可只选其一，默认两项都勾（full）
Name: "full"; Description: "服务器 + 员工版（客户端）+ 使用教程（管理员电脑，推荐）"
Name: "serveronly"; Description: "仅服务器 + 使用教程"
Name: "employee"; Description: "仅员工版（客户端）+ 使用教程（员工电脑）"
Name: "custom"; Description: "自定义安装（自行勾选组件）"; Flags: iscustom

[Components]
Name: "server"; Description: "服务器（装在管理员电脑，数据存本机，员工通过局域网连接；含「夏种财务服务器管理」图形界面）"; Types: full serveronly custom
Name: "client"; Description: "员工版（客户端）（登录记账，断网可离线记账）"; Types: full employee custom
Name: "tutorial"; Description: "使用教程（MG 动画 11 集横竖双版 + 中英文对照文档 + 文档教程，约 430MB，装后桌面「夏种财务使用教程」打开）"; Types: full serveronly employee custom

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式（夏种财务服务器管理 / 启动服务器 / 夏种财务客户端 / 夏种财务使用教程）"; GroupDescription: "附加任务："; Flags: checkedonce
Name: "autostart"; Description: "服务器开机自启（登录 Windows 后自动启动服务器）"; GroupDescription: "附加任务："; Flags: unchecked; Components: server

[Dirs]
Name: "{app}\服务器\xiazhang-pro-data"; Components: server

[Files]
Source: "payload\server\*"; DestDir: "{app}\服务器"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: server
Source: "payload\client\*"; DestDir: "{app}\客户端"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: client
Source: "payload\tutorial\*"; DestDir: "{app}\使用教程"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: tutorial
Source: "payload\XiazhangPro-TrustCert.cer"; DestDir: "{app}"; Flags: ignoreversion
Source: "app.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "使用说明.txt"; DestDir: "{app}"; Flags: ignoreversion isreadme
Source: "安装完成说明.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "scripts\服务器管理.bat"; DestDir: "{app}"; Flags: ignoreversion; Components: server
Source: "scripts\启动服务器.bat"; DestDir: "{app}"; Flags: ignoreversion; Components: server
Source: "scripts\停止服务器.bat"; DestDir: "{app}"; Flags: ignoreversion; Components: server
Source: "scripts\查本机IP.bat"; DestDir: "{app}"; Flags: ignoreversion; Components: server
Source: "scripts\重置管理员密码.bat"; DestDir: "{app}"; Flags: ignoreversion; Components: server
Source: "scripts\重置管理员密码.txt"; DestDir: "{app}"; Flags: ignoreversion; Components: server

; 桌面图标定版（Han 2026-12-23 选第5款印章风：夏种财务+XZ 红印）：client/server-manager csproj ApplicationIcon=app.ico，[Setup] SetupIconFile=app.ico，快捷方式 IconFilename={app}\app.ico。
[Icons]
Name: "{group}\夏种财务服务器管理"; Filename: "{app}\服务器\XiazhangPro.ServerManager.exe"; WorkingDir: "{app}\服务器"; Components: server; IconFilename: "{app}\app.ico"
Name: "{group}\启动服务器"; Filename: "{app}\启动服务器.bat"; WorkingDir: "{app}\服务器"; Components: server
Name: "{group}\停止服务器"; Filename: "{app}\停止服务器.bat"; WorkingDir: "{app}"; Components: server
Name: "{group}\查本机IP"; Filename: "{app}\查本机IP.bat"; WorkingDir: "{app}"; Components: server
Name: "{group}\重置管理员密码"; Filename: "{app}\重置管理员密码.bat"; WorkingDir: "{app}"; Components: server
Name: "{group}\夏种财务客户端"; Filename: "{app}\客户端\XiazhangPro.Client.exe"; WorkingDir: "{app}\客户端"; Components: client; IconFilename: "{app}\app.ico"
Name: "{group}\夏种财务使用教程"; Filename: "{app}\使用教程"; Components: tutorial
Name: "{group}\使用说明"; Filename: "{app}\使用说明.txt"
Name: "{group}\卸载夏种财务专业版"; Filename: "{uninstallexe}"
Name: "{autodesktop}\夏种财务服务器管理"; Filename: "{app}\服务器\XiazhangPro.ServerManager.exe"; WorkingDir: "{app}\服务器"; Tasks: desktopicon; Components: server; IconFilename: "{app}\app.ico"
Name: "{autodesktop}\启动服务器"; Filename: "{app}\启动服务器.bat"; WorkingDir: "{app}\服务器"; Tasks: desktopicon; Components: server
Name: "{autodesktop}\夏种财务专业版"; Filename: "{app}\客户端\XiazhangPro.Client.exe"; WorkingDir: "{app}\客户端"; Tasks: desktopicon; Components: client; IconFilename: "{app}\app.ico"
Name: "{autodesktop}\夏种财务使用教程"; Filename: "{app}\使用教程"; Tasks: desktopicon; Components: tutorial

[Run]
; 服务器开机自启：创建计划任务（当前用户登录时启动服务器）
Filename: "{sys}\schtasks.exe"; Parameters: "/Create /TN ""XiazhangProServer"" /TR ""\""{app}\服务器\XiazhangPro.Server.exe\"" /SC ONLOGON /RL LIMITED /F"; Flags: runhidden waituntilterminated; Tasks: autostart; Components: server
; 管理员安装时预置防火墙放行规则（非管理员安装则首次启动服务器时在防火墙弹窗点允许）
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""夏种财务专业版服务器"" dir=in action=allow program=""{app}\服务器\XiazhangPro.Server.exe"" enable=yes profile=any"; Flags: runhidden waituntilterminated; Components: server; Check: IsAdminInstallMode
; 安装完成页可选立即启动
Filename: "{app}\服务器\XiazhangPro.ServerManager.exe"; Description: "打开服务器管理界面（图形界面启动/停止/设置服务器，推荐）"; Flags: postinstall nowait skipifsilent unchecked; Components: server
Filename: "{app}\启动服务器.bat"; Description: "立即启动服务器（黑窗口保持开着，防火墙弹窗点允许）"; Flags: postinstall nowait skipifsilent shellexec; Components: server
Filename: "{app}\客户端\XiazhangPro.Client.exe"; Description: "打开客户端（服务器地址填 http://本机IP:8866，本机测试填 http://127.0.0.1:8866）"; Flags: postinstall nowait skipifsilent unchecked; Components: client

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""XiazhangProServer"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "DelServerTask"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""夏种财务专业版服务器"""; Flags: runhidden waituntilterminated; RunOnceId: "DelFwRule"

[Code]
var
  ComponentHintShown: Boolean;

{ 组件选择页首次进入时弹窗：讲清服务器版与员工版区别（Han 2026-12-22） }
procedure ShowComponentHint;
var
  Form: TSetupForm;
  Lbl: TNewStaticText;
  ChkNoMore: TNewCheckBox;
  BtnOk: TNewButton;
  HideVal: Cardinal;
begin
  if ComponentHintShown or WizardSilent then
    Exit;
  ComponentHintShown := True;
  { 勾过「不再提示」则下次安装/覆盖升级不再弹 }
  if RegQueryDWordValue(HKCU, 'Software\XiazhangPro', 'HideComponentHint', HideVal) and (HideVal = 1) then
    Exit;
  Form := CreateCustomForm(ScaleX(540), ScaleY(450), False, True);
  try
    Form.Caption := '服务器版和员工版的区别';
    Form.Position := poScreenCenter;
    Lbl := TNewStaticText.Create(Form);
    Lbl.Parent := Form;
    Lbl.Left := ScaleX(20);
    Lbl.Top := ScaleY(16);
    Lbl.Width := ScaleX(500);
    Lbl.Height := ScaleY(360);
    Lbl.AutoSize := False;
    Lbl.WordWrap := True;
    Lbl.Caption :=
      '【服务器版】装在管理员/主机电脑上，保存全部账套数据，员工电脑都连接它做账。' + #13#10 +
      '一家公司只装一台服务器，这台电脑要保持开机，员工才能连上。' + #13#10 +
      '勾了服务器还会装「夏种财务服务器管理」图形界面：启动/停止、改端口、备份、看日志都在里面，不用盯黑窗口。' + #13#10 + #13#10 +
      '【员工版（客户端）】每位员工的电脑都装，登录后连接服务器做账，' + #13#10 +
      '不保存公司总数据（断网时可离线记账，联网后自动同步）。' + #13#10 + #13#10 +
      '怎么勾选：' + #13#10 +
      '· 管理员电脑：两项都勾（服务器 + 员工版）' + #13#10 +
      '· 员工电脑：只勾「员工版（客户端）」' + #13#10 +
      '· 只当主机的电脑：只勾「服务器」' + #13#10 + #13#10 +
      '【使用教程】MG 动画 11 集横竖双版 + 中英文对照文档 + 文档教程（约 430MB），默认勾选；' + #13#10 +
      '装后双击桌面「夏种财务使用教程」打开教程文件夹，空间紧张的电脑可取消勾选。';
    ChkNoMore := TNewCheckBox.Create(Form);
    ChkNoMore.Parent := Form;
    ChkNoMore.Left := ScaleX(20);
    ChkNoMore.Top := ScaleY(386);
    ChkNoMore.Width := ScaleX(200);
    ChkNoMore.Caption := '不再提示';
    BtnOk := TNewButton.Create(Form);
    BtnOk.Parent := Form;
    BtnOk.Left := ScaleX(360);
    BtnOk.Top := ScaleY(380);
    BtnOk.Width := ScaleX(160);
    BtnOk.Height := ScaleY(36);
    BtnOk.Caption := '我已知晓，跳过';
    BtnOk.ModalResult := mrOk;
    BtnOk.Default := True;
    Form.ActiveControl := BtnOk;
    Form.ShowModal;
    if ChkNoMore.Checked then
      RegWriteDWordValue(HKCU, 'Software\XiazhangPro', 'HideComponentHint', 1);
  finally
    Form.Free;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpSelectComponents then
    ShowComponentHint;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  { 服务器与员工版可同时勾选，也可只选其一，但不能两项都不选 }
  if CurPageID = wpSelectComponents then
  begin
    if (not IsComponentSelected('server')) and (not IsComponentSelected('client')) then
    begin
      MsgBox('请至少勾选一项：「服务器」和「员工版（客户端）」可以同时勾选，也可以只选其中一项（只装「使用教程」不行）。',
             mbInformation, MB_OK);
      Result := False;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  { 覆盖安装旧版时提醒先关闭正在运行的服务器/客户端，避免文件占用导致安装失败 }
  if FileExists(ExpandConstant('{app}\服务器\XiazhangPro.Server.exe')) or
     FileExists(ExpandConstant('{app}\客户端\XiazhangPro.Client.exe')) then
  begin
    if MsgBox('检测到已安装旧版夏种财务专业版。' + #13#10 +
              '继续安装将覆盖程序文件，数据（服务器\xiazhang-pro-data、客户端本地库）会完整保留。' + #13#10 + #13#10 +
              '请先关闭正在运行的服务器窗口、服务器管理界面和客户端程序，再点「确定」继续；点「取消」退出安装。',
              mbConfirmation, MB_OKCANCEL) = IDCANCEL then
      Result := '已取消安装：请先关闭服务器窗口、服务器管理界面和客户端程序后重试。';
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Info: String;
begin
  if CurStep = ssPostInstall then
  begin
    Info := '夏种财务专业版 v{#MyAppVersion}（安装向导版）' + #13#10;
    if IsComponentSelected('server') and IsComponentSelected('client') then
      Info := Info + '已安装组件: 服务器 + 员工版（客户端）' + #13#10
    else if IsComponentSelected('server') then
      Info := Info + '已安装组件: 仅服务器' + #13#10
    else
      Info := Info + '已安装组件: 仅员工版（客户端）' + #13#10;
    if IsComponentSelected('server') then
      Info := Info + '服务器数据目录: 服务器\xiazhang-pro-data（覆盖安装与卸载均保留）' + #13#10;
    if IsComponentSelected('client') then
      Info := Info + '客户端本地库: 客户端\xiazhang-pro-local.db（卸载保留）' + #13#10;
    if IsComponentSelected('tutorial') then
      Info := Info + '使用教程: 使用教程\（MG 动画 11 集横竖双版 + 中英文对照文档，桌面「夏种财务使用教程」打开）' + #13#10;
    Info := Info +
            '初始管理员: hecunzhen（密码与 HTML 版管理员相同）+ admin / admin123，首次登录后请改密码' + #13#10 +
            '作者: 韩晓寒 QQ:710013903' + #13#10;
    SaveStringToFile(ExpandConstant('{app}\版本信息.txt'), Info, False);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    if not UninstallSilent then
      MsgBox('卸载前请先关闭服务器窗口、服务器管理界面和客户端程序，关闭后点「确定」继续。' + #13#10 + #13#10 +
             '卸载将删除程序文件与开机自启任务，但保留数据：' + #13#10 +
             '· 服务器数据：服务器\xiazhang-pro-data' + #13#10 +
             '· 客户端本地库：客户端\xiazhang-pro-local.db' + #13#10 +
             '如需彻底删除数据，卸载后手动删除安装文件夹即可。', mbInformation, MB_OK);
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    if not UninstallSilent then
      MsgBox('卸载完成。数据已保留在安装文件夹中（服务器\xiazhang-pro-data 与客户端本地库），重新安装即可继续使用原数据。', mbInformation, MB_OK);
  end;
end;
