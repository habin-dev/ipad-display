; iPad Display - one-click installer (Inno Setup 6).
; Built by CI (.github/workflows/ci.yml) or locally with scripts\build-installer.ps1:
;   iscc /DAppVersion=0.3.0 /DStage=<folder> /DOutputDir=<folder> installer\IpadDisplay.iss
; <Stage> holds IpadDisplay.exe, ffmpeg.exe, driver\ (MttVDD.inf/.cat/.dll, vdd_settings.xml) and licenses\.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef NumericVersion
  #define NumericVersion "0.0.0"
#endif
#ifndef Stage
  #define Stage "..\dist\installer"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{8C1F4E2A-5B7D-4C39-9E61-2A7F0D3B9C45}
AppName=iPad Display
AppVersion={#AppVersion}
AppVerName=iPad Display {#AppVersion}
AppPublisher=iPad Display contributors
AppCopyright=Copyright (c) 2026 habin-dev and iPad Display contributors (MIT)
AppPublisherURL=https://github.com/habin-dev/ipad-display
AppSupportURL=https://github.com/habin-dev/ipad-display/issues
DefaultDirName={autopf}\iPad Display
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#OutputDir}
OutputBaseFilename=IpadDisplaySetup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\IpadDisplay.exe
UninstallDisplayName=iPad Display
VersionInfoVersion={#NumericVersion}
SetupLogging=yes
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage

[Languages]
; InfoBeforeFile: privacy policy and the list of system changes, shown before anything is installed.
Name: "ko"; MessagesFile: "compiler:Languages\Korean.isl"; InfoBeforeFile: "PRIVACY-ko.txt"
Name: "en"; MessagesFile: "compiler:Default.isl"; InfoBeforeFile: "PRIVACY-en.txt"

[CustomMessages]
ko.TaskVdd=가상 모니터 드라이버 설치 (iPad를 화면 확장용 모니터로 사용, 권장)
en.TaskVdd=Install the virtual display driver (use the iPad as an extra monitor, recommended)
ko.TaskVddGroup=iPad 화면:
en.TaskVddGroup=iPad screen:
ko.InstallingDriver=가상 모니터 드라이버를 설치하는 중...
en.InstallingDriver=Installing the virtual display driver...
ko.DriverFailed=가상 모니터 드라이버를 설치하지 못했습니다 (코드 %1).%n%niPad Display는 주 모니터 미러링으로 동작합니다. 자세한 내용: %2
en.DriverFailed=The virtual display driver could not be installed (code %1).%n%niPad Display will mirror the main monitor instead. Details: %2
ko.DeleteData=설정, 인증서, 허용한 iPad 목록도 삭제할까요?%n%n(다시 설치할 때 iPad 설정을 처음부터 다시 해야 합니다.)
en.DeleteData=Also delete the settings, certificates and the list of allowed iPads?%n%n(After a reinstall the iPad has to be set up again.)

ko.TaskUpdates=새 버전 자동 확인 (하루 한 번 GitHub에 문의, 자세한 내용은 앞의 개인정보 안내)
en.TaskUpdates=Check for new versions automatically (asks GitHub once a day, see the privacy notice before)
ko.TaskUpdatesGroup=인터넷 통신:
en.TaskUpdatesGroup=Internet access:

[Tasks]
Name: "vdd"; Description: "{cm:TaskVdd}"; GroupDescription: "{cm:TaskVddGroup}"
Name: "updatecheck"; Description: "{cm:TaskUpdates}"; GroupDescription: "{cm:TaskUpdatesGroup}"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#Stage}\IpadDisplay.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\ffmpeg.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\driver\*"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "{#Stage}\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\iPad Display"; Filename: "{app}\IpadDisplay.exe"
Name: "{autodesktop}\iPad Display"; Filename: "{app}\IpadDisplay.exe"; Tasks: desktopicon

[Registry]
; The app copies this choice into each user's settings once per install run (stamp changes every run).
Root: HKLM; Subkey: "SOFTWARE\IpadDisplay"; ValueType: dword; ValueName: "CheckForUpdates"; ValueData: 1; Tasks: updatecheck; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\IpadDisplay"; ValueType: dword; ValueName: "CheckForUpdates"; ValueData: 0; Tasks: not updatecheck; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\IpadDisplay"; ValueType: string; ValueName: "CheckForUpdatesSetAt"; ValueData: "{code:InstallStamp}"; Flags: uninsdeletevalue uninsdeletekeyifempty
; "Start with Windows" is written by the app itself (settings window); only make sure it goes away.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "IpadDisplay"; Flags: uninsdeletevalue dontcreatekey

[Run]
; Firewall: the iPad must reach the host on every network profile (a USB-C cable shows up as "Public").
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""iPad Display"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""iPad Display"" dir=in action=allow program=""{app}\IpadDisplay.exe"" protocol=TCP profile=any"; Flags: runhidden
Filename: "{app}\IpadDisplay.exe"; Description: "{cm:LaunchProgram,iPad Display}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/im IpadDisplay.exe /f"; Flags: runhidden; RunOnceId: "StopApp"
Filename: "{app}\IpadDisplay.exe"; Parameters: "--uninstall-driver"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveDriver"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""iPad Display"""; Flags: runhidden; RunOnceId: "Firewall"

[UninstallDelete]
Type: filesandordirs; Name: "{commonappdata}\IpadDisplay"

[Code]
var
  DriverNeedsRestart: Boolean;
  Stamp: String;

function InstallStamp(Param: String): String;
begin
  if Stamp = '' then
    Stamp := GetDateTimeString('yyyymmddhhnnss', #0, #0);
  Result := Stamp;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  { An update: stop the running tray app so its files can be replaced (ffmpeg children die with it). }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/im IpadDisplay.exe /f', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('vdd') then
  begin
    WizardForm.StatusLabel.Caption := CustomMessage('InstallingDriver');
    if not Exec(ExpandConstant('{app}\IpadDisplay.exe'), '--install-driver', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      SuppressibleMsgBox(FmtMessage(CustomMessage('DriverFailed'), [SysErrorMessage(Code), ExpandConstant('{commonappdata}\IpadDisplay\driver.log')]), mbError, MB_OK, IDOK)
    else if Code = 3010 then
      DriverNeedsRestart := True
    else if Code <> 0 then
      SuppressibleMsgBox(FmtMessage(CustomMessage('DriverFailed'), [IntToStr(Code), ExpandConstant('{commonappdata}\IpadDisplay\driver.log')]), mbError, MB_OK, IDOK);
  end;
end;

function NeedRestart(): Boolean;
begin
  Result := DriverNeedsRestart;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and DirExists(ExpandConstant('{localappdata}\IpadDisplay')) then
    if SuppressibleMsgBox(CustomMessage('DeleteData'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(ExpandConstant('{localappdata}\IpadDisplay'), True, True, True);
end;
