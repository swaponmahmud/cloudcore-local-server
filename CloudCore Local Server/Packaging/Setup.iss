[Setup]
AppId={{88DBD07E-5D4E-4D68-A7ED-BEE6C2D6F1E9}
AppName={#ProductName}
AppVersion={#ProductVersion}
AppPublisher={#Publisher}
AppPublisherURL={#Website}
AppSupportURL={#Website}
DefaultDirName=C:\ccserver
UsePreviousAppDir=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\CloudCoreLocalServer.exe
OutputBaseFilename=Setup
VersionInfoCompany={#Publisher}
VersionInfoDescription={#ProductName} Setup
VersionInfoProductName={#ProductName}
VersionInfoProductVersion={#ProductVersion}
VersionInfoVersion={#ProductVersion}
MinVersion=10.0
SetupArchitecture=x64
ArchitecturesAllowed=x64os
PrivilegesRequired=admin
WizardStyle=modern dynamic
SetupLogging=yes
CloseApplications=yes
RestartApplications=no

[Files]
Source: "Install-Directories.ps1"; Flags: dontcopy
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,www"
Source: "THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
#ifdef ComponentArchiveDir
Source: "{#ComponentArchiveDir}\*.zip"; DestDir: "{app}\component-archives"; Flags: ignoreversion nocompression
#endif

[Dirs]
Name: "{app}\www"; Flags: uninsneveruninstall

[Icons]
Name: "{commonprograms}\{#ProductName}"; Filename: "{app}\CloudCoreLocalServer.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\CloudCoreLocalServer.exe"; Description: "Open {#ProductName}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  DesktopRuntimeName = 'Microsoft .NET Desktop Runtime 10 (x64)';
  DesktopRuntimeFile = 'windowsdesktop-runtime-10.0.15-win-x64.exe';
  DesktopRuntimeUrl = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.15/' + DesktopRuntimeFile;
  // SHA-256 computed from Microsoft's file after matching the SHA-512 in the official .NET 10 release manifest.
  DesktopRuntimeHash = 'e61b030c1673edfa3c0844502eff83198c46af9e7df70dfc6e2efc5b11ea513a';
  VcRuntimeName = 'Microsoft Visual C++ v14 Redistributable (x64)';
  VcRuntimeFile = 'vc_redist-14.52.37029.0.x64.exe';
  // Microsoft WinGet manifest Microsoft.VCRedist.2015+.x64, version 14.52.37029.0.
  VcRuntimeUrl = 'https://download.visualstudio.microsoft.com/download/pr/78d061c5-9ef3-42ab-98ed-3309d1095dc4/9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9/VC_redist.x64.exe';
  VcRuntimeHash = '9c02c9ed120f671b900e6b9471d890e3b2414117a7e53f4ae2e855466fa2b7c9';
  VcMinimumVersion = '{#MinimumVcRuntime}';
  DotNetRegistryKey = 'SOFTWARE\dotnet\Setup\InstalledVersions\x64';
  VcRegistryKey = 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
  AppUninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{88DBD07E-5D4E-4D68-A7ED-BEE6C2D6F1E9}_is1';

var
  DownloadPage: TDownloadWizardPage;
  RuntimeInstallPage: TOutputMarqueeProgressWizardPage;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage('Download required Microsoft software',
    'Setup verifies each download before installing it.', nil);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
  RuntimeInstallPage := CreateOutputMarqueeProgressPage('Install required Microsoft software',
    'The application will be installed after its prerequisites are available.');
end;

function PrepareDirectories: String;
var
  SelectedPath, PreviousPath, Arguments: String;
  Output: TExecOutput;
  ExitCode, LineIndex: Integer;
begin
  SelectedPath := RemoveBackslashUnlessRoot(ExpandFileName(WizardDirValue));
  Arguments := '';
  if RegQueryStringValue(HKLM64, AppUninstallKey, 'Inno Setup: App Path', PreviousPath) or
     RegQueryStringValue(HKLM64, AppUninstallKey, 'InstallLocation', PreviousPath) then
  begin
    if CompareText(SelectedPath, RemoveBackslashUnlessRoot(ExpandFileName(PreviousPath))) <> 0 then
    begin
      Result := 'Setup must update the existing installation in its current folder: ' + PreviousPath;
      Exit;
    end;
    Arguments := ' -RegisteredUpgrade';
  end
  else if CompareText(SelectedPath, 'C:\ccserver') <> 0 then
  begin
    Result := 'A fresh installation uses C:\ccserver.';
    Exit;
  end;

  ExtractTemporaryFile('Install-Directories.ps1');
  Arguments := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ExpandConstant('{tmp}\Install-Directories.ps1') + '" -InstallRoot "' + SelectedPath + '"' + Arguments;
  Result := 'Setup could not prepare a protected installation folder at ' + SelectedPath + '.';
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    Arguments, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, ExitCode, Output) then
    Exit;

  for LineIndex := 0 to GetArrayLength(Output.StdOut) - 1 do
    Log(Output.StdOut[LineIndex]);
  for LineIndex := 0 to GetArrayLength(Output.StdErr) - 1 do
    Log(Output.StdErr[LineIndex]);
  if ExitCode = 0 then
    Result := ''
  else if GetArrayLength(Output.StdOut) > 0 then
    Result := Output.StdOut[0];
end;

function HasCompatibleFramework(const Root, Framework, RequiredFile: String): Boolean;
var
  SharedFolder, InstalledVersion: String;
  Candidate: TFindRec;
  Actual, Minimum: Int64;
begin
  Result := False;
  SharedFolder := AddBackslash(Root) + 'shared\' + Framework + '\';
  if not StrToVersion('{#MinimumDesktopRuntime}.0', Minimum) then
    Exit;
  if FindFirst(SharedFolder + '10.0.*', Candidate) then
    try
      repeat
        InstalledVersion := Candidate.Name;
        if StrToVersion(InstalledVersion + '.0', Actual) and
           (ComparePackedVersion(Actual, Minimum) >= 0) and
           FileExists(SharedFolder + InstalledVersion + '\' + RequiredFile) then
        begin
          Result := True;
          Exit;
        end;
      until not FindNext(Candidate);
    finally
      FindClose(Candidate);
    end;
end;

function HasDesktopRuntime: Boolean;
var
  Root: String;
begin
  // The x64 apphost uses the architecture-specific registered installation, then the default x64 installation.
  if not RegQueryStringValue(HKLM32, DotNetRegistryKey, 'InstallLocation', Root) then
    RegQueryStringValue(HKLM64, DotNetRegistryKey, 'InstallLocation', Root);
  if Root = '' then
    Root := ExpandConstant('{pf64}\dotnet');
  Result := FileExists(AddBackslash(Root) + 'dotnet.exe') and
    HasCompatibleFramework(Root, 'Microsoft.WindowsDesktop.App', 'PresentationFramework.dll') and
    HasCompatibleFramework(Root, 'Microsoft.NETCore.App', 'System.Private.CoreLib.dll');
end;

function HasVcRuntimeInView(RootKey: Integer): Boolean;
var
  Installed: Cardinal;
  Version: String;
  Actual, Minimum: Int64;
begin
  Result := False;
  if RegQueryDWordValue(RootKey, VcRegistryKey, 'Installed', Installed) and
     (Installed = 1) and RegQueryStringValue(RootKey, VcRegistryKey, 'Version', Version) then
  begin
    if Pos('v', Version) = 1 then
      Delete(Version, 1, 1);
    Result := StrToVersion(Version, Actual) and StrToVersion(VcMinimumVersion, Minimum) and
      (ComparePackedVersion(Actual, Minimum) >= 0);
  end;
end;

function HasVcRuntime: Boolean;
begin
  Result := (HasVcRuntimeInView(HKLM64) or HasVcRuntimeInView(HKLM32)) and
    FileExists(ExpandConstant('{sys}\vcruntime140.dll')) and
    FileExists(ExpandConstant('{sys}\vcruntime140_1.dll')) and
    FileExists(ExpandConstant('{sys}\msvcp140.dll'));
end;

function InstallRuntime(const DisplayName, FileName, Url, SHA256: String;
  var RebootRequired: Boolean): String;
var
  ExitCode: Integer;
begin
  Result := '';
  DownloadPage.Clear;
  DownloadPage.Add(Url, FileName, SHA256);
  DownloadPage.Show;
  try
    try
      Log('Downloading prerequisite: ' + DisplayName);
      DownloadPage.Download;
      Log('Verified prerequisite (SHA-256): ' + DisplayName);
    except
      Result := 'Setup could not download and verify ' + DisplayName + '. ' + GetExceptionMessage +
        ' Check your internet connection, then run Setup again.';
      Exit;
    end;
  finally
    DownloadPage.Hide;
  end;

  RuntimeInstallPage.SetText('Installing ' + DisplayName, 'This may take a few minutes.');
  RuntimeInstallPage.Show;
  try
    Log('Installing prerequisite: ' + DisplayName);
    if not Exec(ExpandConstant('{tmp}\') + FileName, '/install /quiet /norestart',
      ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, ExitCode) then
      Result := 'Setup could not launch ' + DisplayName + '. ' + SysErrorMessage(ExitCode) +
        ' Run Setup again to retry.'
    else
    begin
      Log(Format('Prerequisite installer returned %d: %s', [ExitCode, DisplayName]));
      if (ExitCode = 3010) or (ExitCode = 1641) then
        RebootRequired := True
      else if ExitCode <> 0 then
        Result := Format('%s could not be installed (exit code %d). Run Setup again to retry.', [DisplayName, ExitCode]);
    end;
  finally
    RuntimeInstallPage.Hide;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if HasVcRuntime then
    Log('Compatible prerequisite already installed: ' + VcRuntimeName)
  else
  begin
    Result := InstallRuntime(VcRuntimeName, VcRuntimeFile, VcRuntimeUrl, VcRuntimeHash, NeedsRestart);
    if NeedsRestart then
      Result := 'Restart Windows to finish installing ' + VcRuntimeName + ', then run Setup again.'
    else if (Result = '') and not HasVcRuntime then
      Result := 'Setup could not detect ' + VcRuntimeName + ' after installation. Run Setup again to retry.';
    if Result <> '' then
      Exit;
    Log('Detected newly installed prerequisite: ' + VcRuntimeName);
  end;

  if HasDesktopRuntime then
    Log('Compatible prerequisite already installed: ' + DesktopRuntimeName)
  else
  begin
    Result := InstallRuntime(DesktopRuntimeName, DesktopRuntimeFile, DesktopRuntimeUrl,
      DesktopRuntimeHash, NeedsRestart);
    if NeedsRestart then
      Result := 'Restart Windows to finish installing ' + DesktopRuntimeName + ', then run Setup again.'
    else if (Result = '') and not HasDesktopRuntime then
      Result := 'Setup could not detect ' + DesktopRuntimeName + ' after installation. Run Setup again to retry.';
    if Result = '' then
      Log('Detected newly installed prerequisite: ' + DesktopRuntimeName);
  end;
  if Result = '' then
    Result := PrepareDirectories;
end;
