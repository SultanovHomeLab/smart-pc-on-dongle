; Home Lab Smart PC Windows agent — Inno Setup 6 script (RU/EN, auto language detection).
; v0.5.0 (rebranding): brand/manufacturer "Home Lab", device "Smart PC On Dongle", program "Smart PC"
; (exe SmartPC.exe, service SmartPC, C:\Program Files\Smart PC, C:\ProgramData\SmartPC, pipe SmartPC.Agent.v1).
; v0.5.0 is a CLEAN INSTALL under a new AppId: the old AlicePC 0.4.x (different exe/service/dirs/pipe) is not
; migrated, stopped or removed by this setup; the user deletes it separately if it is still present (the user
; removed 0.4.2 before 0.5.0; migration was explicitly dropped at 19:22). %ProgramData%\SmartPC is created from
; scratch (the service creates config.json and hardens the ACL on first start), unless /KEEPDATA keeps it on uninstall.
;
; Build: tools\innosetup\ISCC.exe /DAppVersion=<version> installer\AlicePC.iss
; (agent\build.ps1 always passes /DAppVersion from agent\VERSION; the default below is only a fallback for a
; manual ISCC run and is kept in sync with agent\VERSION.)
; The setup is self-contained/offline: it bundles the single-file self-contained SmartPC.exe (win-x64).

#ifndef AppVersion
#define AppVersion "0.7.11"
#endif

#define AppName "Smart PC"
#define AppPublisher "Home Lab"
#define AppExeName "SmartPC.exe"
#define AppServiceName "SmartPC"
; Data directory name under %ProgramData% (and %LOCALAPPDATA% fallback): NO space — "SmartPC", as used by
; AppPaths.ProductDirectoryName in the service/tray. Do NOT use AppName ("Smart PC") for paths: that would be
; C:\ProgramData\Smart PC while the service uses C:\ProgramData\SmartPC (review M1).
#define AppDataDirName "SmartPC"
; NEW application GUID since 0.5.0 (the old AlicePC 0.4.x used {E3B1F0D2-6B4C-4E2F-9A61-3C7D8E5F2A19}). Do not
; change this GUID between Smart PC versions: in-place upgrades of 0.5.x rely on it (data in %ProgramData%\SmartPC
; is preserved by the upgrade marker below).
#define AppId "{{7B5E2C4A-9D3F-4A61-B0E8-2F6C1D9A4E73}"
#define UpgradeMarkerName ".upgrade-in-place"

[Setup]
AppId={#AppId}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppComments=Home Lab Smart PC: service, tray, settings, dongle protocol v2 (Smart PC On Dongle)
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}
VersionInfoTextVersion={#AppVersion}
VersionInfoDescription=Home Lab Smart PC Setup
VersionInfoCompany={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
OutputDir=..\..\output\agent_release
OutputBaseFilename=SmartPC-Setup-{#AppVersion}
SetupIconFile=..\src\AlicePC.App\Assets\alicepc.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName} {#AppVersion}
WizardStyle=modern
WizardImageFile=..\src\AlicePC.App\Assets\wizard-image.bmp
WizardSmallImageFile=..\src\AlicePC.App\Assets\wizard-small.bmp
Compression=lzma2/max
SolidCompression=yes
CloseApplications=no
RestartApplications=no
SetupLogging=yes
ShowLanguageDialog=auto
LanguageDetectionMethod=uilanguage
UsePreviousLanguage=no
AllowNoIcons=yes
; No code signing certificate yet: README explains the SmartScreen prompt.

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
english.ServiceInstallFailed=The Smart PC service could not be installed or started (code %1).%n%nCheck the log: %%ProgramData%%\SmartPC\logs\agent.log%nYou can also run manually: sc start SmartPC
russian.ServiceInstallFailed=Не удалось установить или запустить службу Smart PC (код %1).%n%nПроверьте журнал: %%ProgramData%%\SmartPC\logs\agent.log%nЗапустить вручную: sc start SmartPC
english.UninstallCannotStop=The Smart PC agent could not be removed cleanly. See the log in %%ProgramData%%\SmartPC\logs and remove the service manually: sc delete SmartPC
russian.UninstallCannotStop=Не удалось полностью удалить агент Smart PC. См. журнал в %%ProgramData%%\SmartPC\logs и удалите службу вручную: sc delete SmartPC

[Files]
Source: "..\artifacts\publish\win-x64\SmartPC.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; DestName: "README.md"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; DestName: "THIRD-PARTY-NOTICES.txt"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Parameters: "tray"; Comment: "{cm:LaunchProgram,{#AppName}}"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"

[Registry]
; Tray autostart for every user session (the service itself is started by the Service Control Manager).
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExeName}"" tray"; Flags: uninsdeletevalue

[Run]
; The service is installed/started in [Code] right after files are copied (CurStepChanged/ssPostInstall).
; Interactive install: the Finish page offers to start the tray as the original (non-elevated) user.
; Skipped in silent installs (skipifsilent): a silent install has no Finish page, so the tray is started from [Code]
; right after the service is installed (CurStepChanged/ssPostInstall, WizardSilent) — see the v0.7.6 comment there.
; Not started when the service installation failed (ShouldLaunchTray / ServiceInstallOk).
Filename: "{app}\{#AppExeName}"; Parameters: "tray"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: ShouldLaunchTray

[UninstallRun]
; Stop + delete the service first (uses the SCM directly; no sc.exe quoting)...
Filename: "{app}\{#AppExeName}"; Parameters: "service-uninstall"; WorkingDir: "{app}"; Flags: runhidden waituntilterminated; RunOnceId: "SmartPCRemoveService"
; ...then stop the tray (and any leftover agent process) so files are unlocked.
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#AppExeName}"; Flags: runhidden waituntilterminated; RunOnceId: "SmartPCKillProcesses"

[Code]
var
  ServiceInstallOk: Boolean;

function ShouldLaunchTray(): Boolean;
begin
  Result := ServiceInstallOk;
end;

procedure StopRunningAgent();
var
  ResultCode: Integer;
begin
  // Stop the SmartPC service gracefully first, then kill remaining agent processes (tray, and the service if it
  // did not stop in time) so the executable can be replaced during an in-place upgrade of 0.5.x.
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop {#AppServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(900);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Marker: string;
begin
  NeedsRestart := False;
  Result := '';
  StopRunningAgent();

  // In-place upgrade of Smart PC 0.5.x: Inno runs the old Smart PC uninstaller automatically. The marker tells that
  // uninstaller to keep %ProgramData%\SmartPC (the new setup deletes the marker when installation completes).
  // A clean install (no SmartPC data directory yet) needs no marker.
  if DirExists(ExpandConstant('{commonappdata}\{#AppDataDirName}')) then
  begin
    Marker := ExpandConstant('{commonappdata}\{#AppDataDirName}\{#UpgradeMarkerName}');
    SaveStringToFile(Marker, '1', False);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    ServiceInstallOk := False;
    // Install/start the Smart PC Windows service (auto start, LocalSystem, recovery = restart 5s/10s/30s).
    if (not Exec(ExpandConstant('{app}\{#AppExeName}'), 'service-install --start', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
      MsgBox(FmtMessage(CustomMessage('ServiceInstallFailed'), [IntToStr(ResultCode)]), mbError, MB_OK)
    else
      ServiceInstallOk := True;

    // v0.7.6: a silent install/upgrade (/VERYSILENT, /SILENT) has no Finish page, so the [Run] postinstall
    // entry above (skipifsilent) never starts the tray — after the 0.7.4→0.7.5 silent upgrade the tray stayed gone
    // until it was started by hand. Start it here, only after a successful install with the service running, as the
    // original (non-elevated) user (ExecAsOriginalUser: the pre-UAC credentials, the same mechanism as the
    // runasoriginaluser flag; if Setup was launched via "Run as administrator"/from an already-elevated process,
    // Windows gives no original-user token, so the tray starts in the current context instead — it still starts).
    // In an interactive install WizardSilent is False: the tray is started from the Finish page as before, and the
    // [Run] entry has skipifsilent, so exactly one of the two paths runs (the tray is single-instance anyway).
    if ServiceInstallOk and WizardSilent then
    begin
      if not ExecAsOriginalUser(ExpandConstant('{app}\{#AppExeName}'), 'tray', ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, ResultCode) then
        Log('Tray start after silent install failed (ExecAsOriginalUser returned False)');
    end;
  end;
  if CurStep = ssDone then
    DeleteFile(ExpandConstant('{commonappdata}\{#AppDataDirName}\{#UpgradeMarkerName}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // Remove the Smart PC settings and logs too ("uninstall everything") unless /KEEPDATA is passed. During an
    // in-place upgrade of Smart PC 0.5.x Inno runs this uninstaller automatically: the marker written by the new
    // setup keeps the data. The old AlicePC 0.4.x directories (if any) are not part of Smart PC and are never touched.
    if (Pos('/KEEPDATA', Uppercase(GetCmdTail)) = 0) and (not FileExists(ExpandConstant('{commonappdata}\{#AppDataDirName}\{#UpgradeMarkerName}'))) then
      DelTree(ExpandConstant('{commonappdata}\{#AppDataDirName}'), True, True, True);
  end;
end;
