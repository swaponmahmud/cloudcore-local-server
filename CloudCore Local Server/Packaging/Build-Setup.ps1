[CmdletBinding()]
param(
    [string]$InnoCompiler,
    [string]$Dotnet,
    [string]$OutputDirectory,
    [string]$ComponentArchiveDirectory
)

$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$repository = Split-Path -Parent $projectDirectory
$artifacts = Join-Path $repository 'artifacts\cloudcore-local-server'
[xml]$metadata = Get-Content -LiteralPath (Join-Path $projectDirectory 'Product.props') -Raw
$product = $metadata.Project.PropertyGroup
$version = [string]$product.LocalServerVersion
$publisher = [string]$product.LocalServerPublisher
$name = [string]$product.LocalServerProduct
$minimum = [string]$product.LocalServerMinimumDesktopRuntime
$vcMinimum = [string]$product.LocalServerMinimumVcRuntime
if ($publisher -cne 'CloudCoreSoft' -or $version -notmatch '^\d+\.\d+\.\d+$' -or
    $minimum -notmatch '^10\.0\.\d+$' -or $vcMinimum -notmatch '^14\.\d+\.\d+\.\d+$' -or
    -not $name -or -not $product.LocalServerWebsite) {
    throw 'Product.props must specify the publisher, product name, three-part version, website, and .NET and Visual C++ runtime minimums.'
}

if (-not $InnoCompiler) {
    $compilerCandidates = @(
        (Join-Path $artifacts 'tools\Inno Setup 7\ISCC.exe')
        (Join-Path ${env:ProgramFiles} 'Inno Setup 7\ISCC.exe')
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe')
        (Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue).Source
    )
    $InnoCompiler = $compilerCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
    if (-not $InnoCompiler) {
        throw 'Install Inno Setup 7 from https://jrsoftware.org/inno-setup/downloads or pass the path to ISCC.exe with -InnoCompiler.'
    }
}
$compiler = Get-Item -LiteralPath $InnoCompiler

if (-not $Dotnet) {
    $localDotnet = Join-Path $repository '.sdk\dotnet.exe'
    $Dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }
}
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $artifacts "installer\$version"
}
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$staging = (New-Item -ItemType Directory -Path (Join-Path $output ('build-' + [guid]::NewGuid().ToString('N')))).FullName
$publish = Join-Path $staging 'publish'

try {
    $project = Join-Path $projectDirectory 'CloudCoreLocalServer.csproj'
    & $Dotnet publish $project -c Release -r win-x64 --self-contained false -o $publish
    if ($LASTEXITCODE -ne 0) { throw "Release publish failed with exit code $LASTEXITCODE." }

    $app = Get-Item -LiteralPath (Join-Path $publish 'CloudCoreLocalServer.exe')
    if ($app.VersionInfo.CompanyName -cne $publisher -or $app.VersionInfo.ProductName -cne $name -or
        ([version]$app.VersionInfo.FileVersion).ToString(3) -cne $version) {
        throw 'Published app executable metadata does not match Product.props.'
    }
    $config = Get-Content -LiteralPath (Join-Path $publish 'CloudCoreLocalServer.runtimeconfig.json') -Raw | ConvertFrom-Json
    $framework = $config.runtimeOptions.frameworks | Where-Object name -CEQ 'Microsoft.WindowsDesktop.App'
    if ($null -eq $framework -or $framework.version -cne $minimum -or $config.runtimeOptions.rollForward -cne 'LatestPatch') {
        throw 'The published app and Setup must use the same .NET Desktop Runtime minimum.'
    }

    $compilerArgs = @(
        '/Qp', "/O$staging", "/DProductName=$name", "/DProductVersion=$version", "/DPublisher=$publisher"
        "/DWebsite=$($product.LocalServerWebsite)", "/DMinimumDesktopRuntime=$minimum"
        "/DMinimumVcRuntime=$vcMinimum", "/DPublishDir=$publish"
    )
    if ($ComponentArchiveDirectory) {
        $bundle = Join-Path $staging 'component-archives'
        $qaProject = Join-Path $projectDirectory 'Smoke\CloudCoreLocalServer.Smoke.csproj'
        $archiveSource = (Resolve-Path -LiteralPath $ComponentArchiveDirectory).Path
        & $Dotnet run --project $qaProject -c Release -- --stage-components $archiveSource $bundle
        if ($LASTEXITCODE -ne 0) { throw 'The component bundle contains a missing or invalid archive.' }
        $compilerArgs += "/DComponentArchiveDir=$bundle"
    }

    $iss = Join-Path $PSScriptRoot 'Setup.iss'
    & $compiler.FullName @compilerArgs $iss
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed with exit code $LASTEXITCODE. This installer requires Inno Setup 7." }

    $compiled = Get-Item -LiteralPath (Join-Path $staging 'Setup.exe')
    # Inno Setup reserves fixed-size fields and pads these strings with spaces.
    if ($compiled.VersionInfo.CompanyName.TrimEnd(' ') -cne $publisher -or
        $compiled.VersionInfo.ProductName.TrimEnd(' ') -cne $name -or
        ([version]$compiled.VersionInfo.FileVersion.TrimEnd(' ')).ToString(3) -cne $version) {
        throw 'Setup.exe publisher, product name, or version does not match Product.props.'
    }
    $setup = Join-Path $output 'Setup.exe'
    Copy-Item -LiteralPath $compiled.FullName -Destination $setup -Force
    Get-FileHash -LiteralPath $setup -Algorithm SHA256
} finally {
    $resolvedStaging = (Resolve-Path -LiteralPath $staging).Path
    if ([IO.Path]::GetDirectoryName($resolvedStaging) -ieq $output -and
        [IO.Path]::GetFileName($resolvedStaging) -cmatch '^build-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
    }
}
