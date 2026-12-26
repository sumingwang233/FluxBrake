#define MyAppName "FluxBrake"
#ifndef MyAppVersion
  #define MyAppVersion "1.0.2"
#endif
#ifndef BuildDir
  #define BuildDir "..\build\win-x64"
#endif
#ifndef OutDir
  #define OutDir "..\dist"
#endif
#define MyAppPublisher "sumingwang233"
#define MyAppURL "https://github.com/sumingwang233/FluxBrake"
#define MyAppExeName "FluxBrake.exe"

[Setup]
AppId={{7B6F5C4E-3A19-4C7A-9F1E-2C8D5E4A9B11}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableWelcomePage=no
UsePreviousAppDir=yes
UsePreviousTasks=yes
DirExistsWarning=no
CloseApplications=force
CloseApplicationsFilter=*.exe
RestartApplications=no
LicenseFile=..\LICENSE
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutDir}
OutputBaseFilename=FluxBrake-{#MyAppVersion}-win-x64-Setup
SetupIconFile=..\assets\fluxbrake.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
WizardImageFile=wizard-banner.bmp
WizardSmallImageFile=wizard-small.bmp
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
ShowLanguageDialog=auto
LanguageDetectionMethod=uilanguage

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
UpgradeWelcome=Detected installed FluxBrake %1 at:%n%2%n%nSetup will upgrade in place to %3 and keep your settings.
chinesesimplified.UpgradeWelcome=检测到已安装的旧版本 FluxBrake %1：%n%2%n%n点击“下一步”将无缝覆盖升级至 %3，并完整保留您的配置。
ReinstallWelcome=Detected existing FluxBrake %1 at:%n%2%n%nSetup will reinstall/repair in place and keep your settings.
chinesesimplified.ReinstallWelcome=检测到已安装的 FluxBrake %1：%n%2%n%n点击“下一步”将覆盖重装/修复当前版本，并完整保留您的配置。
UpgradeReadyHeader=Upgrade Mode:
chinesesimplified.UpgradeReadyHeader=升级模式：
UpgradeReadyLine=Upgrade existing installation in place (%1 -> %2), keeping user settings.
chinesesimplified.UpgradeReadyLine=覆盖升级现有版本（%1 → %2），保留用户配置。
ReinstallReadyLine=Reinstall/overwrite existing installation (%1), keeping user settings.
chinesesimplified.ReinstallReadyLine=覆盖重装现有版本（%1），保留用户配置。
CrossHiveAdminWarn=FluxBrake %1 is already installed for all users at:%n%2%n%nContinue installing for the current user only?%n(Choose "No" to restart Setup and select "Install for all users".)
chinesesimplified.CrossHiveAdminWarn=检测到系统已为“所有用户”安装了 FluxBrake %1：%n%2%n%n是否仍仅继续“为当前用户”安装？%n（建议点“否”，重新运行安装器并选择“为所有用户安装”。）

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
Type: files; Name: "{app}\is-*.tmp"

[Files]
Source: "{#BuildDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "portable.mode,config.json"
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
const
  AppUninstallSubKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7B6F5C4E-3A19-4C7A-9F1E-2C8D5E4A9B11}_is1';

var
  PrevFound: Boolean;
  PrevDir: string;
  PrevVer: string;
  PrevUninst: string;
  PrevIsAdmin: Boolean;
  DetectedTargetVer: string;

function NormalizeVer(const V: string): string;
var
  S: string;
  Dots, I: Integer;
begin
  S := Trim(V);
  Dots := 0;
  for I := 1 to Length(S) do
    if S[I] = '.' then
      Dots := Dots + 1;
  if (Dots = 3) and (Length(S) > 2) and (Copy(S, Length(S) - 1, 2) = '.0') then
    S := Copy(S, 1, Length(S) - 2);
  Result := S;
end;

function ReadRegInstall(RootKey: Integer; var Dir, Ver, Uninst: string): Boolean;
var
  ExePath, RawVer: string;
begin
  Result := False;
  Dir := '';
  Ver := '';
  Uninst := '';
  if not RegKeyExists(RootKey, AppUninstallSubKey) then
    Exit;

  if not RegQueryStringValue(RootKey, AppUninstallSubKey, 'Inno Setup: App Path', Dir) then
    RegQueryStringValue(RootKey, AppUninstallSubKey, 'InstallLocation', Dir);
  Dir := RemoveBackslashUnlessRoot(Trim(Dir));

  RegQueryStringValue(RootKey, AppUninstallSubKey, 'DisplayVersion', Ver);
  RegQueryStringValue(RootKey, AppUninstallSubKey, 'UninstallString', Uninst);

  if (Dir <> '') then
  begin
    ExePath := AddBackslash(Dir) + '{#MyAppExeName}';
    if (Trim(Ver) = '') and FileExists(ExePath) then
    begin
      if GetVersionNumbersString(ExePath, RawVer) then
        Ver := RawVer;
    end;
    Ver := NormalizeVer(Ver);
    Result := True;
  end;
end;

procedure FindExistingInstall;
var
  CurRoot, AltRoot: Integer;
  CurAdmin: Boolean;
begin
  PrevFound := False;
  PrevDir := '';
  PrevVer := '';
  PrevUninst := '';
  PrevIsAdmin := False;

  CurAdmin := IsAdminInstallMode;
  if CurAdmin then
  begin
    CurRoot := HKLM64;
    AltRoot := HKCU64;
  end
  else
  begin
    CurRoot := HKCU64;
    AltRoot := HKLM64;
  end;

  if ReadRegInstall(CurRoot, PrevDir, PrevVer, PrevUninst) then
  begin
    PrevFound := True;
    PrevIsAdmin := CurAdmin;
  end
  else if ReadRegInstall(AltRoot, PrevDir, PrevVer, PrevUninst) then
  begin
    PrevFound := True;
    PrevIsAdmin := not CurAdmin;
  end;
end;

function DirHasFiles(const Dir: string): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(AddBackslash(Dir) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function InitializeSetup(): Boolean;
var
  Msg: string;
begin
  FindExistingInstall;
  Result := True;
  if PrevFound and PrevIsAdmin and (not IsAdminInstallMode) and (not WizardSilent) then
  begin
    Msg := FmtMessage(CustomMessage('CrossHiveAdminWarn'), [PrevVer, PrevDir]);
    if MsgBox(Msg, mbConfirmation, MB_YESNO) = IDNO then
      Result := False;
  end;
end;

procedure InitializeWizard;
var
  CmdDir: string;
begin
  DetectedTargetVer := '';
  CmdDir := RemoveBackslashUnlessRoot(Trim(ExpandConstant('{param:DIR|}')));
  if PrevFound and (PrevDir <> '') then
  begin
    if (CmdDir = '') and DirExists(PrevDir) then
      WizardForm.DirEdit.Text := RemoveBackslashUnlessRoot(PrevDir);

    if (CmdDir = '') or (CompareText(CmdDir, RemoveBackslashUnlessRoot(PrevDir)) = 0) then
    begin
      if (PrevVer <> '') and (PrevVer <> '{#MyAppVersion}') then
        WizardForm.WelcomeLabel2.Caption := FmtMessage(CustomMessage('UpgradeWelcome'), [PrevVer, PrevDir, '{#MyAppVersion}'])
      else if PrevVer <> '' then
        WizardForm.WelcomeLabel2.Caption := FmtMessage(CustomMessage('ReinstallWelcome'), [PrevVer, PrevDir]);
    end;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Dir, ExePath, RawVer: string;
begin
  Result := True;
  if CurPageID = wpSelectDir then
  begin
    DetectedTargetVer := '';
    Dir := RemoveBackslashUnlessRoot(Trim(WizardDirValue));
    ExePath := AddBackslash(Dir) + '{#MyAppExeName}';

    if FileExists(ExePath) then
    begin
      if GetVersionNumbersString(ExePath, RawVer) then
        DetectedTargetVer := NormalizeVer(RawVer)
      else if PrevFound and (CompareText(Dir, RemoveBackslashUnlessRoot(PrevDir)) = 0) then
        DetectedTargetVer := PrevVer
      else
        DetectedTargetVer := 'unknown';
      Result := True;
    end
    else if PrevFound and (CompareText(Dir, RemoveBackslashUnlessRoot(PrevDir)) = 0) then
    begin
      DetectedTargetVer := PrevVer;
      Result := True;
    end
    else if DirExists(Dir) and DirHasFiles(Dir) and (not WizardSilent) then
    begin
      if MsgBox(FmtMessage(SetupMessage(msgDirExists), [Dir]), mbConfirmation, MB_YESNO) <> IDYES then
        Result := False;
    end;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: string): string;
var
  S, Header, Line, VerLabel: string;
begin
  S := '';
  if (DetectedTargetVer <> '') then
  begin
    VerLabel := DetectedTargetVer;
    Header := CustomMessage('UpgradeReadyHeader');
    if (VerLabel <> '') and (VerLabel <> '{#MyAppVersion}') and (VerLabel <> 'unknown') then
      Line := FmtMessage(CustomMessage('UpgradeReadyLine'), [VerLabel, '{#MyAppVersion}'])
    else
      Line := FmtMessage(CustomMessage('ReinstallReadyLine'), [VerLabel]);
    S := S + Header + NewLine + Space + Line + NewLine + NewLine;
  end;
  if MemoUserInfoInfo <> '' then S := S + MemoUserInfoInfo + NewLine + NewLine;
  if MemoDirInfo <> '' then S := S + MemoDirInfo + NewLine + NewLine;
  if MemoTypeInfo <> '' then S := S + MemoTypeInfo + NewLine + NewLine;
  if MemoComponentsInfo <> '' then S := S + MemoComponentsInfo + NewLine + NewLine;
  if MemoGroupInfo <> '' then S := S + MemoGroupInfo + NewLine + NewLine;
  if MemoTasksInfo <> '' then S := S + MemoTasksInfo + NewLine;
  Result := S;
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  UninstExe: string;
  ResultCode: Integer;
begin
  Result := '';
  if PrevFound and (PrevIsAdmin <> IsAdminInstallMode) and ((not PrevIsAdmin) or IsAdminInstallMode) and (PrevUninst <> '') then
  begin
    UninstExe := RemoveQuotes(PrevUninst);
    if FileExists(UninstExe) then
      Exec(UninstExe, '/VERYSILENT /NORESTART /SUPPRESSMSGBOXES', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
