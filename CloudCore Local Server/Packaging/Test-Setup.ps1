[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SetupPath,
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [Parameter(Mandatory)][ValidateSet('Missing', 'Installed')][string]$RuntimeScenario,
    [string]$PreinstallDesktopRuntime,
    [string]$PreinstallVcRuntime,
    [switch]$VerifyBundledComponents,
    [switch]$DisposableGuest
)

$ErrorActionPreference = 'Stop'
if (-not $DisposableGuest) { throw 'Run this test in a disposable Windows guest.' }
if (-not [Environment]::Is64BitProcess -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
    throw 'Use x64 PowerShell in an x64 Windows guest.'
}
if ($PreinstallDesktopRuntime -and $RuntimeScenario -ne 'Installed') {
    throw 'Use the preinstallation fixture only for the Installed scenario.'
}

$setup = (Resolve-Path -LiteralPath $SetupPath).Path
$info = (Get-Item -LiteralPath $setup).VersionInfo
if ($info.CompanyName.TrimEnd(' ') -cne 'CloudCoreSoft' -or
    $info.ProductName.TrimEnd(' ') -cne 'CloudCore Local Server') {
    throw 'Setup.exe publisher or product metadata is incorrect.'
}
$version = ([version]$info.FileVersion.TrimEnd(' ')).ToString(3)
$hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash
$output = (New-Item -ItemType Directory -Path $ResultsDirectory -Force).FullName
$log = Join-Path $output 'setup.log'
$report = Join-Path $output 'result.txt'
if ((Test-Path -LiteralPath $log) -or (Test-Path -LiteralPath $report)) {
    throw 'Use a fresh results directory for each test.'
}
$installRoot = 'C:\ccserver'
$installedApp = Join-Path $installRoot 'CloudCoreLocalServer.exe'
$projectRoot = Join-Path $installRoot 'www'
$siteMarker = Join-Path $projectRoot 'setup-verification\index.html'
$siteContents = '<h1>CloudCore Local Server uninstall preservation test</h1>'
$phpMyAdminSha256 = '2d2e13c735366d318425c78e4ee2cc8fc648d77faba3ddea2cd516e43885733f'
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{88DBD07E-5D4E-4D68-A7ED-BEE6C2D6F1E9}_is1'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\CloudCore Local Server.lnk'
$windows = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$windowsType = Get-ItemPropertyValue -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\ProductOptions' -Name ProductType
if ($windowsType -ne 'WinNT' -or [int]$windows.CurrentBuildNumber -lt 10240) {
    throw 'The test requires Windows 10 or Windows 11.'
}
$platform = if ([int]$windows.CurrentBuildNumber -ge 22000) { 'Windows 11' } else { 'Windows 10' }
$description = "$platform build $($windows.CurrentBuildNumber) | Desktop Runtime $RuntimeScenario | Setup $version | SHA256 $hash"

function Test-DesktopRuntime {
    $dotnetPath = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (-not (Test-Path -LiteralPath $dotnetPath)) { return $false }
    $frameworks = & $dotnetPath --list-runtimes
    return [bool]($frameworks -match '^Microsoft\.WindowsDesktop\.App 10\.0\.\d+ \[') -and
        [bool]($frameworks -match '^Microsoft\.NETCore\.App 10\.0\.\d+ \[')
}

function Test-VcRuntime {
    $keys = @(
        'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64'
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x64'
    )
    foreach ($key in $keys) {
        $value = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
        if ($value.Installed -eq 1 -and $value.Version -match '^v?(\d+\.\d+\.\d+\.\d+)$' -and
            [version]$Matches[1] -ge [version]'14.52.37029.0') {
            return $true
        }
    }
    return $false
}

function Install-MicrosoftFixture([string]$Fixture) {
    $path = (Resolve-Path -LiteralPath $Fixture).Path
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(?:^|, )O=Microsoft Corporation(?:,|$)') {
        throw 'The fixture must have a valid Microsoft Authenticode signature.'
    }
    $process = Start-Process -FilePath $path -ArgumentList '/install /quiet /norestart' -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "Fixture installer exited with $($process.ExitCode)." }
}

function Assert-SetupBranch([string]$Trace, [string]$Name, [bool]$WasPresent) {
    $pattern = [regex]::Escape($Name)
    if ($WasPresent) {
        if ($Trace -notmatch "Compatible prerequisite already installed: $pattern" -or
            $Trace -match "(?:Downloading|Installing) prerequisite: $pattern") {
            throw "Setup did not skip the compatible $Name."
        }
        return
    }
    $operations = @(
        "Downloading prerequisite: $pattern"
        "Verified prerequisite \(SHA-256\): $pattern"
        "Installing prerequisite: $pattern"
        "Detected newly installed prerequisite: $pattern"
        'Dest filename: .*CloudCoreLocalServer\.exe'
    )
    $position = -1
    foreach ($operation in $operations) {
        $entry = [regex]::Match($Trace, $operation)
        if (-not $entry.Success -or $entry.Index -le $position) {
            throw "Setup did not download, verify, install, and detect $Name before installing the app."
        }
        $position = $entry.Index
    }
}

function Find-Element($Root, $Scope, $Condition, [string]$Description, [int]$TimeoutSeconds = 15) {
    $timeout = [Diagnostics.Stopwatch]::StartNew()
    do {
        $element = $Root.FindFirst($Scope, $Condition)
        if ($element) { return $element }
        Start-Sleep -Milliseconds 150
    } while ($timeout.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw "UI Automation could not find $Description."
}

function Assert-BundledArchives([string]$Directory) {
    $expected = @(
        'httpd-2.4.71-261112-Win64-VS18.zip'
        'mariadb-11.4.14-winx64.zip'
        'mysql-8.4.13.1-winx64.zip'
        'nginx-1.30.8.zip'
        'php-8.4.28-nts-Win32-vs17-x64.zip'
        'phpMyAdmin-5.2.3-all-languages.zip'
    )
    $names = @(Get-ChildItem -LiteralPath $Directory -File -Filter '*.zip' | Select-Object -ExpandProperty Name)
    if ($names.Count -ne $expected.Count -or @(Compare-Object $expected $names -CaseSensitive).Count -ne 0) {
        throw 'The full installer did not install the six expected component archives.'
    }
    $archive = Join-Path $Directory 'phpMyAdmin-5.2.3-all-languages.zip'
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $phpMyAdminSha256) {
        throw 'The packaged phpMyAdmin archive does not match the official SHA-256.'
    }
}

function Assert-InstalledPermissions([string]$Uninstaller) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

public static class CloudCoreSetupPermissions
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(IntPtr existingToken, uint flags, uint disableSidCount,
        ref SidAndAttributes sidsToDisable, uint deletePrivilegeCount, IntPtr privilegesToDelete,
        uint restrictedSidCount, IntPtr restrictedSids, out IntPtr newToken);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static void Verify(string root, string siteFile, string html, string[] protectedFiles)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var group = new byte[administrators.BinaryLength];
        administrators.GetBinaryForm(group, 0);
        var sid = Marshal.AllocHGlobal(group.Length);
        IntPtr token = IntPtr.Zero;
        try
        {
            Marshal.Copy(group, 0, sid, group.Length);
            var disabled = new SidAndAttributes { Sid = sid };
            using (var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate))
                if (!CreateRestrictedToken(identity.Token, 1, 1, ref disabled, 0, IntPtr.Zero, 0, IntPtr.Zero, out token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

            using (WindowsIdentity.Impersonate(token))
            using (var limited = WindowsIdentity.GetCurrent())
            {
                if (new WindowsPrincipal(limited).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new InvalidOperationException("The permissions test did not remove Administrator access.");

                Directory.CreateDirectory(Path.GetDirectoryName(siteFile));
                File.WriteAllText(siteFile, html);
                if (File.ReadAllText(siteFile) != html)
                    throw new InvalidOperationException("The installing account could not edit its www project.");

                ExpectDenied(() => {
                    string probe = Path.Combine(root, ".unexpected-standard-user-write");
                    using (File.Open(probe, FileMode.CreateNew, FileAccess.Write)) { }
                    File.Delete(probe);
                }, root);

                foreach (string file in protectedFiles)
                {
                    using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { }
                    ExpectDenied(() => { using (File.Open(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { } }, file);
                }
            }
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            Marshal.FreeHGlobal(sid);
        }
    }

    private static void ExpectDenied(Action operation, string path)
    {
        try { operation(); }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("A non-administrative account could modify " + path);
    }
}
'@

    $programFiles = @($installedApp, $Uninstaller)
    if ($VerifyBundledComponents) {
        $programFiles += @(Get-ChildItem -LiteralPath (Join-Path $installRoot 'component-archives') -File -Filter '*.zip' |
            Select-Object -ExpandProperty FullName)
    }
    [CloudCoreSetupPermissions]::Verify($installRoot, $siteMarker, $siteContents, [string[]]$programFiles)
}

try {
    Set-Content -LiteralPath $report -Value "RUNNING $description"
    if ((Test-Path -LiteralPath $installRoot) -or (Test-Path -LiteralPath $uninstallKey)) {
        throw 'The app is already installed. Restore a clean guest snapshot.'
    }
    if ($PreinstallDesktopRuntime -and -not (Test-DesktopRuntime)) { Install-MicrosoftFixture $PreinstallDesktopRuntime }
    if ($PreinstallVcRuntime -and -not (Test-VcRuntime)) { Install-MicrosoftFixture $PreinstallVcRuntime }
    $desktopPresent = Test-DesktopRuntime
    $vcPresent = Test-VcRuntime
    if ($desktopPresent -ne ($RuntimeScenario -eq 'Installed')) {
        throw "The guest does not match the $RuntimeScenario Desktop Runtime scenario."
    }

    $arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`"$log`""
    $install = Start-Process -FilePath $setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($install.ExitCode -ne 0) { throw "Setup.exe exited with $($install.ExitCode). See setup.log." }
    if (-not (Test-DesktopRuntime) -or -not (Test-VcRuntime)) { throw 'A prerequisite is missing after a successful install.' }
    $trace = Get-Content -LiteralPath $log -Raw
    Assert-SetupBranch $trace 'Microsoft .NET Desktop Runtime 10 (x64)' $desktopPresent
    Assert-SetupBranch $trace 'Microsoft Visual C++ v14 Redistributable (x64)' $vcPresent
    if (-not (Test-Path -LiteralPath $shortcut)) { throw 'The Start menu shortcut is missing.' }
    $listing = Get-ItemProperty -LiteralPath $uninstallKey
    $appInfo = (Get-Item -LiteralPath $installedApp).VersionInfo
    if ($listing.Publisher -cne 'CloudCoreSoft' -or $listing.DisplayVersion -cne $version -or
        $appInfo.CompanyName -cne 'CloudCoreSoft' -or ([version]$appInfo.FileVersion).ToString(3) -cne $version) {
        throw 'Installed application publisher or version is incorrect.'
    }
    if ($listing.InstallLocation.TrimEnd('\') -ine $installRoot -or -not (Test-Path -LiteralPath $projectRoot -PathType Container)) {
        throw 'Setup did not create the expected C:\ccserver\www project folder.'
    }
    $uninstaller = $listing.UninstallString.Trim('"')
    if ([IO.Path]::GetDirectoryName($uninstaller) -ine $installRoot -or -not (Test-Path -LiteralPath $uninstaller -PathType Leaf)) {
        throw 'The registered uninstaller is outside the expected installation folder or is missing.'
    }
    Assert-InstalledPermissions $uninstaller

    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $app = Start-Process -FilePath $installedApp -PassThru
    try {
        $root = [Windows.Automation.AutomationElement]::RootElement
        $children = [Windows.Automation.TreeScope]::Children
        $descendants = [Windows.Automation.TreeScope]::Descendants
        $byProcess = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$app.Id)
        $mainWindow = Find-Element $root $children $byProcess 'the main window'
        $byProjectFolder = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'FolderPath')
        $projectField = Find-Element $mainWindow $descendants $byProjectFolder 'the project folder field'
        $selectedProject = $projectField.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($selectedProject -ine $projectRoot) { throw "The app selected $selectedProject instead of $projectRoot." }
        $byPhpMyAdmin = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'OpenPhpMyAdminButton')
        $phpMyAdminButton = Find-Element $mainWindow $descendants $byPhpMyAdmin 'the phpMyAdmin button'
        if (-not $phpMyAdminButton.Current.IsEnabled) {
            throw 'The phpMyAdmin button must be enabled for an idle app before any components are installed.'
        }
        if ($VerifyBundledComponents) {
            Assert-BundledArchives (Join-Path $installRoot 'component-archives')
            $byInstallButton = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'InstallComponents')
            $installButton = Find-Element $mainWindow $descendants $byInstallButton 'the Install components button'
            $installButton.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            $byInstalledText = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Server components are installed.')
            $null = Find-Element $mainWindow $descendants $byInstalledText 'successful extraction of all bundled components' 240
            $phpMyAdmin = Join-Path $env:LOCALAPPDATA 'CloudCoreSoft\LocalServer\components\phpmyadmin-5.2.3'
            $receipt = Get-Content -LiteralPath (Join-Path $phpMyAdmin '.archive-sha256') -Raw
            if ($receipt.Trim() -ine $phpMyAdminSha256 -or
                -not (Test-Path -LiteralPath (Join-Path $phpMyAdmin 'RELEASE-DATE-5.2.3') -PathType Leaf) -or
                -not (Test-Path -LiteralPath (Join-Path $phpMyAdmin 'vendor\autoload.php') -PathType Leaf)) {
                throw 'The extracted phpMyAdmin files do not match the bundled release metadata.'
            }
            $isEnabled = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsEnabledProperty, $true)
            $idlePhpMyAdmin = [Windows.Automation.AndCondition]::new($byPhpMyAdmin, $isEnabled)
            $null = Find-Element $mainWindow $descendants $idlePhpMyAdmin 'the phpMyAdmin button to be enabled after extraction'
        }
        $byAboutButton = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'AboutButton')
        $aboutButton = Find-Element $mainWindow $descendants $byAboutButton 'the About button'
        $aboutButton.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()

        $byAboutName = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'About CloudCore Local Server')
        $aboutCondition = [Windows.Automation.AndCondition]::new($byProcess, $byAboutName)
        $aboutWindow = Find-Element $root $descendants $aboutCondition 'the About dialog'
        $byPublisher = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Publisher: CloudCoreSoft')
        $publisher = Find-Element $aboutWindow $descendants $byPublisher 'the About publisher text'
        if ($publisher.Current.IsOffscreen) { throw 'The About publisher is off screen.' }
    } finally {
        if (-not $app.HasExited) {
            Stop-Process -InputObject $app
            $app.WaitForExit()
        }
    }
    $removeLog = Join-Path $output 'uninstall.log'
    $remove = Start-Process -FilePath $uninstaller -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`"$removeLog`"" -Wait -PassThru -WindowStyle Hidden
    if ($remove.ExitCode -ne 0 -or (Test-Path -LiteralPath $installedApp) -or (Test-Path -LiteralPath $uninstallKey)) {
        throw "Uninstall did not remove the app. Exit code $($remove.ExitCode). See uninstall.log."
    }
    if ((Get-Content -LiteralPath $siteMarker -Raw) -cne $siteContents) { throw 'Uninstall did not preserve the www site.' }

    $reinstallLog = Join-Path $output 'reinstall.log'
    $reinstall = Start-Process -FilePath $setup -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`"$reinstallLog`"" -Wait -PassThru -WindowStyle Hidden
    if ($reinstall.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $installedApp) -or
        (Get-Content -LiteralPath $siteMarker -Raw) -cne $siteContents) {
        throw "Reinstall did not preserve the app and the existing www site. Exit code $($reinstall.ExitCode). See reinstall.log."
    }

    Set-Content -LiteralPath $report -Value "PASS $description | Visual C++ preinstalled: $vcPresent | bundled extraction tested: $VerifyBundledComponents | app, About, first-run phpMyAdmin button, protected binaries, writable www and site preservation verified."
    Get-Content -LiteralPath $report
} catch {
    Set-Content -LiteralPath $report -Value "FAIL $description | $($_.Exception.Message)"
    throw
}
