; FanPilot setup. Build with build.ps1, which publishes the app first and passes the version in.
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
; Where build.ps1 put the freshly built app (a temporary folder it deletes afterwards).
#ifndef AppBuildDir
  #define AppBuildDir "..\.build\app"
#endif
#define AppName "FanPilot"
#define AppExe "FanPilot.exe"

[Setup]
; Never change AppId: it's how Windows recognises an upgrade of the same app.
AppId={{8C3D7F2A-5E41-4B9C-9A57-1F0E6D2B4C31}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Varun Sharma
AppComments=Fan control for ASUS laptops
AppCopyright=Copyright © 2026 Varun Sharma
VersionInfoCompany=Varun Sharma
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup

; The service runs as SYSTEM from here, so it must be a folder only administrators can change: no folder choice.
DefaultDirName={autopf}\{#AppName}
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

WizardStyle=modern dark includetitlebar
WizardImageFile=wizard164.png,wizard246.png,wizard328.png
WizardSmallImageFile=small55.png,small82.png,small110.png
; Setup has its own icon (fan + install arrow) so it's never mistaken for the app.
SetupIconFile=setup.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}

; The only thing the build leaves behind: Release\FanPilot Setup <version>.exe
OutputDir=..\Release
OutputBaseFilename=FanPilot Setup {#AppVersion}
Compression=lzma2/ultra64
SolidCompression=yes

; Close a running FanPilot window before replacing it (the service is stopped in code).
CloseApplications=yes
RestartApplications=no
; "Start with Windows" is a per user setting, written for the user running Setup.
UsedUserAreasWarning=no

[Messages]
WelcomeLabel2=This will install [name/ver] on your laptop.%n%nFanPilot lets you set your own fan curve or a fixed fan speed for the CPU and GPU fans.%n%nIt adds a small background service, because ASUS's fan interface only accepts commands from the SYSTEM account. The fans only follow FanPilot while it's open and fan control is switched on; otherwise the laptop runs them as usual.
FinishedLabel=FanPilot is installed.%n%nOpen it from the Start menu. Fan control starts off each time; switch it on when you want your own fan setting.

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked
Name: "startup"; Description: "Start FanPilot with &Windows (opens in the tray)"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#AppBuildDir}\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "Fan control for ASUS laptops"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; \
  ValueData: """{app}\{#AppExe}"" --tray"; Tasks: startup; Flags: uninsdeletevalue
; Start with Windows can also be switched on in FanPilot's settings: remove it on uninstall either way.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#AppName}"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Parameters: "--install"; StatusMsg: "Setting up the fan control service…"; \
  Flags: runhidden waituntilterminated
Filename: "{app}\{#AppExe}"; Description: "Open FanPilot now"; Flags: nowait postinstall skipifsilent runasoriginaluser
; An update started from FanPilot runs Setup quietly with /RELAUNCH=1: open the new version when it's done.
Filename: "{app}\{#AppExe}"; Flags: nowait runasoriginaluser; Check: RelaunchAfterUpdate

[UninstallDelete]
; Settings and the service log.
Type: filesandordirs; Name: "{commonappdata}\{#AppName}"
; Window preferences (keep in tray) of the user who uninstalls.
Type: filesandordirs; Name: "{userappdata}\{#AppName}"

[Code]
function IsAsusLaptop(): Boolean;
var
  Maker: String;
begin
  Result := False;
  if RegQueryStringValue(HKLM, 'HARDWARE\DESCRIPTION\System\BIOS', 'SystemManufacturer', Maker) then
    Result := Pos('ASUS', Uppercase(Maker)) > 0;
end;

function RelaunchAfterUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:relaunch|0}') = '1';
end;

function HasMyAsus(): Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\ASUSSystemAnalysis');
end;

function InitializeSetup(): Boolean;
var
  Maker: String;
begin
  Result := True;
  if not IsAsusLaptop() then
  begin
    RegQueryStringValue(HKLM, 'HARDWARE\DESCRIPTION\System\BIOS', 'SystemManufacturer', Maker);
    Result := SuppressibleMsgBox(
      'FanPilot only works on ASUS laptops, and this one is made by ' + Maker + '.' + #13#10#13#10 +
      'It can be installed, but it won''t be able to control the fans. Install anyway?',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
  end
  else if not HasMyAsus() then
    SuppressibleMsgBox(
      'MyASUS doesn''t seem to be installed.' + #13#10#13#10 +
      'FanPilot needs MyASUS: its "ASUS System Analysis" service is what talks to the fans. ' +
      'You can install FanPilot now, but fan control will only work once MyASUS is installed from the Microsoft Store.',
      mbInformation, MB_OK, IDOK);
end;

// Upgrading: stop the running service so its file can be replaced ("net stop" waits until it has stopped,
// and stopping hands the fans back to the laptop).
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  Exec(ExpandConstant('{sys}\net.exe'), 'stop FanPilot', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    // Stop and remove the service first (it hands the fans back), then close any open window.
    Exec(ExpandConstant('{app}\{#AppExe}'), '--uninstall', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe} /F', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Sleep(500);
  end;
end;
