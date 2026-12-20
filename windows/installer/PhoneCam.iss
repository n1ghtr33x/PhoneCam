; Установщик PhoneCam. Перед сборкой:
;   msbuild windows\Native.proj
;   dotnet publish windows\Studio -c Release --self-contained -o windows\publish
;   ISCC.exe windows\installer\PhoneCam.iss

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#define Publish "..\publish"
#define Native "..\bin"

[Setup]
AppId={{6A2C5B0E-8C7B-4C39-9E7D-3E0B7A1F5D42}
AppName=PhoneCam
AppVersion={#AppVersion}
AppPublisher=PhoneCam
DefaultDirName={autopf}\PhoneCam
DefaultGroupName=PhoneCam
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; COM DLL регистрируются в HKLM, а служба Camera Frame Server читает их из Program Files.
PrivilegesRequired=admin
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=PhoneCam-setup
SetupIconFile=..\Studio\phonecam.ico
UninstallDisplayIcon={app}\PhoneCamStudio.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
ru.DirectShow=Камера DirectShow для старых программ (на Windows 11 обычно не нужна)
en.DirectShow=DirectShow camera for older apps (usually not needed on Windows 11)

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "directshow"; Description: "{cm:DirectShow}"; Flags: unchecked; Check: IsWindows11

[Files]
Source: "{#Publish}\*"; DestDir: "{app}"; Excludes: "PhoneCamMF.dll,*.pdb"; Flags: recursesubdirs ignoreversion
; Windows 11: камера Media Foundation.
Source: "{#Native}\x64\Release\PhoneCamMF.dll"; DestDir: "{app}"; Flags: ignoreversion regserver uninsrestartdelete restartreplace; Check: IsWindows11
; Windows 10 и старые программы: фильтр DirectShow в обеих разрядностях.
Source: "{#Native}\x64\Release\PhoneCamDS.dll"; DestDir: "{app}"; Flags: ignoreversion regserver uninsrestartdelete restartreplace; Check: UseDirectShow
Source: "{#Native}\Win32\Release\PhoneCamDS.dll"; DestDir: "{app}\x86"; Flags: ignoreversion regserver 32bit uninsrestartdelete restartreplace; Check: UseDirectShow

[Icons]
Name: "{group}\PhoneCam"; Filename: "{app}\PhoneCamStudio.exe"
Name: "{autodesktop}\PhoneCam"; Filename: "{app}\PhoneCamStudio.exe"; Tasks: desktopicon

[Run]
; Камера создаётся для текущего пользователя, поэтому студию запускает он, а не администратор.
Filename: "{app}\PhoneCamStudio.exe"; Description: "{cm:LaunchProgram,PhoneCam}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{app}\PhoneCamStudio.exe"; Parameters: "--unregister-camera"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveCamera"

[UninstallDelete]
Type: filesandordirs; Name: "{commonappdata}\PhoneCam"

[Code]
function IsWindows11: Boolean;
var
  Version: TWindowsVersion;
begin
  GetWindowsVersionEx(Version);
  Result := Version.Build >= 22000;
end;

function UseDirectShow: Boolean;
begin
  Result := (not IsWindows11) or WizardIsTaskSelected('directshow');
end;

// DLL держат запущенные программы и служба камеры. Службу Windows сама поднимет при следующем обращении.
procedure StopFrameServer;
var
  Code: Integer;
begin
  Exec(ExpandConstant('{sys}\net.exe'), 'stop FrameServerMonitor /y', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Exec(ExpandConstant('{sys}\net.exe'), 'stop FrameServer /y', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if FileExists(ExpandConstant('{app}\PhoneCamMF.dll')) then
    StopFrameServer;
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    StopFrameServer;
end;
