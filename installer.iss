; 知鸟学习助手 安装脚本（Inno Setup 6）
; 编译：ISCC.exe installer.iss

#define MyAppName "知鸟学习助手"
#define MyAppVersion "1.2.19"
#define MyAppExeName "ZhiNiaoAll.exe"
#define MyAppPublisher "AiMsTaR0506"
#define MyAppUrl "https://github.com/AiMsTaR0506/zhiniao-helper"

[Setup]
AppId={{7C41E3A8-2B5D-4E19-9A6F-3D8C1B0F5E24}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppUrl}
AppSupportURL={#MyAppUrl}
AppUpdatesURL={#MyAppUrl}
DefaultDirName={localappdata}\Programs\知鸟学习助手
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
OutputDir=..\发布
OutputBaseFilename=知鸟学习助手_安装包_v{#MyAppVersion}
SetupIconFile=assets\app.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=no
AllowNoIcons=yes
VersionInfoVersion=1.2.19.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} 安装程序
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}

[Languages]
Name: "chs"; MessagesFile: "..\tools\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: checkedonce

[Files]
Source: "..\知鸟学习助手\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "assets\app.ico"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Comment: "{#MyAppName} · 内勤学时/积分版"; Tasks: desktopicon
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Comment: "{#MyAppName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CopyDirWithRobocopy(const Src, Dst: String);
var
  R: Integer;
  Params: String;
begin
  if not DirExists(Src) then exit;
  Params := '"' + Src + '" "' + Dst + '" /E' +
            ' /XD Cache GPUCache "Code Cache" "Service Worker" DawnCache DawnGraphiteCache DawnWebGPUCache ShaderCache GrShaderCache' +
            ' /NFL /NDL /NJH /NJS /NP /R:1 /W:1';
  Exec('robocopy.exe', Params, '', SW_HIDE, ewWaitUntilTerminated, R);
end;

function MigrateOldData(): String;
var
  Olds: array[0..1] of String;
  Names: array[0..2] of String;
  I, J: Integer;
  Src, Dst, FileName: String;
begin
  Result := '';
  Dst := ExpandConstant('{app}');
  if DirExists(Dst + '\profile') then exit;

  Olds[0] := 'D:\DOUBAO\zhiniaoxuexi\知鸟学习助手';
  Olds[1] := ExpandConstant('{userdesktop}\知鸟学习助手');
  Names[0] := 'profile';
  Names[1] := 'profile-2';
  Names[2] := 'profile-jb';

  for I := 0 to 1 do
  begin
    Src := Olds[I];
    if CompareText(Src, Dst) = 0 then continue;
    if not DirExists(Src + '\profile') then continue;

    for J := 0 to 2 do
      CopyDirWithRobocopy(Src + '\' + Names[J], Dst + '\' + Names[J]);

    FileName := Src + '\accounts-nc.json';
    if FileExists(FileName) then FileCopy(FileName, Dst + '\accounts-nc.json', False);
    FileName := Src + '\accounts.json';
    if FileExists(FileName) then FileCopy(FileName, Dst + '\accounts.json', False);
    FileName := Src + '\neiqin-state.json';
    if FileExists(FileName) then FileCopy(FileName, Dst + '\neiqin-state.json', False);

    Result := Src;
    exit;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  R: Integer;
begin
  Exec(ExpandConstant('{cmd}'), '/c taskkill /F /IM {#MyAppExeName} >nul 2>&1', '', SW_HIDE, ewWaitUntilTerminated, R);
  Sleep(1500);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Src: String;
begin
  if CurStep = ssPostInstall then
  begin
    Src := MigrateOldData();
    if Src <> '' then
      Log('LEGACY-MIGRATED 已从旧目录迁移登录数据: ' + Src);
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpFinished then
    WizardForm.FinishedLabel.Caption :=
      WizardForm.FinishedLabel.Caption + #13#10#13#10 +
      '首次启动请在程序窗口里登录知鸟账号，登录后会记住账号。';
end;
