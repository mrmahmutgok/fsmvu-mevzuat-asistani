; FSMVU Ogrenci Isleri Mevzuat ve Prosedur Asistani — Single Self-Contained Windows 10/11 Setup
#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#define MyAppName "FSMVÜ Mevzuat Asistanı"
#define MyAppFullName "FSMVÜ Öğrenci İşleri Mevzuat ve Prosedür Asistanı"
#define MyAppPublisher "Fatih Sultan Mehmet Vakıf Üniversitesi — Öğrenci İşleri Direktörlüğü"
#define MyAppURL "https://ogrenci.fsm.edu.tr/"
#define MyAppExeName "FSMVU_Mevzuat_Asistani.exe"
#define PublishDir "..\bin\Release\net10.0-windows\win-x64\publish"
#define ProjectRoot "..\.."

[Setup]
AppId={{8E91D5A9-C084-4081-AF1F-65521589E8E1}
AppMutex=Local\FSMVU_Mevzuat_Asistani_SingleInstance_v2
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppFullName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppCopyright=© 2026 Fatih Sultan Mehmet Vakıf Üniversitesi — Mahmut GÖK (Öğrenci İşleri Büro Görevlisi · Dijitalleştirme ve Teknoloji Süreçleri)
VersionInfoCopyright=© 2026 FSMVÜ Öğrenci İşleri Direktörlüğü — Mahmut GÖK
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL=https://github.com/mrmahmutgok/fsmvu-mevzuat-asistani/releases/latest
DefaultDirName={autopf}\FSMVU Mevzuat Asistani
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#ProjectRoot}\Kurulum_Paketi
OutputBaseFilename=FSMVU_Mevzuat_Asistani_Kurulum_v{#MyAppVersion}
SetupIconFile=..\Assets\fsmvu.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppFullName}
WizardStyle=modern
WizardImageFile=wizard_sidebar.bmp
WizardSmallImageFile=wizard_small.bmp
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
CloseApplications=force
RestartApplications=no

[InstallDelete]
Type: files; Name: "{app}\*.pdb"
Type: files; Name: "{app}\Sources\09_YOK_Ust_Mevzuat\YOK_08_*"

[Languages]
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"

[Tasks]
Name: "desktopicon"; Description: "Masaüstüne kısayol simgesi oluştur"; GroupDescription: "Ek Kısayollar:"
Name: "startupicon"; Description: "Windows açıldığında sistem tepsisinde (görev çubuğunda) hazır başlat"; GroupDescription: "Başlangıç Seçenekleri:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#ProjectRoot}\01_NotDefteri_Kaynaklari\*"; DestDir: "{app}\Sources"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifdef OfflineWebView2
Source: "prereqs\MicrosoftEdgeWebView2RuntimeInstallerX64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsWebView2Runtime
#else
Source: "prereqs\MicrosoftEdgeWebview2Setup.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsWebView2Runtime
#endif

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\fsmvu.ico"; AppUserModelID: "FSMVU.OgrenciIsleri.MevzuatAsistani.1"
Name: "{group}\{#MyAppName} Kaldır"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\fsmvu.ico"; AppUserModelID: "FSMVU.OgrenciIsleri.MevzuatAsistani.1"; Tasks: desktopicon
Name: "{userstartup}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--tray"; IconFilename: "{app}\Assets\fsmvu.ico"; Tasks: startupicon

[Run]
#ifdef OfflineWebView2
Filename: "{tmp}\MicrosoftEdgeWebView2RuntimeInstallerX64.exe"; Parameters: "/silent /install"; StatusMsg: "Microsoft Edge WebView2 (çevrimdışı) bileşeni kuruluyor..."; Flags: waituntilterminated runhidden; Check: NeedsWebView2Runtime
#else
Filename: "{tmp}\MicrosoftEdgeWebview2Setup.exe"; Parameters: "/silent /install"; StatusMsg: "Microsoft Edge WebView2 bileşeni kuruluyor..."; Flags: waituntilterminated runhidden; Check: NeedsWebView2Runtime
#endif
; Interactive install launch checkbox
Filename: "{app}\{#MyAppExeName}"; Description: "{#MyAppName} uygulamasını şimdi başlat"; Flags: nowait postinstall skipifsilent
; Silent auto-update automatic relaunch (only when /RELAUNCH=1 is passed by UpdateService)
Filename: "{app}\{#MyAppExeName}"; Flags: nowait skipifnotsilent; Check: ShouldAutoRelaunch

[Code]
function IsWebView2Installed(): Boolean;
var
  Ver: String;
begin
  Result := False;
  if RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) then
    Result := (Ver <> '') and (Ver <> '0.0.0.0');
  if not Result then
    if RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) then
      Result := (Ver <> '') and (Ver <> '0.0.0.0');
  if not Result then
    if RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) then
      Result := (Ver <> '') and (Ver <> '0.0.0.0');
end;

function NeedsWebView2Runtime(): Boolean;
begin
  Result := not IsWebView2Installed();
end;

function CmdLineHasSwitch(const Name: String): Boolean;
var
  I: Integer;
  P, Target1, Target2: String;
begin
  Result := False;
  Target1 := '/' + Uppercase(Name);
  Target2 := '-' + Uppercase(Name);
  for I := 1 to ParamCount do
  begin
    P := Uppercase(ParamStr(I));
    if (P = Target1) or (P = Target2) or (Pos(Target1 + '=', P) = 1) or (Pos(Target2 + '=', P) = 1) then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function ShouldAutoRelaunch(): Boolean;
begin
  Result := CmdLineHasSwitch('AUTOUPDATE') or (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;
