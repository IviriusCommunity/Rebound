[CmdletBinding()]
param(
    [ValidateSet('Installer','Store','All')]
    [string]$Target,
    [ValidateSet('Host','x64','ARM64','All')]
    [string]$Platform,
    [ValidateSet('Release','Debug')]
    [string]$Configuration = 'Release',
    [switch]$Local,
    [switch]$SkipVersionUpdate,
    [string]$StoreIdentityName = $env:REBOUND_STORE_IDENTITY_NAME,
    [string]$StorePublisher = $env:REBOUND_STORE_PUBLISHER,
    [string]$StorePublisherDisplayName = $env:REBOUND_STORE_PUBLISHER_DISPLAY_NAME
)

$ErrorActionPreference = 'Stop'

function New-TemporarySigningPfx {
    param(
        [Parameter(Mandatory)][string]$Subject,
        [Parameter(Mandatory)][string]$FriendlyName,
        [Parameter(Mandatory)][securestring]$Password
    )
    $pfxPath = Join-Path ([IO.Path]::GetTempPath()) "Rebound.$([guid]::NewGuid().ToString('N')).pfx"
    $cert = New-SelfSignedCertificate -Type Custom -Subject $Subject `
        -FriendlyName $FriendlyName -CertStoreLocation 'Cert:/CurrentUser/My' `
        -KeyAlgorithm RSA -KeyLength 2048 -KeyUsage DigitalSignature -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(1) `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3','2.5.29.19={text}')
    Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $Password | Out-Null
    return @{
        Certificate = $cert
        PfxPath     = $pfxPath
    }
}

function Remove-TemporarySigningPfx {
    param($Handle)
    if (!$Handle) { return }
    if ($Handle.PfxPath -and (Test-Path -LiteralPath $Handle.PfxPath)) {
        Remove-Item -LiteralPath $Handle.PfxPath -Force
    }
    if ($Handle.Certificate) {
        $certPath = "Cert:/CurrentUser/My/$($Handle.Certificate.Thumbprint)"
        if (Test-Path -LiteralPath $certPath) {
            Remove-Item -LiteralPath $certPath -DeleteKey
        }
    }
}

function Resolve-HostPlatform {
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    if ($arch -eq [System.Runtime.InteropServices.Architecture]::Arm64) { return 'ARM64' }
    return 'x64'
}

if ([string]::IsNullOrWhiteSpace($Target)) {
    $Target = if ($Local) { 'Installer' } else { 'All' }
}
if ([string]::IsNullOrWhiteSpace($Platform)) {
    $Platform = if ($Local) { 'Host' } else { 'All' }
}
if ($Local) {
    $SkipVersionUpdate = $true
}

$targetPlatforms = switch ($Platform) {
    'Host'  { @(Resolve-HostPlatform) }
    'x64'   { @('x64') }
    'ARM64' { @('ARM64') }
    'All'   { @('ARM64', 'x64') } # ARM64 first so x64 stays staged in eng/Rebound.Installer for x64 tests.
}

$root = (Resolve-Path "$PSScriptRoot/..").Path
$assets = Join-Path $root 'src/core/forge/Rebound.Forge.Assets'
$installer = Join-Path $root 'eng/Rebound.Installer'
$hubManifestPath = Join-Path $root 'src/system/Rebound.Hub/Package.appxmanifest'
$stageRoot = Join-Path $root $(if ($Local) { 'artifacts/local' } else { 'artifacts/ci' })

if (!$SkipVersionUpdate) {
    $global:LASTEXITCODE = 0
    & "$PSScriptRoot/Update-Versions.ps1"
    if ($LASTEXITCODE -ne 0) { throw 'Version update failed.' }
}

$originalHubManifest = $null
$hasStoreOverride = ![string]::IsNullOrWhiteSpace($StoreIdentityName) -or
    ![string]::IsNullOrWhiteSpace($StorePublisher) -or
    ![string]::IsNullOrWhiteSpace($StorePublisherDisplayName)

$subAppsPublisher = 'CN=Ivirius Community'
$previousPassword = $env:PackageCertificatePassword
$subAppsCert = $null
$hubCert = $null
$producedArtifacts = [System.Collections.Generic.List[string]]::new()

try {
    if ($hasStoreOverride) {
        $originalHubManifest = [IO.File]::ReadAllText($hubManifestPath)
        [xml]$manifestXml = $originalHubManifest
        if (![string]::IsNullOrWhiteSpace($StoreIdentityName)) {
            $manifestXml.Package.Identity.Name = $StoreIdentityName.Trim()
        }
        if (![string]::IsNullOrWhiteSpace($StorePublisher)) {
            $manifestXml.Package.Identity.Publisher = $StorePublisher.Trim()
        }
        if (![string]::IsNullOrWhiteSpace($StorePublisherDisplayName)) {
            $manifestXml.Package.Properties.PublisherDisplayName = $StorePublisherDisplayName.Trim()
        }
        $manifestXml.Save($hubManifestPath)
    }

    [xml]$hubManifest = Get-Content -LiteralPath $hubManifestPath -Raw
    $hubPublisher = $hubManifest.Package.Identity.Publisher

    # MSBuild reads this property from its environment, keeping the password off the command line.
    $env:PackageCertificatePassword = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $password = ConvertTo-SecureString $env:PackageCertificatePassword -AsPlainText -Force

    $subAppsCert = New-TemporarySigningPfx -Subject $subAppsPublisher -FriendlyName 'Rebound sub-apps build signing' -Password $password
    Write-Host "Signing Rebound sub-apps with $subAppsPublisher ($($subAppsCert.Certificate.Thumbprint))"

    if ($Target -in 'Installer','All') {
        $hubCert = New-TemporarySigningPfx -Subject $hubPublisher -FriendlyName 'Rebound Hub sideload signing' -Password $password
        Write-Host "Signing Rebound Hub sideload bundle with $hubPublisher ($($hubCert.Certificate.Thumbprint))"
    }

    & "$PSScriptRoot/Build-DLLs.ps1" -Platforms $targetPlatforms

    foreach ($subDir in 'forge-assets','hub','store','installer') {
        $dir = Join-Path $stageRoot $subDir
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    }

    # Build arch-scoped sub-app MSIX bundles and export each package's .cer for CertificateCog.
    foreach ($arch in $targetPlatforms) {
        $archAssetsPackages = Join-Path $assets "Modding/Packages/$arch"
        if (Test-Path -LiteralPath $archAssetsPackages) {
            Remove-Item -LiteralPath $archAssetsPackages -Recurse -Force
        }
        $stagePackages = Join-Path $stageRoot "forge-assets/$arch/Modding/Packages"
        $stageDlls = Join-Path $stageRoot "forge-assets/$arch/Modding/DLLs"
        New-Item -ItemType Directory -Path $stagePackages, $stageDlls -Force | Out-Null

        foreach ($name in 'Rebound.About','Rebound.ControlPanel','Rebound.Cleanup','Rebound.ServiceHost','Rebound.Shell') {
            & "$PSScriptRoot/Build-CIPackage.ps1" -Name $name -OutputDirectory $assets `
                -CertificatePath $subAppsCert.PfxPath -Platform $arch -Configuration $Configuration
            Copy-Item -LiteralPath (Join-Path $assets "Modding/Packages/$arch/$name.msixbundle") `
                -Destination (Join-Path $stagePackages "$name.msixbundle") -Force
            Copy-Item -LiteralPath (Join-Path $assets "Modding/Packages/$arch/$name.cer") `
                -Destination (Join-Path $stagePackages "$name.cer") -Force
        }
        foreach ($hook in 'About','Launcher','Run') {
            Copy-Item -LiteralPath (Join-Path $assets "Modding/DLLs/Rebound.Forge.Hooks.$hook.$arch.dll") `
                -Destination $stageDlls -Force
        }

        if ($Target -in 'Installer','All') {
            $stageHub = Join-Path $stageRoot "hub/$arch"
            $installerOut = Join-Path $stageRoot "installer/$arch"
            New-Item -ItemType Directory -Path $stageHub -Force | Out-Null

            & "$PSScriptRoot/Build-CIPackage.ps1" -Name Rebound.Hub -OutputDirectory $installer `
                -CertificatePath $hubCert.PfxPath -Platform $arch -BuildMode SideloadOnly -Configuration $Configuration
            Copy-Item -LiteralPath (Join-Path $installer 'Rebound.Hub.msixbundle') -Destination $stageHub -Force
            Copy-Item -LiteralPath (Join-Path $installer 'Rebound.Hub.cer') -Destination $stageHub -Force

            & "$PSScriptRoot/Publish-Installer.ps1" -Platform $arch -OutputDirectory $installerOut -Configuration $Configuration
            $producedArtifacts.Add((Join-Path $installerOut 'Rebound.Installer.exe'))
        }
    }

    if ($Target -in 'Store','All') {
        $storePlatforms = if ($targetPlatforms.Count -eq 2) { 'x64|ARM64' } else { $targetPlatforms[0] }
        $stageStore = Join-Path $stageRoot 'store'
        & "$PSScriptRoot/Build-CIPackage.ps1" -Name Rebound.Hub -OutputDirectory $stageStore `
            -Platform $storePlatforms -BuildMode StoreUpload -Configuration $Configuration
        $producedArtifacts.Add((Join-Path $stageStore 'Rebound.Hub.msixupload'))
    }

    Write-Host "`nBuild completed ($Target, $($targetPlatforms -join ', '), $Configuration):" -ForegroundColor Green
    foreach ($artifact in $producedArtifacts) {
        Write-Host "  - $artifact"
    }
}
finally {
    $env:PackageCertificatePassword = $previousPassword
    Remove-TemporarySigningPfx -Handle $subAppsCert
    Remove-TemporarySigningPfx -Handle $hubCert
    if ($null -ne $originalHubManifest) {
        [IO.File]::WriteAllText($hubManifestPath, $originalHubManifest)
    }
}
