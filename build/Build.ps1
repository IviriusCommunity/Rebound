[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$assets = Join-Path $root 'src/core/forge/Rebound.Forge.Assets'
$installer = Join-Path $root 'eng/Rebound.Installer'

$global:LASTEXITCODE = 0
& "$PSScriptRoot/Update-Versions.ps1"
if ($LASTEXITCODE -ne 0) { throw 'Version update failed.' }

# One temporary PFX signs every application and the Hub.
$pfxPath = Join-Path ([IO.Path]::GetTempPath()) "Rebound.$([guid]::NewGuid().ToString('N')).pfx"
$previousPassword = $env:PackageCertificatePassword
$certificate = New-SelfSignedCertificate -Type Custom -Subject 'CN=Ivirius Community' `
    -FriendlyName 'Rebound build signing' -CertStoreLocation 'Cert:/CurrentUser/My' `
    -KeyAlgorithm RSA -KeyLength 2048 -KeyUsage DigitalSignature -HashAlgorithm SHA256 `
    -NotAfter (Get-Date).AddYears(1) `
    -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3','2.5.29.19={text}')
try {
    # MSBuild reads this property from its environment, keeping the password off the command line.
    $env:PackageCertificatePassword = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $password = ConvertTo-SecureString $env:PackageCertificatePassword -AsPlainText -Force
    Export-PfxCertificate -Cert $certificate -FilePath $pfxPath -Password $password | Out-Null
    Write-Host "Signing the complete distribution from one PFX ($($certificate.Thumbprint))"
    & "$PSScriptRoot/Build-DLLs.ps1"

    $stageRoot = Join-Path $root 'artifacts/ci'
    foreach ($dir in (Join-Path $stageRoot 'forge-assets'), (Join-Path $stageRoot 'hub')) {
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    }

    # Build ARM64 first so x64 remains staged in the working tree for x64 installation tests.
    foreach ($platform in 'ARM64','x64') {
        $stagePackages = Join-Path $stageRoot "forge-assets/$platform/Modding/Packages"
        $stageDlls = Join-Path $stageRoot "forge-assets/$platform/Modding/DLLs"
        $stageHub = Join-Path $stageRoot "hub/$platform"
        New-Item -ItemType Directory -Path $stagePackages, $stageDlls, $stageHub -Force | Out-Null

        foreach ($name in 'Rebound.About','Rebound.ControlPanel','Rebound.Cleanup','Rebound.ServiceHost','Rebound.Shell') {
            & "$PSScriptRoot/Build-CIPackage.ps1" -Name $name -OutputDirectory $assets `
                -CertificatePath $pfxPath -Platform $platform
            Copy-Item -LiteralPath (Join-Path $assets "Modding/Packages/$name.msixbundle") `
                -Destination (Join-Path $stagePackages "$name.msixbundle") -Force
        }
        foreach ($hook in 'About','Launcher','Run') {
            Copy-Item -LiteralPath (Join-Path $assets "Modding/DLLs/Rebound.Forge.Hooks.$hook.$platform.dll") `
                -Destination $stageDlls -Force
        }
        & "$PSScriptRoot/Build-CIPackage.ps1" -Name Rebound.Hub -OutputDirectory $installer `
            -CertificatePath $pfxPath -Platform $platform
        Copy-Item -LiteralPath (Join-Path $installer 'Rebound.Hub.msixbundle') -Destination $stageHub -Force
        Copy-Item -LiteralPath (Join-Path $installer 'Rebound.Hub.cer') -Destination $stageHub -Force
        & "$PSScriptRoot/Publish-Installer.ps1" -Platform $platform
    }
}
finally {
    $env:PackageCertificatePassword = $previousPassword
    if (Test-Path -LiteralPath $pfxPath) { Remove-Item -LiteralPath $pfxPath -Force }
    $certPath = "Cert:/CurrentUser/My/$($certificate.Thumbprint)"
    if (Test-Path -LiteralPath $certPath) { Remove-Item -LiteralPath $certPath -DeleteKey }
}
