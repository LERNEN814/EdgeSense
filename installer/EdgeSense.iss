; EdgeSense portable installer (Inno Setup 7).
; Ships the published shell + AI worker; optional AI models are fetched from the exact
; catalogs/URLs/SHA-256 digests the app itself uses (no app changes required).

#define MyAppName "EdgeSense"
#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#define MyAppExeName "EdgeSense.Shell.exe"

[Setup]
AppId={{2B7F1C64-9A3E-4D2A-9E51-7A0C1F3B5D88}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher=EdgeSense
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
VersionInfoDescription=EdgeSense 便携安装程序
DefaultDirName={code:GetDefaultDir}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; Install per-user: the shell writes its data next to the executable (portable root model),
; so Program Files' ACLs would break runtime writes and autostart.
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SourceDir={#SourcePath}\..\.caches\installer-stage
OutputDir={#SourcePath}\..\.caches\dist
OutputBaseFilename=EdgeSense-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
CloseApplications=yes
UninstallDisplayIcon={app}\app\{#MyAppExeName}
UninstallDisplayName={#MyAppName}

[Languages]
Name: "chs"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "autostart"; Description: "开机自动启动（登录后在托盘常驻）"; GroupDescription: "启动选项："; Flags: checkedonce
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "启动选项："; Flags: unchecked checkedonce
Name: "models_small"; Description: "下载 OCR / 识曲 / 语义检索模型（约 122 MB）"; GroupDescription: "本地 AI 模型（可稍后在应用设置内下载）："; Flags: checkedonce
Name: "models_llm"; Description: "下载本地大模型 Qwen3-VL-8B 与 llama.cpp CUDA 运行时（约 6.3 GB）"; GroupDescription: "本地 AI 模型（可稍后在应用设置内下载）："; Flags: unchecked checkedonce

[Files]
Source: "edgesense.root"; DestDir: "{app}"; Flags: ignoreversion
Source: "README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "data\config.json"; DestDir: "{app}\data"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "tools\fetch-assets.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion

[Dirs]
; Portable data root: created empty, never removed by the uninstaller (user data).
Name: "{app}\data"; Flags: uninsneveruninstall
Name: "{app}\data\vault"; Flags: uninsneveruninstall
Name: "{app}\data\clipboard"; Flags: uninsneveruninstall
Name: "{app}\data\index"; Flags: uninsneveruninstall
Name: "{app}\data\logs"; Flags: uninsneveruninstall
Name: "{app}\data\cache\openvino"; Flags: uninsneveruninstall
Name: "{app}\data\models\llm"; Flags: uninsneveruninstall
Name: "{app}\data\models\ocr"; Flags: uninsneveruninstall
Name: "{app}\data\models\audio"; Flags: uninsneveruninstall
Name: "{app}\data\models\embedding"; Flags: uninsneveruninstall
Name: "{app}\runtime\llama"; Flags: uninsneveruninstall

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "EdgeSense"; ValueData: """{app}\app\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: autostart

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\app\{#MyAppExeName}"; WorkingDir: "{app}\app"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\app\{#MyAppExeName}"; WorkingDir: "{app}\app"; Tasks: desktopicon

[UninstallDelete]
Type: filesandordirs; Name: "{app}\runtime"
Type: filesandordirs; Name: "{app}\data\cache"
Type: filesandordirs; Name: "{app}\tools"

[Run]
Filename: "{app}\app\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]

function IsMicrosoftWindowsDesktop10Installed(): Boolean;
var
  FindRec: TFindRec;
  RootDir: String;
begin
  Result := False;
  RootDir := ExpandConstant('{commonpf}\dotnet\shared\Microsoft.WindowsDesktop.App');
  if not DirExists(RootDir) then
    Exit;
  if FindFirst(RootDir + '\10.*', FindRec) then
  try
    repeat
      if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
      begin
        Result := True;
        Exit;
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if not IsMicrosoftWindowsDesktop10Installed() then
  begin
    MsgBox('未检测到 .NET 10 Desktop Runtime，EdgeSense 无法启动。' + #13#10#13#10 +
           '请先从 https://dotnet.microsoft.com/download/dotnet/10.0 安装 ' +
           '.NET Desktop Runtime 10.0（x64）后再运行本安装程序。',
           mbCriticalError, MB_OK);
    Result := False;
  end;
end;

{ Prefer a non-system fixed drive with the most free space (models can reach ~6.3 GB),
  falling back to the system drive. }
function GetDefaultDir(Param: String): String;
var
  I: Integer;
  FreeBytes, TotalBytes, BestFree: Int64;
  Candidate, Best, SystemDrive: String;
begin
  Best := '';
  BestFree := -1;
  SystemDrive := Uppercase(Copy(ExpandConstant('{sd}'), 1, 1));
  for I := Ord('D') to Ord('Z') do
  begin
    if Uppercase(Chr(I)) = SystemDrive then
      Continue;
    Candidate := Chr(I) + ':\';
    if not DirExists(Candidate) then
      Continue;
    if not GetSpaceOnDisk64(Candidate, FreeBytes, TotalBytes) then
      Continue;
    if (TotalBytes > 0) and (FreeBytes > BestFree) then
    begin
      BestFree := FreeBytes;
      Best := Candidate;
    end;
  end;

  if Best = '' then
    Best := ExpandConstant('{sd}\');

  Result := AddBackslash(Best) + 'EdgeSense';
end;

function FetchSelectedModels(): Boolean;
var
  Args: String;
  ResultCode, ShowMode: Integer;
begin
  Result := True;
  if not (WizardIsTaskSelected('models_small') or WizardIsTaskSelected('models_llm')) then
    Exit;

  Args := '/NoProfile -ExecutionPolicy Bypass -File "' +
          ExpandConstant('{app}\tools\fetch-assets.ps1') + '" -Root "' + ExpandConstant('{app}') + '"';
  if WizardIsTaskSelected('models_small') then
    Args := Args + ' -Small';
  if WizardIsTaskSelected('models_llm') then
    Args := Args + ' -Llm';

  if WizardSilent then
    ShowMode := SW_HIDE
  else
    ShowMode := SW_SHOWNORMAL;

  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Args, '',
              ShowMode, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
  begin
    Result := False;
    MsgBox('本地模型下载未完成（退出码 ' + IntToStr(ResultCode) + '）。' + #13#10#13#10 +
           'EdgeSense 主体已安装完成，可稍后在应用内「设置」页重试下载，' + #13#10 +
           '或手动运行：' + #13#10 +
           ExpandConstant('{app}\tools\fetch-assets.ps1') + ' -Root "' + ExpandConstant('{app}') + '" -Small -Llm',
           mbError, MB_OK);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    FetchSelectedModels();
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    { Never touch user data unattended: a suppressed prompt must not be read as
      "yes, delete 6 GB of models and the clipboard history". }
    if UninstallSilent then
      Exit;

    if MsgBox('是否同时删除 EdgeSense 的用户数据（收藏、剪贴板历史、已下载模型）？' + #13#10#13#10 +
              '选择「否」将保留：' + #13#10 + ExpandConstant('{app}\data'),
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{app}\data'), True, True, True);
  end;
end;
