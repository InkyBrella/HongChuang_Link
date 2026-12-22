#ifndef AppVersion
  #define AppVersion "0.1.0-beta.2"
#endif

#ifndef PublishDir
  #define PublishDir "..\..\artifacts\publish\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\artifacts\release"
#endif

#define MyAppName "鸿窗互联"
#define MyAppExeName "HongChuangLink.App.exe"
#define MyAppPublisher "HongChuang-Link"
#define MyAppURL "https://github.com/InkyBrella/HongChuang_Link"
#define MyAppAumid "HongChuangLink"

[Setup]
AppId={{8E74A5C2-4F91-4B3D-9A2E-6C1D8F05B3E1}
AppName={#MyAppName}
AppVersion={#AppVersion}
AppVerName={#MyAppName} {#AppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\HongChuangLink
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
LicenseFile=..\..\LICENSE
PrivilegesRequired=admin
#if VER >= EncodeVer(6,3,0,0)
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#else
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
#endif
MinVersion=10.0.19041
SetupIconFile=..\HongChuangLink.App\Assets\app_icon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
OutputDir={#OutputDir}
OutputBaseFilename=HongChuangLink-Setup-{#AppVersion}-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "default"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut (创建桌面快捷方式)"; GroupDescription: "Additional shortcuts:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; AppUserModelID: "{#MyAppAumid}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; AppUserModelID: "{#MyAppAumid}"

[Registry]
Root: HKLM; Subkey: "Software\Classes\AppUserModelId\{#MyAppAumid}"; ValueType: string; ValueName: "DisplayName"; ValueData: "{#MyAppName}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\AppUserModelId\{#MyAppAumid}"; ValueType: expandsz; ValueName: "IconUri"; ValueData: "{app}\Assets\app_icon.png"; Flags: uninsdeletekey

[Run]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""HongChuangLink"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""HongChuangLink-TCP"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""HongChuangLink-UDP"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""HongChuangLink-TCP"" dir=in action=allow protocol=TCP localport=8443-8460 program=""{app}\{#MyAppExeName}"" enable=yes profile=private,domain description=""HongChuang-Link LAN HTTPS/WSS (8443-8460)"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""HongChuangLink-UDP"" dir=in action=allow protocol=UDP localport=45876 program=""{app}\{#MyAppExeName}"" enable=yes profile=private,domain description=""HongChuang-Link LAN Discovery (UDP 45876)"""; Flags: runhidden
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""HongChuangLink"""; Flags: runhidden; RunOnceId: "RemoveHongChuangLinkFirewallRuleLegacy"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""HongChuangLink-TCP"""; Flags: runhidden; RunOnceId: "RemoveHongChuangLinkFirewallRuleTcp"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""HongChuangLink-UDP"""; Flags: runhidden; RunOnceId: "RemoveHongChuangLinkFirewallRuleUdp"

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    DataDir := ExpandConstant('{localappdata}\HongChuangLink');
    // Note: under PrivilegesRequired=admin, {localappdata} refers to the elevated account running the uninstaller.
    if DirExists(DataDir) then
    begin
      if MsgBox('Remove local settings, pairing state, and logs in ' + DataDir + '?' + #13#10 +
                '(Note: if upgrading, select No to keep paired devices and identity. Hardware TPM/CNG root keys must be removed explicitly if permanently retiring this PC.)',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        if not DelTree(DataDir, True, True, True) then
        begin
          MsgBox('Some files in ' + DataDir + ' could not be removed (they may still be in use). Please delete them manually after closing the app.',
                 mbInformation, MB_OK);
        end;
      end;
    end;
  end;
end;
