; Mechrevo Console Official Windows x64 Installer (Inno Setup 6)
; Supports:
;  1. In-place Overwrite Install (覆盖安装) for compatible upgrades, stopping running processes/service safely
;  2. Gated Uninstall-Reinstall (卸载重装) with interactive Chinese warning & user cancel on:
;     - Downgrade (installer version < installed version)
;     - Breaking version / schema change (installed version < MinInPlaceUpgradeVersion)
;     - Install directory change (prevents dual copies & service path conflicts)
;     - Unmanaged legacy MechrevoConsoleService (e.g. previous portable/source takeover)
;  3. Preserves %ProgramData%\MechrevoConsole user settings on upgrades & reinstalls
;  4. Restores OEM GCUBridge & prompts config cleanup ONLY on voluntary full uninstall

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef MinInPlaceUpgradeVersion
  #define MinInPlaceUpgradeVersion "1.0.0"
#endif

#ifndef MyInstallSchema
  #define MyInstallSchema "1"
#endif

#ifndef StageDir
  #define StageDir "stage"
#endif

#ifndef OutputDir
  #define OutputDir "..\release-artifacts"
#endif

#define MyAppName "机械革命控制台"
#define MyAppEnglishName "Mechrevo Console"
#define MyAppPublisher "XinLinYu"
#define MyAppURL "https://github.com/XinLinYu/mechrevo-console"
#define MyAppId "{{7E8C4A9B-5F32-4C19-9A61-3B5E92F8C1D4}"
#define MyAppIdBare "{7E8C4A9B-5F32-4C19-9A61-3B5E92F8C1D4}"
#define MyRegKey "Software\MechrevoConsole"
#define MyUninstallRegKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E8C4A9B-5F32-4C19-9A61-3B5E92F8C1D4}_is1"
#define MyServiceName "MechrevoConsoleService"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoCopyright=Copyright (c) 2026 {#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoDescription={#MyAppName} 安装程序
DefaultDirName={autopf}\MechrevoConsole
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
UsePreviousTasks=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#OutputDir}
OutputBaseFilename=MechrevoConsole-Setup-v{#MyAppVersion}-x64
SetupIconFile=..\src\Mechrevo.Console\Assets\app.ico
UninstallDisplayIcon={app}\Console\Mechrevo.Console.exe
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no
LicenseFile=..\LICENSE

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl,ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "takeover"; Description: "{cm:EnableTakeoverTask}"; GroupDescription: "{cm:TakeoverGroup}"

[Dirs]
Name: "{commonappdata}\MechrevoConsole"; Permissions: users-modify
Name: "{commonappdata}\MechrevoConsole\config"; Permissions: users-modify
Name: "{commonappdata}\MechrevoConsole\logs"; Permissions: users-modify
Name: "{commonappdata}\MechrevoConsole\updates"; Permissions: users-modify

[Files]
Source: "{#StageDir}\Console\*"; DestDir: "{app}\Console"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\Service\*"; DestDir: "{app}\Service"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\TrayOsd\*"; DestDir: "{app}\TrayOsd"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\tools\Install-Takeover.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion
Source: "{#StageDir}\tools\Restore-OriginalConsole.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion
Source: "{#StageDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\Console\Mechrevo.Console.exe"; WorkingDir: "{app}\Console"; IconFilename: "{app}\Console\Assets\app.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\Console\Mechrevo.Console.exe"; WorkingDir: "{app}\Console"; IconFilename: "{app}\Console\Assets\app.ico"; Tasks: desktopicon

[Registry]
Root: HKLM64; Subkey: "{#MyRegKey}"; ValueType: string; ValueName: "Version"; ValueData: "{#MyAppVersion}"; Flags: uninsdeletekey
Root: HKLM64; Subkey: "{#MyRegKey}"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKLM64; Subkey: "{#MyRegKey}"; ValueType: string; ValueName: "InstallSchema"; ValueData: "{#MyInstallSchema}"; Flags: uninsdeletekey

[Run]
; Relaunch TrayOsd in original interactive user session (non-elevated) if it was running or takeover enabled
Filename: "{app}\TrayOsd\Mechrevo.TrayOsd.exe"; WorkingDir: "{app}\TrayOsd"; Flags: nowait runasoriginaluser; Check: ShouldLaunchTrayAfterInstall
; Interactive finish checkbox
Filename: "{app}\Console\Mechrevo.Console.exe"; WorkingDir: "{app}\Console"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall runasoriginaluser skipifsilent; Check: ShouldOfferLaunchConsoleAfterInstall
; Silent in-app auto-update auto-relaunch
Filename: "{app}\Console\Mechrevo.Console.exe"; WorkingDir: "{app}\Console"; Flags: nowait runasoriginaluser; Check: ShouldAutoLaunchConsoleAfterInstall

[Code]
var
  GExistingInstalled: Boolean;
  GExistingVersion: String;
  GExistingInstallDir: String;
  GExistingUninstallCmd: String;
  GExistingSchema: String;
  GWasServiceInstalled: Boolean;
  GWasServiceRunning: Boolean;
  GWasTrayRunning: Boolean;
  GWasAutoStartEnabled: Boolean;
  GCleanLegacyService: Boolean;
  GDidReinstallCleanup: Boolean;
  GTakeoverFailed: Boolean;

function HasCmdFlag(const FlagName: String): Boolean;
var
  I: Integer;
  P: String;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    P := Uppercase(ParamStr(I));
    if (P = Uppercase('/' + FlagName)) or
       (P = Uppercase('/' + FlagName + '=1')) or
       (P = Uppercase('--' + FlagName)) then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function IsAutoUpdateMode(): Boolean;
begin
  Result := HasCmdFlag('MECHREVO_AUTOUPDATE');
end;

function IsReinstallUninstall(): Boolean;
begin
  Result := HasCmdFlag('MECHREVO_REINSTALL');
end;

function NormalizeDir(const S: String): String;
begin
  Result := Lowercase(RemoveBackslashUnlessRoot(Trim(RemoveQuotes(S))));
end;

function ExtractVersionPart(var S: String): Integer;
var
  DotPos: Integer;
  Token: String;
begin
  DotPos := Pos('.', S);
  if DotPos > 0 then
  begin
    Token := Copy(S, 1, DotPos - 1);
    Delete(S, 1, DotPos);
  end
  else
  begin
    Token := S;
    S := '';
  end;
  Result := StrToIntDef(Token, 0);
end;

function CompareSemVer(const VerA, VerB: String): Integer;
var
  A, B: String;
  DashPos, PlusPos: Integer;
  MajA, MinA, PatA: Integer;
  MajB, MinB, PatB: Integer;
begin
  A := Trim(VerA);
  B := Trim(VerB);
  if (Length(A) > 0) and ((A[1] = 'v') or (A[1] = 'V')) then Delete(A, 1, 1);
  if (Length(B) > 0) and ((B[1] = 'v') or (B[1] = 'V')) then Delete(B, 1, 1);

  PlusPos := Pos('+', A); if PlusPos > 0 then A := Copy(A, 1, PlusPos - 1);
  PlusPos := Pos('+', B); if PlusPos > 0 then B := Copy(B, 1, PlusPos - 1);
  DashPos := Pos('-', A); if DashPos > 0 then A := Copy(A, 1, DashPos - 1);
  DashPos := Pos('-', B); if DashPos > 0 then B := Copy(B, 1, DashPos - 1);

  MajA := ExtractVersionPart(A);
  MinA := ExtractVersionPart(A);
  PatA := ExtractVersionPart(A);

  MajB := ExtractVersionPart(B);
  MinB := ExtractVersionPart(B);
  PatB := ExtractVersionPart(B);

  if MajA <> MajB then
  begin
    if MajA < MajB then Result := -1 else Result := 1;
    Exit;
  end;
  if MinA <> MinB then
  begin
    if MinA < MinB then Result := -1 else Result := 1;
    Exit;
  end;
  if PatA <> PatB then
  begin
    if PatA < PatB then Result := -1 else Result := 1;
    Exit;
  end;
  Result := 0;
end;

function ReadExistingInstallation(): Boolean;
var
  UninsStr: String;
begin
  Result := False;
  GExistingInstalled := False;
  GExistingVersion := '';
  GExistingInstallDir := '';
  GExistingUninstallCmd := '';
  GExistingSchema := '';

  if RegQueryStringValue(HKLM64, '{#MyUninstallRegKey}', 'UninstallString', UninsStr) and (Trim(UninsStr) <> '') then
  begin
    GExistingUninstallCmd := RemoveQuotes(Trim(UninsStr));
    RegQueryStringValue(HKLM64, '{#MyUninstallRegKey}', 'DisplayVersion', GExistingVersion);
    RegQueryStringValue(HKLM64, '{#MyUninstallRegKey}', 'InstallLocation', GExistingInstallDir);

    if Trim(GExistingVersion) = '' then
      RegQueryStringValue(HKLM64, '{#MyRegKey}', 'Version', GExistingVersion);
    if Trim(GExistingInstallDir) = '' then
      RegQueryStringValue(HKLM64, '{#MyRegKey}', 'InstallDir', GExistingInstallDir);
    RegQueryStringValue(HKLM64, '{#MyRegKey}', 'InstallSchema', GExistingSchema);

    GExistingInstalled := FileExists(GExistingUninstallCmd);
    Result := GExistingInstalled;
  end;
end;

function QueryExistingServiceImagePath(var ImagePath: String): Boolean;
begin
  ImagePath := '';
  Result := RegQueryStringValue(HKLM64, 'SYSTEM\CurrentControlSet\Services\{#MyServiceName}', 'ImagePath', ImagePath);
  if Result then
    ImagePath := Trim(RemoveQuotes(ImagePath));
end;

function IsProcessRunning(const ExeName: String): Boolean;
var
  Rc: Integer;
begin
  Result := Exec(
    ExpandConstant('{sys}\cmd.exe'),
    '/C tasklist /FI "IMAGENAME eq ' + ExeName + '" 2>NUL | find /I "' + ExeName + '" >NUL',
    '', SW_HIDE, ewWaitUntilTerminated, Rc) and (Rc = 0);
end;

function IsServiceRunning(const SvcName: String): Boolean;
var
  Rc: Integer;
begin
  Result := Exec(
    ExpandConstant('{sys}\cmd.exe'),
    '/C sc.exe query "' + SvcName + '" 2>NUL | find /I "RUNNING" >NUL',
    '', SW_HIDE, ewWaitUntilTerminated, Rc) and (Rc = 0);
end;

procedure BackupStateBeforeUpgrade();
var
  StateFile, PreUpgradeBak: String;
begin
  StateFile := ExpandConstant('{commonappdata}\MechrevoConsole\config\console-state.json');
  PreUpgradeBak := ExpandConstant('{commonappdata}\MechrevoConsole\config\console-state.pre-upgrade.bak');
  if FileExists(StateFile) then
  begin
    try
      FileCopy(StateFile, PreUpgradeBak, False);
    except
    end;
  end;
end;

procedure StopRunningConsoleComponents(const DeleteService: Boolean);
var
  Rc, Retry: Integer;
begin
  // Preserve a pre-upgrade safety copy of user config & AppBindings before stopping any process
  BackupStateBeforeUpgrade();

  // Gracefully stop elevated service first so it flushes any in-flight atomic write cleanly
  if RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\{#MyServiceName}') then
  begin
    Exec(ExpandConstant('{sys}\sc.exe'), 'stop {#MyServiceName}', '', SW_HIDE, ewWaitUntilTerminated, Rc);
    for Retry := 1 to 24 do
    begin
      if not IsServiceRunning('{#MyServiceName}') then
        Break;
      Sleep(250);
    end;
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM Mechrevo.Service.exe', '', SW_HIDE, ewWaitUntilTerminated, Rc);
    Sleep(200);

    if DeleteService then
    begin
      Exec(ExpandConstant('{sys}\sc.exe'), 'delete {#MyServiceName}', '', SW_HIDE, ewWaitUntilTerminated, Rc);
      Sleep(400);
    end;
  end;

  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM Mechrevo.Console.exe', '', SW_HIDE, ewWaitUntilTerminated, Rc);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM Mechrevo.TrayOsd.exe', '', SW_HIDE, ewWaitUntilTerminated, Rc);
  Sleep(350);
end;

function RunExistingUninstallerForReinstall(): Boolean;
var
  Rc: Integer;
begin
  Result := False;
  if (GExistingUninstallCmd = '') or (not FileExists(GExistingUninstallCmd)) then
  begin
    Result := True;
    Exit;
  end;

  StopRunningConsoleComponents(False);

  if Exec(GExistingUninstallCmd, '/SILENT /NORESTART /MECHREVO_REINSTALL=1', '', SW_SHOW, ewWaitUntilTerminated, Rc) then
  begin
    if Rc = 0 then
    begin
      GDidReinstallCleanup := True;
      Sleep(500);
      Result := True;
      Exit;
    end;
  end;

  MsgBox(
    '卸载现有旧版本失败（退出码：' + IntToStr(Rc) + '），已中止安装以保护当前环境。' + #13#10 +
    '您也可以先在 Windows「应用和功能」中手动卸载后再重新运行本安装程序。',
    mbError, MB_OK);
end;

function InitializeSetup(): Boolean;
var
  SvcPath: String;
  SvcStartMode: Cardinal;
  ReinstallReason: String;
  PromptText: String;
  Answer: Integer;
begin
  Result := True;
  GCleanLegacyService := False;
  GDidReinstallCleanup := False;
  GTakeoverFailed := False;

  GWasTrayRunning := IsProcessRunning('Mechrevo.TrayOsd.exe');
  GWasAutoStartEnabled := RegValueExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'MechrevoTrayOsd');
  GWasServiceInstalled := QueryExistingServiceImagePath(SvcPath);
  if GWasServiceInstalled and RegQueryDWordValue(HKLM64, 'SYSTEM\CurrentControlSet\Services\{#MyServiceName}', 'Start', SvcStartMode) then
  begin
    // Respect explicit in-app AutoStart=OFF (service switched to Manual=3) even if Run key lingered
    if SvcStartMode <> 2 then
      GWasAutoStartEnabled := False;
  end;
  GWasServiceRunning := GWasServiceInstalled and IsServiceRunning('{#MyServiceName}');

  if ReadExistingInstallation() then
  begin
    ReinstallReason := '';

    if (GExistingVersion <> '') and (CompareSemVer('{#MyAppVersion}', GExistingVersion) < 0) then
    begin
      ReinstallReason :=
        '当前电脑已安装更新版本（v' + GExistingVersion + '），本次安装 v{#MyAppVersion} 属于版本降级，需先卸载现有版本。';
    end
    else if (GExistingVersion <> '') and (CompareSemVer(GExistingVersion, '{#MinInPlaceUpgradeVersion}') < 0) then
    begin
      ReinstallReason :=
        '当前已安装版本（v' + GExistingVersion + '）低于可直接覆盖的最低兼容版本（v{#MinInPlaceUpgradeVersion}），需先卸载旧版后再安装新版。';
    end
    else if (GExistingSchema <> '') and (GExistingSchema <> '{#MyInstallSchema}') then
    begin
      ReinstallReason :=
        '新版本的组件结构已升级（架构代际 ' + GExistingSchema + ' -> {#MyInstallSchema}），需先卸载旧版程序后再安装。';
    end;

    if ReinstallReason <> '' then
    begin
      PromptText :=
        '检测到本机已安装 {#MyAppName}' + ' (v' + GExistingVersion + ')。' + #13#10#13#10 +
        ReinstallReason + #13#10#13#10 +
        '卸载重装仅移除旧版程序文件与服务注册，您的个人配置、风扇曲线与应用绑定规则（%ProgramData%\MechrevoConsole）将被完整保留。' + #13#10#13#10 +
        '是否立即卸载旧版并继续安装 v{#MyAppVersion}？' + #13#10 +
        '（点击“否”将取消本次安装，不会修改当前系统）';

      // Plain MsgBox is intentionally shown even under /SILENT so the user can always cancel uninstall-reinstall
      Answer := MsgBox(PromptText, mbConfirmation, MB_YESNO or MB_DEFBUTTON2);
      if Answer <> IDYES then
      begin
        Result := False;
        Exit;
      end;

      if not RunExistingUninstallerForReinstall() then
      begin
        Result := False;
        Exit;
      end;
    end;
  end
  else if GWasServiceInstalled then
  begin
    PromptText :=
      '检测到本机已存在由便携目录或脚本注册的旧版硬件服务：' + #13#10 +
      SvcPath + #13#10#13#10 +
      '为避免新旧版本的服务与托盘守护发生冲突，安装前需要先停止并清理旧版服务注册（您的个人配置将被完整保留，原目录文件不会被删除）。' + #13#10#13#10 +
      '是否清理旧版服务并继续安装 v{#MyAppVersion}？' + #13#10 +
      '（点击“否”将取消本次安装）';

    Answer := MsgBox(PromptText, mbConfirmation, MB_YESNO or MB_DEFBUTTON2);
    if Answer <> IDYES then
    begin
      Result := False;
      Exit;
    end;

    GCleanLegacyService := True;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  OldDir, NewDir, PromptText: String;
  Answer: Integer;
begin
  Result := True;

  if (CurPageID = wpSelectDir) and GExistingInstalled and (not GDidReinstallCleanup) and (GExistingInstallDir <> '') then
  begin
    OldDir := NormalizeDir(GExistingInstallDir);
    NewDir := NormalizeDir(WizardDirValue);

    if (OldDir <> '') and (NewDir <> '') and (OldDir <> NewDir) then
    begin
      PromptText :=
        '您更改了安装路径：' + #13#10 +
        '原目录：' + GExistingInstallDir + #13#10 +
        '新目录：' + WizardDirValue + #13#10#13#10 +
        '为避免电脑中残留双份安装与硬件服务路径冲突，需要先卸载原目录中的旧版本，再安装到新路径（您的个人配置仍将被完整保留）。' + #13#10#13#10 +
        '是否先卸载原目录旧版并继续安装？点击“否”可取消或改回原目录。';

      Answer := MsgBox(PromptText, mbConfirmation, MB_YESNO or MB_DEFBUTTON2);
      if Answer <> IDYES then
      begin
        Result := False;
        Exit;
      end;

      if not RunExistingUninstallerForReinstall() then
      begin
        Result := False;
        Exit;
      end;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  // Only stop running processes & service AFTER all user confirmations have succeeded
  StopRunningConsoleComponents(GCleanLegacyService);
  if GCleanLegacyService then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'MechrevoTrayOsd');
end;

function ShouldRunTakeoverScript(): Boolean;
begin
  Result := WizardIsTaskSelected('takeover') or GWasServiceInstalled or GWasServiceRunning;
end;

function ShouldLaunchTrayAfterInstall(): Boolean;
begin
  Result := (not GTakeoverFailed) and (GWasTrayRunning or ShouldRunTakeoverScript());
end;

function ShouldOfferLaunchConsoleAfterInstall(): Boolean;
begin
  Result := not GTakeoverFailed;
end;

function ShouldAutoLaunchConsoleAfterInstall(): Boolean;
begin
  Result := (not GTakeoverFailed) and IsAutoUpdateMode();
end;

function IsTakeoverRollbackVerifiedReceipt(const ReceiptPath: String): Boolean;
var
  RawText: AnsiString;
begin
  Result := False;
  if not FileExists(ReceiptPath) then
    Exit;
  if LoadStringFromFile(ReceiptPath, RawText) then
    Result := Trim(String(RawText)) = 'ROLLBACK_VERIFIED';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  PsScript: String;
  Args: String;
  RegAutoStartFlag: String;
  TakeoverLog: String;
  RollbackReceipt: String;
  RollbackVerified: Boolean;
  ExecOk: Boolean;
  Rc: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    if ShouldRunTakeoverScript() then
    begin
      WizardForm.StatusLabel.Caption := ExpandConstant('{cm:StatusConfiguringService}');
      PsScript := ExpandConstant('{app}\tools\Install-Takeover.ps1');
      if FileExists(PsScript) then
      begin
        // Preserve existing autostart preference during upgrades; enable by default on fresh takeover install
        if (GExistingInstalled or GWasServiceInstalled) and (not GWasAutoStartEnabled) then
          RegAutoStartFlag := '0'
        else
          RegAutoStartFlag := '1';

        // Clear any stale rollback receipt before invoking Install-Takeover.ps1
        RollbackReceipt := ExpandConstant('{commonappdata}\MechrevoConsole\logs\takeover-rollback-status.txt');
        DeleteFile(RollbackReceipt);

        // LaunchTrayNow=0 here because TrayOsd is launched via [Run] with runasoriginaluser (non-elevated Session 1)
        Args := '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + PsScript +
                '" -PauseOriginalGcuBridge 1 -DisableLegacyStartupTask 1 -RegisterTrayAutoStart ' + RegAutoStartFlag + ' -LaunchTrayNow 0';
        Rc := -1;
        ExecOk := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Args, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Rc);
        if (not ExecOk) or (Rc <> 0) then
        begin
          GTakeoverFailed := True;
          TakeoverLog := ExpandConstant('{commonappdata}\MechrevoConsole\logs\takeover.log');
          // Generic PowerShell exit code 1 is NEVER treated as verified rollback; require dedicated exit code 42 + fresh receipt!
          RollbackVerified := ExecOk and (Rc = 42) and IsTakeoverRollbackVerifiedReceipt(RollbackReceipt);
          Log('Install-Takeover.ps1 failed: ExecOk=' + IntToStr(Ord(ExecOk)) + ', ExitCode=' + IntToStr(Rc) + ', RollbackVerified=' + IntToStr(Ord(RollbackVerified)));
          if not WizardSilent() then
          begin
            if RollbackVerified then
            begin
              MsgBox(
                '独立硬件服务接管配置未能完成（回滚已核验，退出码：' + IntToStr(Rc) + '）。' + #13#10#13#10 +
                '安装脚本已自动回滚并核验原厂后台服务已恢复至可用状态，本次将不会自动启动本软件或托盘以免再次抢占原厂。详情请查看日志：' + #13#10 +
                TakeoverLog + #13#10#13#10 +
                '程序文件已完成更新，如需重试接管可在稍后手动启动控制台前往「我的设备」操作。',
                mbError, MB_OK);
            end
            else
            begin
              MsgBox(
                '独立硬件服务接管配置未能完成，原厂服务恢复未确认（退出码：' + IntToStr(Rc) + '）。' + #13#10#13#10 +
                '本次将不会自动启动本软件或托盘；原厂后台服务可能尚未完全恢复，请检查日志并在需要时以管理员身份运行安装目录下的 tools\Restore-OriginalConsole.ps1：' + #13#10 +
                TakeoverLog,
                mbError, MB_OK);
            end;
          end;
        end;
      end
      else
      begin
        GTakeoverFailed := True;
      end;
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RestoreScript: String;
  DataDir: String;
  Rc: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    if IsReinstallUninstall() then
    begin
      // Called internally by Uninstall-Reinstall: clean old service & processes only; do NOT touch OEM or user config
      StopRunningConsoleComponents(True);
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'MechrevoTrayOsd');
    end
    else
    begin
      // Voluntary full uninstall from Windows Settings: stop our app & restore OEM control center cleanly
      Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM Mechrevo.Console.exe', '', SW_HIDE, ewWaitUntilTerminated, Rc);
      Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM Mechrevo.TrayOsd.exe', '', SW_HIDE, ewWaitUntilTerminated, Rc);
      Sleep(300);

      RestoreScript := ExpandConstant('{app}\tools\Restore-OriginalConsole.ps1');
      if FileExists(RestoreScript) then
      begin
        Exec(
          ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
          '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + RestoreScript + '"',
          ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Rc);
      end
      else
      begin
        StopRunningConsoleComponents(True);
        RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'MechrevoTrayOsd');
      end;
    end;
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    if (not IsReinstallUninstall()) and (not UninstallSilent) then
    begin
      DataDir := ExpandConstant('{commonappdata}\MechrevoConsole');
      if DirExists(DataDir) then
      begin
        if MsgBox(
          '机械革命控制台已卸载，原厂硬件服务已自动还原。' + #13#10#13#10 +
          '是否同时删除个人配置、自定义风扇曲线、应用绑定规则与运行日志？' + #13#10 +
          '目录：' + DataDir + #13#10#13#10 +
          '（建议点击“否”保留配置，便于日后重装自动恢复）',
          mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        begin
          DelTree(DataDir, True, True, True);
        end;
      end;
    end;
  end;
end;
