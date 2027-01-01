; OpenRemote Modern 1-Click Windows Installer (Inno Setup 6)
; - Self-contained Full builds bundle ALL required .NET 10 runtimes (zero extra prerequisites)
; - Automatically configures Windows Firewall (TCP 9710 & UDP 9711, Private/Domain profiles)
; - Supports Fresh Install AND Smart Seamless Upgrade (auto-closes app & preserves settings)
; Pass /DArch=x64 or /DArch=x86 and optional /DSlimBuild to ISCC.exe

#define MyAppName "OpenRemote"
#define MyAppVersion "0.0.2"
#define MyAppPublisher "OpenRemote"
#define MyAppExeName "OpenRemote.exe"
#define MyAppId "{{D5516780-156F-4AE0-8A1D-DD4CE3815C1D}"
#define MyAppUrl "https://github.com/yeasir19/OpenRemote"

#ifndef Arch
  #define Arch "x64"
#endif

#ifdef SlimBuild
  #define SlimSuffix "-Slim"
#else
  #define SlimSuffix ""
#endif

#define AppSrcDir "..\publish\OpenRemote-" + Arch + SlimSuffix + "\*"
#define SetupOutputName "OpenRemote-Setup-" + Arch + SlimSuffix

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion} ({#Arch})
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppUrl}
AppSupportURL={#MyAppUrl}/issues
AppUpdatesURL={#MyAppUrl}/releases
UninstallDisplayName={#MyAppName} ({#Arch})
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Setup ({#Arch})
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableWelcomePage=no
DisableReadyPage=no
ChangesAssociations=no
PrivilegesRequired=admin
#if Arch == "x64"
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
LicenseFile=..\LICENSE
SetupIconFile=..\src\OpenRemote.Server\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
WizardStyle=modern
WizardSizePercent=115,115
WizardImageFile=wizard-banner.bmp
WizardSmallImageFile=wizard-small.bmp
WizardImageStretch=yes
OutputDir=..\dist
OutputBaseFilename={#SetupOutputName}
Compression=lzma2/ultra64
SolidCompression=yes
AlwaysRestart=no
CloseApplications=force
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel1=Welcome to {#MyAppName}
WelcomeLabel2=This will install {#MyAppName} v{#MyAppVersion} ({#Arch}) on your PC.%n%nEverything is built in — no extra .NET runtime installation required. Windows Firewall rules (Private & Domain networks only) will be configured automatically so your phone or browser can connect over your local network (Wi-Fi / LAN) right away.

[Tasks]
Name: "desktopicon"; Description: "Create a Desktop shortcut for OpenRemote"; GroupDescription: "Shortcuts:"; Check: not IsUpgrade

[InstallDelete]
; Clean app directory before copying so switching versions/variants never leaves stale DLLs
Type: filesandordirs; Name: "{app}\*"

[Files]
Source: "{#AppSrcDir}"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; Tasks: desktopicon

[Run]
; Always configure Windows Firewall automatically on fresh install, upgrade, and silent/WinGet install
Filename: "powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ""Get-NetFirewallRule -DisplayName 'OpenRemote TCP','OpenRemote Discovery UDP' -ErrorAction SilentlyContinue | Remove-NetFirewallRule; New-NetFirewallRule -DisplayName 'OpenRemote TCP' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 9710 -Profile Private,Domain -Program '{app}\{#MyAppExeName}' | Out-Null; New-NetFirewallRule -DisplayName 'OpenRemote Discovery UDP' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 9711 -Profile Private,Domain -Program '{app}\{#MyAppExeName}' | Out-Null"""; StatusMsg: "Allowing OpenRemote through Windows Firewall (Private/Domain)..."; Flags: runhidden waituntilterminated

; Interactive finish page launch checkbox
Filename: "{app}\{#MyAppExeName}"; Description: "Launch OpenRemote now"; Flags: nowait postinstall skipifsilent shellexec

; Silent auto-relaunch when invoked by in-app updater (/SILENT /LAUNCH=1)
Filename: "{app}\{#MyAppExeName}"; Flags: nowait shellexec; Check: ShouldSilentAutoLaunch

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/F /IM {#MyAppExeName}"; Flags: runhidden waituntilterminated; RunOnceId: "KillOpenRemote"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""OpenRemote"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteOpenRemoteStartupTask"
Filename: "reg.exe"; Parameters: "delete ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v ""OpenRemote"" /f"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteOpenRemoteLegacyRun"
Filename: "powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ""Get-NetFirewallRule -DisplayName 'OpenRemote TCP','OpenRemote Discovery UDP' -ErrorAction SilentlyContinue | Remove-NetFirewallRule"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveOpenRemoteFirewall"

[Code]
var
  UpgradeMode: Boolean;

function DetectExistingInstall(): Boolean;
var
  UninstallKey: String;
begin
  UninstallKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{D5516780-156F-4AE0-8A1D-DD4CE3815C1D}_is1';
  Result := RegKeyExists(HKLM, UninstallKey) or RegKeyExists(HKLM64, UninstallKey);
end;

#ifdef SlimBuild
function HasSharedFramework10(const FrameworkName: String): Boolean;
var
  FindRec: TFindRec;
  BasePath: String;
begin
  Result := False;
#if Arch == "x64"
  BasePath := ExpandConstant('{pf64}\dotnet\shared\' + FrameworkName);
#else
  BasePath := ExpandConstant('{pf32}\dotnet\shared\' + FrameworkName);
#endif
  if DirExists(BasePath) and FindFirst(BasePath + '\10.*', FindRec) then
  begin
    Result := True;
    FindClose(FindRec);
  end;
end;
#endif

function IsUpgrade(): Boolean;
begin
  Result := UpgradeMode;
end;

function ShouldSilentAutoLaunch(): Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:LAUNCH|0}') = '1');
end;

function InitializeSetup(): Boolean;
#ifdef SlimBuild
var
  ErrorCode: Integer;
#endif
begin
#ifdef SlimBuild
  if (not HasSharedFramework10('Microsoft.WindowsDesktop.App')) or
     (not HasSharedFramework10('Microsoft.AspNetCore.App')) then
  begin
    if MsgBox('OpenRemote Slim ({#Arch}) requires both:' + #13#10 +
              '  • Microsoft .NET 10 Desktop Runtime ({#Arch})' + #13#10 +
              '  • Microsoft ASP.NET Core 10 Runtime ({#Arch})' + #13#10 + #13#10 +
              'Open the official Microsoft download page now (or use the standalone OpenRemote-Setup-{#Arch}.exe)?',
              mbConfirmation, MB_YESNO) = IDYES then
    begin
      ShellExec('open', 'https://dotnet.microsoft.com/en-us/download/dotnet/10.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
    end;
    Result := False;
    Exit;
  end;
#endif
  UpgradeMode := DetectExistingInstall();
  Result := True;
end;

procedure InitializeWizard();
begin
  WizardForm.WelcomeLabel1.Font.Size := 13;
  WizardForm.WelcomeLabel1.Font.Style := [fsBold];
  if UpgradeMode then
  begin
    WizardForm.WelcomeLabel1.Caption := 'Update {#MyAppName} to v{#MyAppVersion}';
    WizardForm.WelcomeLabel2.Caption :=
      'An existing installation of OpenRemote was detected.' + #13#10 + #13#10 +
      'Setup will close any running OpenRemote window, update the app and Windows Firewall rules automatically, and keep all your settings, paired devices, and custom remotes intact.';
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  if UpgradeMode and ((PageID = wpSelectDir) or (PageID = wpSelectTasks)) then
    Result := True
  else
    Result := False;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  Exec('taskkill.exe', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);
end;

function AskShouldDeleteUserData(const DataDir: String): Boolean;
var
  Form: TSetupForm;
  TitleLbl: TNewStaticText;
  DescLbl: TNewStaticText;
  DeleteCheck: TNewCheckBox;
  OkBtn: TNewButton;
begin
  Result := False;
  Form := CreateCustomForm(ScaleX(440), ScaleY(190), False, True);
  try
    Form.Caption := 'OpenRemote — Saved Settings';
    Form.BorderStyle := bsDialog;
    Form.Position := poScreenCenter;

    TitleLbl := TNewStaticText.Create(Form);
    TitleLbl.Parent := Form;
    TitleLbl.Left := ScaleX(20);
    TitleLbl.Top := ScaleY(18);
    TitleLbl.Width := Form.ClientWidth - ScaleX(40);
    TitleLbl.Font.Style := [fsBold];
    TitleLbl.Caption := 'Keep your OpenRemote settings for next time?';

    DescLbl := TNewStaticText.Create(Form);
    DescLbl.Parent := Form;
    DescLbl.Left := ScaleX(20);
    DescLbl.Top := ScaleY(44);
    DescLbl.Width := Form.ClientWidth - ScaleX(40);
    DescLbl.Height := ScaleY(52);
    DescLbl.AutoSize := False;
    DescLbl.WordWrap := True;
    DescLbl.Caption :=
      'If you reinstall OpenRemote later, your settings, paired devices, and custom remotes will load back automatically.' + #13#10 +
      'Leave the box below unchecked to keep them.';

    DeleteCheck := TNewCheckBox.Create(Form);
    DeleteCheck.Parent := Form;
    DeleteCheck.Left := ScaleX(20);
    DeleteCheck.Top := ScaleY(108);
    DeleteCheck.Width := Form.ClientWidth - ScaleX(40);
    DeleteCheck.Checked := False;
    DeleteCheck.Caption := 'Delete my saved settings, paired devices, certs, and logs permanently';

    OkBtn := TNewButton.Create(Form);
    OkBtn.Parent := Form;
    OkBtn.Caption := 'Finish';
    OkBtn.Width := Form.CalculateButtonWidth([OkBtn.Caption]);
    OkBtn.Height := ScaleY(26);
    OkBtn.Left := Form.ClientWidth - OkBtn.Width - ScaleX(20);
    OkBtn.Top := Form.ClientHeight - OkBtn.Height - ScaleY(16);
    OkBtn.Default := True;
    OkBtn.ModalResult := mrOk;

    if Form.ShowModal() = mrOk then
    begin
      Result := DeleteCheck.Checked;
    end;
  finally
    Form.Free();
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  // Silent / WinGet uninstall always preserves user data so upgrades/reinstalls remain seamless.
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    DataDir := ExpandConstant('{userappdata}\OpenRemote');
    if DirExists(DataDir) then
    begin
      if AskShouldDeleteUserData(DataDir) then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
