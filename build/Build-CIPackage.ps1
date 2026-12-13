[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Rebound.About','Rebound.ControlPanel','Rebound.Cleanup','Rebound.ServiceHost','Rebound.Shell','Rebound.Hub')]
    [string]$Name,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$CertificatePath,
    [ValidateSet('x64','ARM64','x64|ARM64')]
    [string]$Platform = 'x64|ARM64'
)

$ErrorActionPreference = 'Stop'

function Format-MSBuildDirArg {
    param(
        [Parameter(Mandatory)][string]$PropertyName,
        [Parameter(Mandatory)][string]$DirectoryPath
    )
    $normalized = $DirectoryPath.TrimEnd('\', '/') + '\'
    # Legacy native argument passing does not escape a trailing backslash inside quoted args with spaces.
    $legacyPassing = ($PSVersionTable.PSVersion -lt [version]'7.3') -or ($PSNativeCommandArgumentPassing -eq 'Legacy')
    if ($normalized.Contains(' ') -and $legacyPassing) {
        $normalized += '\'
    }
    return "-p:$PropertyName=$normalized"
}

$root = (Resolve-Path "$PSScriptRoot/..").Path
$projects = @{
    'Rebound.About' = 'src/apps/Rebound.About'
    'Rebound.ControlPanel' = 'src/apps/Rebound.ControlPanel'
    'Rebound.Cleanup' = 'src/apps/Rebound.Cleanup'
    'Rebound.ServiceHost' = 'src/system/Rebound.ServiceHost'
    'Rebound.Shell' = 'src/platforms/shell/Rebound.Shell'
    'Rebound.Hub' = 'src/system/Rebound.Hub'
}
$projectDirectory = Join-Path $root $projects[$Name]
$assets = Join-Path $root 'src/core/forge/Rebound.Forge.Assets'
if ($Name -eq 'Rebound.Hub') {
    & "$PSScriptRoot/Test-DistributionAssets.ps1" -AssetsDirectory $assets -Platform $Platform
}
[xml]$manifest = Get-Content -LiteralPath (Join-Path $projectDirectory 'Package.appxmanifest') -Raw

$CertificatePath = (Resolve-Path -LiteralPath $CertificatePath).Path
$password = ConvertTo-SecureString $env:PackageCertificatePassword -AsPlainText -Force
$pfx = Get-PfxData -FilePath $CertificatePath -Password $password
if ($pfx.EndEntityCertificates.Count -ne 1) { throw 'The shared PFX must contain one signing certificate.' }
$certificate = $pfx.EndEntityCertificates[0]
if ($certificate.Subject -ne 'CN=Ivirius Community' -or
    $manifest.Package.Identity.Publisher -ne $certificate.Subject) {
    throw "$Name must use the shared CN=Ivirius Community signing certificate."
}
$buildPlatform = if ($Platform -eq 'ARM64') { 'ARM64' } else { 'x64' }
$platformSegment = $Platform -replace '\|', '-'
# Isolate this invocation so stale bundles cannot be selected from AppPackages.
$packageDirectory = Join-Path $root "artifacts/ci/msix/$Name/$platformSegment/$([guid]::NewGuid().ToString('N'))"
$arguments = @(
    (Join-Path $projectDirectory "$Name.csproj"), '-restore', '-t:Build',
    '-p:Configuration=Release', "-p:Platform=$buildPlatform", '-p:AppxBundle=Always',
    "-p:AppxBundlePlatforms=$Platform", '-p:UapAppxPackageBuildMode=SideloadOnly',
    '-p:GenerateAppxPackageOnBuild=true', '-p:GenerateAppInstallerFile=false',
    (Format-MSBuildDirArg -PropertyName 'SolutionDir' -DirectoryPath $root),
    (Format-MSBuildDirArg -PropertyName 'AppxPackageDir' -DirectoryPath $packageDirectory),
    '-p:AppxPackageSigningEnabled=true', "-p:PackageCertificateKeyFile=$CertificatePath",
    # Manifest generation needs the thumbprint to resolve a password-protected PFX.
    "-p:PackageCertificateThumbprint=$($certificate.Thumbprint)", '-verbosity:minimal', '-nologo'
)
& msbuild @arguments
if ($LASTEXITCODE -ne 0) { throw "MSIX build failed for $Name ($Platform)." }
$bundles = @(Get-ChildItem -LiteralPath $packageDirectory -Recurse -File -Filter '*.msixbundle')
if ($bundles.Count -ne 1) { throw "Expected one $Name bundle, found $($bundles.Count)." }
$signature = Get-AuthenticodeSignature -LiteralPath $bundles[0].FullName
if ($signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
    throw "The $Name bundle was not signed with this build's certificate."
}
$expectedArchitectures = @($Platform.Split('|') | ForEach-Object { $_.ToLowerInvariant() })
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($bundles[0].FullName)
try {
    $entry = $archive.GetEntry('AppxMetadata/AppxBundleManifest.xml')
    if (!$entry) { throw 'Bundle manifest is missing.' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml]$bundleManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $architectures = @($bundleManifest.Bundle.Packages.Package | Where-Object Type -eq 'application' | ForEach-Object { $_.Architecture.ToLowerInvariant() })
    foreach ($architecture in $expectedArchitectures) {
        if ($architecture -notin $architectures) { throw "$Name bundle is missing $architecture." }
    }
    foreach ($architecture in $architectures) {
        if ($architecture -notin $expectedArchitectures) { throw "$Name bundle contains unexpected architecture $architecture." }
    }
}
finally { $archive.Dispose() }
$destination = if ($Name -eq 'Rebound.Hub') { $OutputDirectory } else { Join-Path $OutputDirectory 'Modding/Packages' }
New-Item -ItemType Directory -Path $destination -Force | Out-Null
Copy-Item -LiteralPath $bundles[0].FullName -Destination (Join-Path $destination "$Name.msixbundle") -Force
if ($Name -eq 'Rebound.Hub') {
    Export-Certificate -Cert $signature.SignerCertificate -FilePath (Join-Path $destination 'Rebound.Hub.cer') | Out-Null
}
