; OrbytideUI per-user installer (Inno Setup 6.3+).
;
; Build order:
;   dotnet publish prototype/NativeAssistantPrototype.csproj -c Release -o prototype/publish/fresh-build
;   powershell -File installer/build-installer.ps1
;
; The app is self-contained: no .NET install is needed. WebView2 Evergreen still has to be
; present, so ssInstall downloads the official bootstrapper when the registry check fails.
; If the download is blocked, the installer opens the download page instead of silently
; producing a broken app.

#define AppName "OrbytideUI"
#define AppVersion "0.1.0"
#define AppPublisher "The OrbytideUI authors"
#define AppExeName "OrbytideUI.exe"
#define SourceDir "..\prototype\publish\fresh-build"
#define Wv2Guid "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"

#ifexist SourceDir + "\" + AppExeName
#else
  #error "Published app not found. Run dotnet publish -c Release -o prototype/publish/fresh-build first."
#endif

[Setup]
AppId={{8E9A4D47-6B4C-4E31-9F12-7A0B5C3D8E21}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppSupportURL=https://github.com/MARK-minecraft/OrbytideUI
DefaultDirName={localappdata}\Programs\OrbytideUI
DefaultGroupName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName} {#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
ArchitecturesInstallIn64BitMode=x64compatible
AppMutex=Local\OrbytideUI.Instance
OutputDir=..\prototype\publish\installer
OutputBaseFilename=OrbytideUI-setup-{#AppVersion}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional icons:"

[Files]
; The published tree is copied as-is. webview2-profile is per-user state and must never be
; overwritten by an upgrade; launch logs now live under %LocalAppData%\OrbytideUI\logs.
Source: "{#SourceDir}\*"; DestDir: "{app}"; \
  Excludes: "webview2-profile\*,*.pdb,launch-*.log"; \
  Flags: ignoreversion recursesubdirs createallsubdirs

#ifexist SourceDir + "\singbox\sing-box.exe"
; Optional proxy stack: present in the normal package, skipped when W3-4's extension is removed.
Source: "{#SourceDir}\singbox\*"; DestDir: "{app}\singbox"; \
  Flags: ignoreversion recursesubdirs createallsubdirs
#endif

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; \
  Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Browser profile is disposable. Real user data stays in %LocalAppData%\OrbytideUI.
Type: filesandordirs; Name: "{app}\webview2-profile"
Type: filesandordirs; Name: "{app}\logs"
Type: filesandordirs; Name: "{app}\app-data"

[Code]
const
  Wv2SubKey1 = 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{#Wv2Guid}';
  Wv2SubKey2 = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{#Wv2Guid}';
  Wv2SubKey3 = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{#Wv2Guid}';
  Wv2DownloadUrl = 'https://go.microsoft.com/fwlink/p/?LinkId=2124703';

function HasWebView2Value(RootKey: Integer; const SubKey: String): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(RootKey, SubKey, 'pv', Version) and (Length(Version) > 0);
end;

function IsWebView2Installed(): Boolean;
begin
  Result :=
    HasWebView2Value(HKLM, Wv2SubKey1) or
    HasWebView2Value(HKLM, Wv2SubKey2) or
    HasWebView2Value(HKCU, Wv2SubKey3);
end;

procedure EnsureWebView2();
var
  InstallerPath: String;
  ExitCode: Integer;
begin
  if IsWebView2Installed() then
    Exit;

  InstallerPath := ExpandConstant('{tmp}\WebView2Evergreen.exe');
  try
    DownloadTemporaryFile(Wv2DownloadUrl, InstallerPath, '', nil);
    if Exec(InstallerPath, '/silent /install', '', SW_SHOW, ewWaitUntilTerminated, ExitCode) and
       (ExitCode = 0) and IsWebView2Installed() then
      Exit;
  except
    // Offline or blocked: fall through to the browser so the user can install it manually.
  end;

  ShellExec('open', Wv2DownloadUrl, '', '', SW_SHOW, ewNoWait, ExitCode);
  MsgBox(
    'WebView2 Runtime was not installed. The download page has been opened; ' +
    'install it and then start OrbytideUI again.',
    mbInformation, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // ssInstall runs after files are laid down but before icons and the final page.
  if CurStep = ssInstall then
    EnsureWebView2();
end;
