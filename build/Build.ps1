[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$assets = Join-Path $root 'src/core/forge/Rebound.Forge.Assets'
$installer = Join-Path $root 'eng/Rebound.Installer'

$global:LASTEXITCODE = 0
& "$PSScriptRoot/Update-Versions.ps1"
if ($LASTEXITCODE -ne 0) { throw 'Version update failed.' }

# One runner and one certificate for every application and the Hub.
$certificate = New-SelfSignedCertificate -Type Custom -Subject 'CN=Ivirius Community' `
    -FriendlyName 'Rebound build signing' -CertStoreLocation 'Cert:/CurrentUser/My' `
    -KeyAlgorithm RSA -KeyLength 2048 -KeyUsage DigitalSignature -HashAlgorithm SHA256 `
    -NotAfter (Get-Date).AddYears(1) `
    -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3','2.5.29.19={text}')
try {
    Write-Host "Signing the complete distribution with $($certificate.Thumbprint)"
    & "$PSScriptRoot/Build-DLLs.ps1"
    foreach ($name in 'Rebound.About','Rebound.ControlPanel','Rebound.Cleanup','Rebound.ServiceHost','Rebound.Shell') {
        & "$PSScriptRoot/Build-CIPackage.ps1" -Name $name -OutputDirectory $assets `
            -CertificateThumbprint $certificate.Thumbprint
    }
    & "$PSScriptRoot/Build-CIPackage.ps1" -Name Rebound.Hub -OutputDirectory $installer `
        -CertificateThumbprint $certificate.Thumbprint
    foreach ($platform in 'x64','ARM64') {
        & "$PSScriptRoot/Publish-Installer.ps1" -Platform $platform
    }
}
finally { Remove-Item -LiteralPath "Cert:/CurrentUser/My/$($certificate.Thumbprint)" -DeleteKey }
