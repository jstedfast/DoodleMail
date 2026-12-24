; SPDX-License-Identifier: GPL-3.0-only
#define PublishDir "..\..\artifacts\win-x64"
#define VersionFile FileOpen(PublishDir + "\VERSION")
#define AppVersionString FileRead(VersionFile)
#expr FileClose(VersionFile)

[Setup]
AppId=DoodleMail
AppName=Doodle Mail
AppVersion={#AppVersionString}
AppPublisher=Doodle Mail
DefaultDirName={localappdata}\Programs\DoodleMail
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
DisableProgramGroupPage=yes
SetupIconFile=..\..\src\DoodleMail.Desktop\Assets\Icons\DoodleMail.ico
UninstallDisplayIcon={app}\DoodleMail.Desktop.exe
OutputDir=..\..\artifacts
OutputBaseFilename=DoodleMail-win-x64
Compression=lzma2
SolidCompression=yes

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[InstallDelete]
Type: files; Name: "{userprograms}\DoodleMail.lnk"

[Icons]
Name: "{userprograms}\Doodle Mail"; Filename: "{app}\DoodleMail.Desktop.exe"

[Run]
Filename: "https://developer.microsoft.com/microsoft-edge/webview2/"; Description: "Download the required Microsoft Edge WebView2 Runtime"; Flags: shellexec postinstall skipifsilent; Check: not HasWebView2
Filename: "{app}\DoodleMail.Desktop.exe"; Description: "Launch Doodle Mail"; Flags: nowait postinstall skipifsilent; Check: HasWebView2

[Code]
function HasWebView2: Boolean;
var
  Version: String;
  Key: String;
begin
  Key := 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  Result := (RegQueryStringValue(HKLM32, Key, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0')) or
            (RegQueryStringValue(HKCU, Key, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0'));
end;
