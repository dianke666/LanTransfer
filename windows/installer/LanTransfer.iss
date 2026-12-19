; LanTransfer Windows 安装脚本（Inno Setup 6.3+，UTF-8 无 BOM）
; 设计依据：C7.3、C7.4、任务 32.1（需求 1.2、1.5、1.6、3.5、4.2）

; Inno Setup 6.3 起才把无 BOM 的 UTF-8 脚本与 .isl 按 UTF-8 读取；更早的版本按系统代码页解析，安装界面中文会全部乱码。
; 版本不够时直接终止编译（提示用 ASCII，旧版本也能正常显示）
#if Ver < EncodeVer(6, 3, 0)
  #error Inno Setup 6.3 or later is required: this script and its .isl file are UTF-8 without BOM.
#endif

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish\LanTransfer"
#endif

#define MyAppName "局域网传输"
#define MyAppExeName "LanTransfer.exe"
#define MyAppPublisher "LanTransfer"

[Setup]
; 固定 AppId：覆盖升级时保留 %LOCALAPPDATA%\LanTransfer 用户数据（需求 4.2）
AppId={{7B6E3E2A-4D2C-4E91-9A62-8C2F1D5E9A34}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
; 安装包 exe 的文件版本（RC-14）；版本号由 installer.yml 从 Directory.Build.props 传入
VersionInfoVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\LanTransfer
; 固定安装到 Program Files（AU-M8）：卸载和“修复防火墙规则”会以管理员身份运行 {app} 中的程序，
; 安装目录若可由普通用户写入，替换其中的文件即可借此提权。不显示目录页、不沿用旧版本记下的目录，
; 用 /DIR 指定其他位置时在 PrepareToInstall 中拒绝
DisableDirPage=yes
UsePreviousAppDir=no
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; 最低支持 Windows 10 版本 1809（Build 17763）且仅限 64 位 x64（需求 1.2、1.6）
MinVersion=10.0.17763
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; 安装到 Program Files 与配置 Windows 防火墙规则均需要管理员权限（C7.4）
PrivilegesRequired=admin
; 升级时当前会话中正在运行的实例由 Restart Manager 自动关闭（CloseApplications，静默安装同样会关闭）。
; RC-9：不再设置 AppMutex。它在启动时检测到实例只能提示用户手动退出，静默安装直接失败，CloseApplications 也就不起作用。
; 其他用户会话中的实例 Restart Manager 关不掉，由 [Code] 按程序路径查找并提示（AU-L8）；卸载不经过 Restart Manager，所有会话都检查。
; 不检测 Global\ 命名互斥体：任何本地用户都能抢先创建同名对象，让安装和卸载一直认为程序在运行。
CloseApplications=yes
RestartApplications=no
; 仅简体中文，不弹出语言选择框（需求 1.5、C7.4）
ShowLanguageDialog=no
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
OutputDir=Output
OutputBaseFilename=LanTransfer-Setup-{#MyAppVersion}-win-x64

[Languages]
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"

[Messages]
; 系统要求提示明确告知最低系统版本与架构（需求 1.6、C7.4）
WinVersionTooLowError=局域网传输需要 Windows 10 版本 1809 及以上的 64 位（x64）系统。
OnlyOnTheseArchitectures=局域网传输需要 Windows 10 版本 1809 及以上的 64 位（x64）系统。

[CustomMessages]
chinesesimplified.FirewallConfiguring=正在配置 Windows 防火墙规则...
chinesesimplified.InstallDirNotAllowed=局域网传输只能安装到 Program Files 目录下。%n%n指定的目录：%1
chinesesimplified.AppRunningOtherSession=局域网传输正在其他用户的会话中运行。%n%n请让该用户从托盘图标退出局域网传输，然后点击“重试”。
chinesesimplified.AppRunning=局域网传输正在运行（也可能在其他用户的会话中）。%n%n请先从托盘图标退出所有正在运行的局域网传输，然后点击“重试”。
chinesesimplified.FirewallRepairFailed=未能配置 Windows 防火墙规则，其他设备可能无法发现或连接本机。%n%n安装已完成，可以稍后在程序主界面点击“修复防火墙规则”重试。

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; 按设计 C7.4：只创建开始菜单快捷方式，不添加开机自启
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"

[Run]
; 防火墙规则在 [Code] 的 ssPostInstall 中配置并检查退出码（[Run] 条目无法检查退出码）
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; 卸载时删除本程序防火墙规则，保留 %LOCALAPPDATA%\LanTransfer 中的身份、信任列表、记录与接收文件（需求 3.5、C7.4）。
; --remove-firewall 删除 LanTransfer 规则组中的规则，以及系统“安全警报”弹窗为本程序生成的规则
; （无分组、程序路径为本程序、名称为本程序的文件说明或文件名）；用户自己为本程序建立的其他规则保留不动。
Filename: "{app}\{#MyAppExeName}"; Parameters: "--remove-firewall"; RunOnceId: "LanTransferRemoveFirewall"; Flags: runhidden waituntilterminated

[Code]
{ 安装完成后自动配置局域网 TCP / UDP 入站允许防火墙规则（需求 3.5、C7.3）；失败时提示用户稍后在程序中修复 }
procedure ConfigureFirewall();
var
  ResultCode: Integer;
begin
  WizardForm.StatusLabel.Caption := CustomMessage('FirewallConfiguring');
  if not Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--repair-firewall', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    SuppressibleMsgBox(CustomMessage('FirewallRepairFailed'), mbError, MB_OK, IDOK);
end;

{ 拒绝安装到 Program Files 以外的目录（AU-M8）；返回非空字符串时安装程序显示该消息并停止 }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  AppDir, ProgramFilesDir: String;
begin
  Result := '';
  AppDir := Lowercase(AddBackslash(ExpandConstant('{app}')));
  ProgramFilesDir := Lowercase(AddBackslash(ExpandConstant('{autopf}')));
  if Pos(ProgramFilesDir, AppDir) <> 1 then
    Result := FmtMessage(CustomMessage('InstallDirNotAllowed'), [ExpandConstant('{app}')]);
end;

function GetCurrentProcessId(): DWORD;
  external 'GetCurrentProcessId@kernel32.dll stdcall';
function ProcessIdToSessionId(ProcessId: DWORD; var SessionId: DWORD): BOOL;
  external 'ProcessIdToSessionId@kernel32.dll stdcall';

{ 安装程序所在的会话（提权后仍是同一会话）；取不到时返回 -1，所有会话都当作其他会话 }
function CurrentSessionId(): Integer;
var
  Id: DWORD;
begin
  Result := -1;
  if ProcessIdToSessionId(GetCurrentProcessId(), Id) then
    Result := Id;
end;

{ 按完整路径查找正在运行的实例（AU-L8）。普通用户无法在 Program Files 下放置程序，按路径匹配不会被冒充。
  OtherSessionsOnly 为 True 时忽略当前会话中的实例（升级时由 Restart Manager 关闭，RC-9）。WMI 查询失败时返回 False }
function IsRunningAt(const ExePath: String; OtherSessionsOnly: Boolean): Boolean;
var
  Locator, Service, Processes, Process, PathValue, SessionValue: Variant;
  Path: String;
  I, Session, ProcessSession: Integer;
begin
  Result := False;
  Session := CurrentSessionId();
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('', 'root\CIMV2', '', '');
    Processes := Service.ExecQuery('SELECT ExecutablePath, SessionId FROM Win32_Process WHERE Name = ''{#MyAppExeName}''');
    for I := 0 to Processes.Count - 1 do
    begin
      Process := Processes.ItemIndex(I);
      PathValue := Process.ExecutablePath;
      SessionValue := Process.SessionId;
      ProcessSession := -2;
      if not VarIsNull(SessionValue) then
        ProcessSession := SessionValue;
      if OtherSessionsOnly and (Session >= 0) and (ProcessSession = Session) then
        Continue;
      if not VarIsNull(PathValue) then
      begin
        Path := PathValue;
        if CompareText(Path, ExePath) = 0 then
        begin
          Result := True;
          Exit;
        end;
      end;
    end;
  except
    Result := False;
  end;
end;

{ 有实例在运行时提示退出并重试；用户取消（或静默模式）时返回 False，安装或卸载随即退出 }
function EnsureNotRunning(const ExePath: String; OtherSessionsOnly: Boolean; const MessageName: String): Boolean;
begin
  Result := True;
  while IsRunningAt(ExePath, OtherSessionsOnly) do
  begin
    if SuppressibleMsgBox(CustomMessage(MessageName), mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

function InitializeSetup(): Boolean;
begin
  { 安装目录固定为 DefaultDirName（AU-M8），此时还不能展开 app 目录常量。
    只检查其他会话：当前会话中的实例在“准备安装”时由 Restart Manager 关闭（RC-9） }
  Result := EnsureNotRunning(ExpandConstant('{autopf}\LanTransfer\{#MyAppExeName}'), True, 'AppRunningOtherSession');
end;

function InitializeUninstall(): Boolean;
begin
  { 卸载不经过 Restart Manager：所有会话中的实例都要先退出，否则程序文件删不掉 }
  Result := EnsureNotRunning(ExpandConstant('{app}\{#MyAppExeName}'), False, 'AppRunning');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    ConfigureFirewall();
end;
