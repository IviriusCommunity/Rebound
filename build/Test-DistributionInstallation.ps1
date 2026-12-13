[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$hub = Join-Path $root 'eng/Rebound.Installer'
$components = Join-Path $root 'src/core/forge/Rebound.Forge.Assets/Modding/Packages'
$names = 'Rebound.Hub','Rebound.About','Rebound.ControlPanel','Rebound.Cleanup','Rebound.ServiceHost','Rebound.Shell'
if (@(Get-AppxPackage | Where-Object Name -in $names).Count) {
    throw 'Installation testing requires a clean account without Rebound packages.'
}
$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $hub 'Rebound.Hub.cer'))
$machineTrust = "Cert:/LocalMachine/TrustedPeople/$($certificate.Thumbprint)"
$userTrust = "Cert:/CurrentUser/TrustedPeople/$($certificate.Thumbprint)"
if ((Test-Path -LiteralPath $machineTrust) -or (Test-Path -LiteralPath $userTrust)) {
    throw 'Installation testing requires a previously untrusted build certificate.'
}
try {
    # Regression: CurrentUser trust alone must not be mistaken for MSIX deployment trust.
    Import-Certificate -FilePath (Join-Path $hub 'Rebound.Hub.cer') -CertStoreLocation Cert:/CurrentUser/TrustedPeople | Out-Null
    $failedAsExpected = $false
    try { Add-AppxPackage -Path (Join-Path $hub 'Rebound.Hub.msixbundle') }
    catch {
        if ($_.Exception.Message -notmatch '0x800B0109') { throw }
        $failedAsExpected = $true
    }
    if (!$failedAsExpected) { throw 'Unexpected installation success with CurrentUser trust alone.' }
    Remove-Item -LiteralPath $userTrust

    $installer = Join-Path $root 'artifacts/ci/installer/x64/Rebound.Installer.exe'
    $process = Start-Process -FilePath $installer -ArgumentList '--trust-certificate' -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $machineTrust)) {
        throw 'The installer did not trust the embedded Hub certificate in LocalMachine/TrustedPeople.'
    }
    foreach ($name in $names) {
        $path = Join-Path $(if ($name -eq 'Rebound.Hub') { $hub } else { $components }) "$name.msixbundle"
        $signature = Get-AuthenticodeSignature -LiteralPath $path
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
            throw "$name does not have a valid signature from the Hub certificate."
        }
        Add-AppxPackage -Path $path
        $package = Get-AppxPackage -Name $name
        if (!$package -or $package.Publisher -ne 'CN=Ivirius Community' -or $package.SignatureKind -ne 'Developer') {
            throw "$name was not deployed with the expected publisher and signature."
        }
        Write-Host "Installed $($package.PackageFullName) from the signed bundle."
    }
}
finally {
    try {
        if (Test-Path -LiteralPath $userTrust) { Remove-Item -LiteralPath $userTrust }
    }
    catch { Write-Warning "Failed to remove user trust certificate: $_" }

    try {
        $installed = @(Get-AppxPackage | Where-Object Name -in $names)
    }
    catch {
        Write-Warning "Failed to enumerate installed Rebound packages: $_"
        $installed = @()
    }
    foreach ($package in $installed) {
        try { Remove-AppxPackage -Package $package.PackageFullName }
        catch { Write-Warning "Failed to remove package $($package.PackageFullName): $_" }
    }

    try {
        if (Test-Path -LiteralPath $machineTrust) { Remove-Item -LiteralPath $machineTrust }
    }
    catch { Write-Warning "Failed to remove machine trust certificate: $_" }

    $certificate.Dispose()
}
