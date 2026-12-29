[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallRoot,
    [switch]$RegisteredUpgrade
)

$ErrorActionPreference = 'Stop'
$administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$users = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
$trustedOwners = @($administrators.Value, $system.Value, 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
$mutatingRights = [Security.AccessControl.FileSystemRights]::Write -bor
    [Security.AccessControl.FileSystemRights]::Delete -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
    [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership -bor 0x50000000
$parentRights = [Security.AccessControl.FileSystemRights]::Delete -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
    [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership -bor 0x50000000
$allInheritance = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
$setupIdentity = [Security.Principal.WindowsIdentity]::GetCurrent().User
$markerName = '.cloudcore-local-server-root'
$markerText = 'CloudCore Local Server install root 88DBD07E-5D4E-4D68-A7ED-BEE6C2D6F1E9'

function Get-SafeAttributes([string]$Path, [switch]$AllowMissing) {
    try {
        $attributes = [IO.File]::GetAttributes($Path)
    } catch {
        if ($AllowMissing -and ($_.Exception.InnerException -is [IO.FileNotFoundException] -or
            $_.Exception.InnerException -is [IO.DirectoryNotFoundException])) { return $null }
        throw
    }
    if ($attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Setup cannot use a linked or redirected location: $Path"
    }
    $attributes
}

function Assert-Protection([string]$Path, [bool]$Directory, [switch]$Ancestor, [switch]$AllowCreatorOwner) {
    $attributes = Get-SafeAttributes $Path
    if ([bool]($attributes -band [IO.FileAttributes]::Directory) -ne $Directory) {
        throw "The installation location has an unexpected file or folder: $Path"
    }
    $acl = if ($Directory) { [IO.Directory]::GetAccessControl($Path) } else { [IO.File]::GetAccessControl($Path) }
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trustedOwners) {
        throw "Setup cannot write program files through a folder or file that is owned by a regular account: $Path"
    }
    $rights = if ($Ancestor) { $parentRights } else { $mutatingRights }
    if ($Ancestor -and $Path -ieq [IO.Path]::GetPathRoot($Path)) {
        # A volume root cannot itself be deleted. Deleting its children or changing its ACL still matters.
        $rights = $rights -band (-bnot [int][Security.AccessControl.FileSystemRights]::Delete)
    }
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        $inheritOnly = [bool]($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly)
        if ($rule.AccessControlType -ne 'Allow' -or $rule.IdentityReference.Value -in $trustedOwners -or
            ($Ancestor -and $inheritOnly) -or ($AllowCreatorOwner -and $inheritOnly -and
            $rule.IdentityReference.Value -eq 'S-1-3-0')) { continue }
        if ([int]$rule.FileSystemRights -band [int]$rights) {
            throw "Setup cannot write program files through a location where a regular account can change or replace them: $Path"
        }
    }
    if ($Path -ieq 'C:\ccserver' -and -not $acl.AreAccessRulesProtected) {
        throw "Setup cannot use $Path because its permissions are inherited. Preserve its contents and use a new C:\ccserver folder."
    }
}

function Assert-ProgramEntries([string]$Path) {
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($Path)) {
        if ($Path -ieq $target -and [IO.Path]::GetFileName($entry) -ieq 'www') { continue }
        $attributes = Get-SafeAttributes $entry
        $directory = [bool]($attributes -band [IO.FileAttributes]::Directory)
        Assert-Protection $entry $directory -AllowCreatorOwner:$RegisteredUpgrade
        if ($directory) { Assert-ProgramEntries $entry }
    }
}

function New-DirectorySecurity([bool]$ProjectFolder) {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner($administrators)
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($identity in @($administrators, $system)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity,
            'FullControl', $allInheritance, 'None', 'Allow'))
    }
    if ($ProjectFolder) {
        if ($setupIdentity.Value -notin $trustedOwners -and $setupIdentity.Value -notin @('S-1-5-19', 'S-1-5-20')) {
            # The account can edit site files and folders while the enclosing www stays in place.
            $folderRights = [Security.AccessControl.FileSystemRights]::ReadAndExecute -bor
                [Security.AccessControl.FileSystemRights]::Write -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($setupIdentity,
                $folderRights, 'None', 'None', 'Allow'))
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($setupIdentity,
                'Modify', $allInheritance, 'InheritOnly', 'Allow'))
        }
    } else {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users,
            'ReadAndExecute', $allInheritance, 'None', 'Allow'))
    }
    $acl
}

try {
    $target = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
    if ($target -cnotmatch '^[A-Za-z]:\\[^\\]' -or ($target -ine 'C:\ccserver' -and -not $RegisteredUpgrade)) {
        throw 'Setup requires C:\ccserver for a fresh installation.'
    }
    $parent = [IO.DirectoryInfo]::new($target).Parent
    while ($null -ne $parent) {
        Assert-Protection $parent.FullName $true -Ancestor
        $parent = $parent.Parent
    }

    $marker = Join-Path $target $markerName
    if ($null -eq (Get-SafeAttributes $target -AllowMissing)) {
        if ($RegisteredUpgrade -and $target -ine 'C:\ccserver') {
            throw "Setup could not find the existing installation. Restore its folder before updating: $target"
        }
        # This overload applies the protected DACL when the directory is created on disk.
        [void][IO.Directory]::CreateDirectory($target, (New-DirectorySecurity $false))
    }
    Assert-Protection $target $true -AllowCreatorOwner:$RegisteredUpgrade
    if ($target -ieq 'C:\ccserver') {
        if ([IO.File]::Exists($marker)) {
            Assert-Protection $marker $false
            if ([IO.File]::ReadAllText($marker) -cne $markerText) {
                throw "Setup could not verify the existing installation folder: $target"
            }
        } else {
            if (@([IO.Directory]::EnumerateFileSystemEntries($target)).Count -ne 0 -and -not $RegisteredUpgrade) {
                throw "Setup found an existing folder it did not create. Move the existing C:\ccserver folder after backing it up, then run Setup again."
            }
            $file = [IO.File]::Open($marker, 'CreateNew', 'Write', 'None')
            try {
                $bytes = [Text.Encoding]::UTF8.GetBytes($markerText)
                $file.Write($bytes, 0, $bytes.Length)
            } finally { $file.Dispose() }
            [IO.File]::SetAttributes($marker, [IO.FileAttributes]::Hidden)
        }
    }
    Assert-ProgramEntries $target

    $www = Join-Path $target 'www'
    $attributes = Get-SafeAttributes $www -AllowMissing
    if ($null -eq $attributes) {
        [void][IO.Directory]::CreateDirectory($www, (New-DirectorySecurity $true))
    } elseif (-not ($attributes -band [IO.FileAttributes]::Directory)) {
        throw "Setup cannot create the project folder because a file already exists: $www"
    }
    Write-Output "Prepared protected program files and retained the project folder at $target."
    exit 0
} catch {
    Write-Output $_.Exception.Message
    exit 1
}
