[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Rebound.About','Rebound.ControlPanel','Rebound.Cleanup','Rebound.ServiceHost','Rebound.Shell','Rebound.Hub')]
    [string]$Name,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$CertificatePath,
    [ValidateSet('x64','ARM64','x64|ARM64')]
    [string]$Platform = 'x64|ARM64',
    [ValidateSet('SideloadOnly','StoreUpload')]
    [string]$BuildMode = 'SideloadOnly',
    [ValidateSet('Release','Debug')]
    [string]$Configuration = 'Release',
    [string]$StoreIdentityName,
    [string]$StorePublisher,
    [string]$StorePublisherDisplayName
)

$ErrorActionPreference = 'Stop'

function Resolve-MSBuildPath {
    $cmd = Get-Command msbuild.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $isArm64Host = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64
        $patterns = if ($isArm64Host) {
            @('MSBuild\**\Bin\arm64\MSBuild.exe', 'MSBuild\**\Bin\amd64\MSBuild.exe', 'MSBuild\**\Bin\MSBuild.exe')
        }
        else {
            @('MSBuild\**\Bin\amd64\MSBuild.exe', 'MSBuild\**\Bin\MSBuild.exe')
        }
        foreach ($pattern in $patterns) {
            $found = @(& $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find $pattern)
            if ($LASTEXITCODE -eq 0 -and $found.Count -gt 0 -and (Test-Path -LiteralPath $found[0] -PathType Leaf)) {
                return $found[0]
            }
        }
    }
    throw 'Could not locate MSBuild.exe. Install Visual Studio with the MSBuild component or run from a Developer PowerShell.'
}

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

function Assert-BundleArchitectures {
    param(
        [Parameter(Mandatory)][string]$BundlePath,
        [Parameter(Mandatory)][string[]]$ExpectedArchitectures,
        [Parameter(Mandatory)][string]$Label
    )
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($BundlePath)
    try {
        $entry = $archive.GetEntry('AppxMetadata/AppxBundleManifest.xml')
        if (!$entry) { throw "Bundle manifest is missing in $Label." }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml]$bundleManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $architectures = @($bundleManifest.Bundle.Packages.Package | Where-Object Type -eq 'application' | ForEach-Object { $_.Architecture.ToLowerInvariant() })
        foreach ($architecture in $ExpectedArchitectures) {
            if ($architecture -notin $architectures) { throw "$Label is missing $architecture." }
        }
        foreach ($architecture in $architectures) {
            if ($architecture -notin $ExpectedArchitectures) { throw "$Label contains unexpected architecture $architecture." }
        }
    }
    finally { $archive.Dispose() }
}

if ($BuildMode -eq 'StoreUpload' -and $Name -ne 'Rebound.Hub') {
    throw 'StoreUpload mode is only supported for Rebound.Hub.'
}
if ($Name -ne 'Rebound.Hub' -and $Platform -eq 'x64|ARM64') {
    throw "$Name must be built for a single architecture (x64 or ARM64)."
}

$root = (Resolve-Path "$PSScriptRoot/..").Path
$msbuildPath = Resolve-MSBuildPath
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

$certificate = $null
if ($BuildMode -eq 'SideloadOnly') {
    if ([string]::IsNullOrWhiteSpace($CertificatePath)) {
        throw "CertificatePath is required for SideloadOnly builds ($Name)."
    }
    $CertificatePath = (Resolve-Path -LiteralPath $CertificatePath).Path
    $password = ConvertTo-SecureString $env:PackageCertificatePassword -AsPlainText -Force
    $pfx = Get-PfxData -FilePath $CertificatePath -Password $password
    if ($pfx.EndEntityCertificates.Count -ne 1) { throw 'The PFX must contain exactly one signing certificate.' }
    $certificate = $pfx.EndEntityCertificates[0]
    if ($manifest.Package.Identity.Publisher -ne $certificate.Subject) {
        throw "$Name manifest publisher '$($manifest.Package.Identity.Publisher)' does not match signing certificate '$($certificate.Subject)'."
    }
}

$buildPlatform = if ($Platform -eq 'ARM64') { 'ARM64' } else { 'x64' }
$platformSegment = $Platform -replace '\|', '-'
# Isolate this invocation so stale bundles cannot be selected from AppPackages.
$packageDirectory = Join-Path $root "artifacts/ci/msix/$Name/$BuildMode/$platformSegment/$([guid]::NewGuid().ToString('N'))"
$arguments = @(
    (Join-Path $projectDirectory "$Name.csproj"), '-restore', '-t:Build',
    "-p:Configuration=$Configuration", "-p:Platform=$buildPlatform", '-p:AppxBundle=Always',
    "-p:AppxBundlePlatforms=$Platform", "-p:UapAppxPackageBuildMode=$BuildMode",
    '-p:GenerateAppxPackageOnBuild=true', '-p:GenerateAppInstallerFile=false',
    (Format-MSBuildDirArg -PropertyName 'SolutionDir' -DirectoryPath $root),
    (Format-MSBuildDirArg -PropertyName 'AppxPackageDir' -DirectoryPath $packageDirectory),
    '-verbosity:minimal', '-nologo'
)

if ($BuildMode -eq 'StoreUpload') {
    foreach ($property in 'StoreIdentityName','StorePublisher','StorePublisherDisplayName') {
        $value = Get-Variable -Name $property -ValueOnly
        if (![string]::IsNullOrWhiteSpace($value)) {
            $escaped = $value.Trim().Replace('%', '%25').Replace(';', '%3B').Replace(',', '%2C')
            $arguments += "-p:$property=$escaped"
        }
    }
}

if ($BuildMode -eq 'SideloadOnly') {
    $arguments += @(
        '-p:AppxPackageSigningEnabled=true',
        "-p:PackageCertificateKeyFile=$CertificatePath",
        # Manifest generation needs the thumbprint to resolve a password-protected PFX.
        "-p:PackageCertificateThumbprint=$($certificate.Thumbprint)"
    )
}
else {
    $arguments += @(
        '-p:AppxPackageSigningEnabled=false',
        '-p:AppxSymbolPackageEnabled=true'
    )
}

& $msbuildPath @arguments
if ($LASTEXITCODE -ne 0) { throw "MSIX build failed for $Name ($Platform, $BuildMode)." }

$expectedArchitectures = @($Platform.Split('|') | ForEach-Object { $_.ToLowerInvariant() })

if ($BuildMode -eq 'StoreUpload') {
    $uploads = @(Get-ChildItem -LiteralPath $packageDirectory -Recurse -File -Filter '*.msixupload')
    if ($uploads.Count -ne 1) { throw "Expected one $Name .msixupload, found $($uploads.Count)." }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $tempBundle = Join-Path ([IO.Path]::GetTempPath()) "rebound-store-check-$([guid]::NewGuid().ToString('N')).msixbundle"
    try {
        $uploadArchive = [IO.Compression.ZipFile]::OpenRead($uploads[0].FullName)
        try {
            $bundleEntry = $uploadArchive.Entries | Where-Object { $_.Name -like '*.msixbundle' } | Select-Object -First 1
            if (!$bundleEntry) { throw "Store upload $($uploads[0].Name) does not contain an .msixbundle." }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($bundleEntry, $tempBundle, $true)
        }
        finally { $uploadArchive.Dispose() }
        Assert-BundleArchitectures -BundlePath $tempBundle -ExpectedArchitectures $expectedArchitectures -Label "$Name Store .msixupload"
    }
    finally {
        if (Test-Path -LiteralPath $tempBundle) { Remove-Item -LiteralPath $tempBundle -Force }
    }

    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    Copy-Item -LiteralPath $uploads[0].FullName -Destination (Join-Path $OutputDirectory "$Name.msixupload") -Force
    return
}

$bundles = @(Get-ChildItem -LiteralPath $packageDirectory -Recurse -File -Filter '*.msixbundle')
if ($bundles.Count -ne 1) { throw "Expected one $Name bundle, found $($bundles.Count)." }
$signature = Get-AuthenticodeSignature -LiteralPath $bundles[0].FullName
if ($signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
    throw "The $Name bundle was not signed with this build's certificate."
}
Assert-BundleArchitectures -BundlePath $bundles[0].FullName -ExpectedArchitectures $expectedArchitectures -Label "$Name bundle"

$destination = if ($Name -eq 'Rebound.Hub') {
    $OutputDirectory
}
else {
    Join-Path $OutputDirectory "Modding/Packages/$Platform"
}
New-Item -ItemType Directory -Path $destination -Force | Out-Null
Copy-Item -LiteralPath $bundles[0].FullName -Destination (Join-Path $destination "$Name.msixbundle") -Force
Export-Certificate -Cert $signature.SignerCertificate -FilePath (Join-Path $destination "$Name.cer") | Out-Null
