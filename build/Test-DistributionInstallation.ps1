[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$hub = Join-Path $root 'eng/Rebound.Installer'
$components = Join-Path $root 'src/core/forge/Rebound.Forge.Assets/Modding/Packages/x64'
$storeUpload = Join-Path $root 'artifacts/ci/store/Rebound.Hub.msixupload'

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Assert-HubTitleBarIcon {
    param([IO.Compression.ZipArchive]$Archive, [string]$IconName, [string]$Label)

    $titleBarIcon = $Archive.GetEntry('Assets/AppIcons/HubIcon.ico')
    if (!$titleBarIcon) { throw "$Label is missing Assets/AppIcons/HubIcon.ico." }
    $expected = $Archive.GetEntry("Assets/AppIcons/$IconName").Open()
    $actual = $titleBarIcon.Open()
    try {
        if ((Get-FileHash -InputStream $actual).Hash -ne (Get-FileHash -InputStream $expected).Hash) {
            throw "$Label title bar icon does not match $IconName."
        }
    }
    finally { $expected.Dispose(); $actual.Dispose() }
}

$hubBundlePath = Join-Path $hub 'Rebound.Hub.msixbundle'
$hubPackageName = $null
$hubPublisher = $null
$hubBundleZip = [IO.Compression.ZipFile]::OpenRead($hubBundlePath)
try {
    $bmEntry = $hubBundleZip.GetEntry('AppxMetadata/AppxBundleManifest.xml')
    if (!$bmEntry) { throw 'Staged Rebound.Hub.msixbundle manifest is missing.' }
    $bmReader = [IO.StreamReader]::new($bmEntry.Open())
    try { [xml]$bmXml = $bmReader.ReadToEnd() } finally { $bmReader.Dispose() }
    $x64Pkg = $bmXml.Bundle.Packages.Package | Where-Object { $_.Type -eq 'application' -and $_.Architecture -ieq 'x64' } | Select-Object -First 1
    if (!$x64Pkg) { throw 'Staged Rebound.Hub.msixbundle does not contain an x64 package.' }
    $tempHubMsix = Join-Path ([IO.Path]::GetTempPath()) "rebound-hub-id-$([guid]::NewGuid().ToString('N')).msix"
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($hubBundleZip.GetEntry($x64Pkg.FileName), $tempHubMsix, $true)
        $innerZip = [IO.Compression.ZipFile]::OpenRead($tempHubMsix)
        try {
            $appxEntry = $innerZip.GetEntry('AppxManifest.xml')
            $appxReader = [IO.StreamReader]::new($appxEntry.Open())
            try { [xml]$appxXml = $appxReader.ReadToEnd() } finally { $appxReader.Dispose() }
            $hubPackageName = $appxXml.Package.Identity.Name
            $hubPublisher = $appxXml.Package.Identity.Publisher
            if ($hubPackageName -ne 'Rebound.Hub' -or $hubPublisher -ne 'CN=Ivirius Community') {
                throw 'The installer Hub must use the local Rebound.Hub / CN=Ivirius Community identity.'
            }
            if ('rebound-hub' -notin @($appxXml.Package.Applications.Application.Extensions.Extension.Protocol.Name)) {
                throw 'The local Hub must register rebound-hub:.'
            }
            if ($appxXml.Package.Applications.Application.EntryPoint -cne 'Windows.FullTrustApplication') {
                throw 'The local Hub must use the case-sensitive desktop entry point for protocol activation.'
            }
            if (!$innerZip.GetEntry('Assets/AppIcons/ReboundHub.ico') -or $innerZip.GetEntry('Assets/AppIcons/ReboundHubStore.ico')) {
                throw 'The installer Hub must contain only the local Hub icon.'
            }
            Assert-HubTitleBarIcon -Archive $innerZip -IconName 'ReboundHub.ico' -Label 'Local Hub'
        }
        finally { $innerZip.Dispose() }
    }
    finally {
        if (Test-Path -LiteralPath $tempHubMsix) { Remove-Item -LiteralPath $tempHubMsix -Force }
    }
}
finally { $hubBundleZip.Dispose() }

$componentNames = @('Rebound.About','Rebound.ControlPanel','Rebound.Cleanup','Rebound.ServiceHost','Rebound.Shell')
$allNames = @($hubPackageName) + $componentNames

if (@(Get-AppxPackage | Where-Object Name -in $allNames).Count) {
    throw 'Installation testing requires a clean account without Rebound packages.'
}

$hubCertificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $hub 'Rebound.Hub.cer'))
$hubMachineTrust = "Cert:/LocalMachine/TrustedPeople/$($hubCertificate.Thumbprint)"
$hubUserTrust = "Cert:/CurrentUser/TrustedPeople/$($hubCertificate.Thumbprint)"
if ((Test-Path -LiteralPath $hubMachineTrust) -or (Test-Path -LiteralPath $hubUserTrust)) {
    throw 'Installation testing requires a previously untrusted Hub build certificate.'
}

$componentCertThumbprints = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

try {
    # Regression: CurrentUser trust alone must not be mistaken for MSIX deployment trust.
    Import-Certificate -FilePath (Join-Path $hub 'Rebound.Hub.cer') -CertStoreLocation Cert:/CurrentUser/TrustedPeople | Out-Null
    $failedAsExpected = $false
    try { Add-AppxPackage -Path (Join-Path $hub 'Rebound.Hub.msixbundle') }
    catch {
        if ($_.Exception.Message -notmatch '0x800B0109') { throw }
        $failedAsExpected = $true
    }
    if (!$failedAsExpected) { throw 'Unexpected Hub installation success with CurrentUser trust alone.' }
    Remove-Item -LiteralPath $hubUserTrust

    # EXE installer trusts only Rebound.Hub.cer into LocalMachine/TrustedPeople.
    $installer = Join-Path $root 'artifacts/ci/installer/x64/Rebound.Installer.exe'
    $process = Start-Process -FilePath $installer -ArgumentList '--trust-certificate' -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $hubMachineTrust)) {
        throw 'The installer did not trust the embedded Hub certificate in LocalMachine/TrustedPeople.'
    }

    $hubBundlePath = Join-Path $hub 'Rebound.Hub.msixbundle'
    $hubSig = Get-AuthenticodeSignature -LiteralPath $hubBundlePath
    if ($hubSig.Status -ne 'Valid' -or $hubSig.SignerCertificate.Thumbprint -ne $hubCertificate.Thumbprint) {
        throw 'Rebound.Hub does not have a valid signature from Rebound.Hub.cer.'
    }
    Add-AppxPackage -Path $hubBundlePath
    $hubPackage = Get-AppxPackage -Name $hubPackageName
    if (!$hubPackage -or $hubPackage.Publisher -ne $hubPublisher -or $hubPackage.SignatureKind -ne 'Developer') {
        throw "Rebound.Hub was not deployed with expected identity '$hubPackageName' / '$hubPublisher'."
    }
    Write-Host "Installed $($hubPackage.PackageFullName) from the signed Hub bundle."

    # Verify sub-apps use their own certificate (must fail before CertificateCog trusts their .cer).
    $aboutBundlePath = Join-Path $components 'Rebound.About.msixbundle'
    $subAppUntrustedAsExpected = $false
    try { Add-AppxPackage -Path $aboutBundlePath }
    catch {
        if ($_.Exception.Message -notmatch '0x800B0109') { throw }
        $subAppUntrustedAsExpected = $true
    }
    if (!$subAppUntrustedAsExpected) {
        throw 'Expected Rebound.About to fail before trusting its package certificate.'
    }

    # Trust each sub-app certificate into LocalMachine/TrustedPeople (same mechanism as CertificateCog) and deploy.
    foreach ($name in $componentNames) {
        $bundlePath = Join-Path $components "$name.msixbundle"
        $cerPath = Join-Path $components "$name.cer"
        if (!(Test-Path -LiteralPath $cerPath -PathType Leaf)) {
            throw "Missing certificate for ${name}: $cerPath"
        }

        $compCert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cerPath)
        try {
            $thumbprint = $compCert.Thumbprint
            $compTrustPath = "Cert:/LocalMachine/TrustedPeople/$thumbprint"
            if (!(Test-Path -LiteralPath $compTrustPath)) {
                Import-Certificate -FilePath $cerPath -CertStoreLocation Cert:/LocalMachine/TrustedPeople | Out-Null
            }
            [void]$componentCertThumbprints.Add($thumbprint)

            $signature = Get-AuthenticodeSignature -LiteralPath $bundlePath
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $thumbprint) {
                throw "$name does not have a valid signature matching $name.cer."
            }
        }
        finally { $compCert.Dispose() }

        Add-AppxPackage -Path $bundlePath
        $package = Get-AppxPackage -Name $name
        if (!$package -or $package.Publisher -ne 'CN=Ivirius Community' -or $package.SignatureKind -ne 'Developer') {
            throw "$name was not deployed with the expected publisher and signature."
        }
        Write-Host "Installed $($package.PackageFullName) after trusting $name.cer."
    }

    # Verify Microsoft Store .msixupload bundle contains both x64 and arm64 with arch-matched sub-packages + certs.
    if (!(Test-Path -LiteralPath $storeUpload -PathType Leaf)) {
        throw "Store upload artifact not found at $storeUpload."
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $tempDir = Join-Path ([IO.Path]::GetTempPath()) "rebound-store-verify-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
    try {
        $uploadZip = [IO.Compression.ZipFile]::OpenRead($storeUpload)
        try {
            $bundleEntry = $uploadZip.Entries | Where-Object { $_.Name -like '*.msixbundle' } | Select-Object -First 1
            if (!$bundleEntry) { throw 'Store .msixupload does not contain an .msixbundle.' }
            $extractedBundle = Join-Path $tempDir $bundleEntry.Name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($bundleEntry, $extractedBundle, $true)
        }
        finally { $uploadZip.Dispose() }

        $bundleZip = [IO.Compression.ZipFile]::OpenRead($extractedBundle)
        try {
            $manifestEntry = $bundleZip.GetEntry('AppxMetadata/AppxBundleManifest.xml')
            $reader = [IO.StreamReader]::new($manifestEntry.Open())
            try { [xml]$bm = $reader.ReadToEnd() } finally { $reader.Dispose() }
            $appPackages = @($bm.Bundle.Packages.Package | Where-Object Type -eq 'application')
            foreach ($arch in 'x64','arm64') {
                $pkgNode = $appPackages | Where-Object { $_.Architecture.ToLowerInvariant() -eq $arch } | Select-Object -First 1
                if (!$pkgNode) { throw "Store .msixbundle is missing architecture $arch." }
                $innerMsixEntry = $bundleZip.GetEntry($pkgNode.FileName)
                if (!$innerMsixEntry) { throw "Store .msixbundle entry $($pkgNode.FileName) missing." }
                $extractedMsix = Join-Path $tempDir $pkgNode.FileName
                [IO.Compression.ZipFileExtensions]::ExtractToFile($innerMsixEntry, $extractedMsix, $true)
                $msixZip = [IO.Compression.ZipFile]::OpenRead($extractedMsix)
                try {
                    $identityReader = [IO.StreamReader]::new($msixZip.GetEntry('AppxManifest.xml').Open())
                    try { [xml]$storeManifest = $identityReader.ReadToEnd() } finally { $identityReader.Dispose() }
                    $expectedStoreName = if ($env:REBOUND_STORE_IDENTITY_NAME) { $env:REBOUND_STORE_IDENTITY_NAME.Trim() } else { '464IviriusCompany.45256B36D156E' }
                    $expectedStorePublisher = if ($env:REBOUND_STORE_PUBLISHER) { $env:REBOUND_STORE_PUBLISHER.Trim() } else { 'CN=91E1A7C5-C41F-4993-AD44-EB2CF692BD6B' }
                    if ($storeManifest.Package.Identity.Name -ne $expectedStoreName -or $storeManifest.Package.Identity.Publisher -ne $expectedStorePublisher) {
                        throw "Store $arch Hub has an unexpected Store identity."
                    }
                    if ($storeManifest.Package.Identity.Name -eq $hubPackageName -or $storeManifest.Package.Identity.Publisher -eq $hubPublisher) {
                        throw "Store $arch Hub must have a separate identity from the installer Hub."
                    }
                    if ('rebound-hub' -notin @($storeManifest.Package.Applications.Application.Extensions.Extension.Protocol.Name)) {
                        throw "Store $arch Hub must register rebound-hub:."
                    }
                    if ($storeManifest.Package.Applications.Application.EntryPoint -cne 'Windows.FullTrustApplication') {
                        throw "Store $arch Hub must use the case-sensitive desktop entry point for protocol activation."
                    }
                    foreach ($name in $componentNames) {
                        foreach ($ext in 'msixbundle','cer') {
                            $expectedPath = "Modding/Packages/$name.$ext"
                            if (!$msixZip.GetEntry($expectedPath)) {
                                throw "Store $arch Hub .msix is missing $expectedPath."
                            }
                        }
                    }
                    if (!$msixZip.GetEntry('Assets/AppIcons/ReboundHubStore.ico')) {
                        throw "Store $arch Hub .msix is missing Assets/AppIcons/ReboundHubStore.ico."
                    }
                    if ($msixZip.GetEntry('Assets/AppIcons/ReboundHub.ico')) {
                        throw "Store $arch Hub .msix unexpectedly contains sideload Assets/AppIcons/ReboundHub.ico."
                    }
                    Assert-HubTitleBarIcon -Archive $msixZip -IconName 'ReboundHubStore.ico' -Label "Store $arch Hub"
                    $storeLogoEntry = $msixZip.GetEntry('Assets/Package/StoreLogo.scale-200.png')
                    if (!$storeLogoEntry) {
                        throw "Store $arch Hub .msix is missing Assets/Package/StoreLogo.scale-200.png."
                    }
                    $expectedStoreLogo = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot '../src/system/Rebound.Hub/Assets/PackageStore/StoreLogo.scale-200.png'))
                    $actualStream = $storeLogoEntry.Open()
                    $ms = [IO.MemoryStream]::new()
                    try { $actualStream.CopyTo($ms) } finally { $actualStream.Dispose() }
                    $actualStoreLogo = $ms.ToArray()
                    $ms.Dispose()
                    if ($actualStoreLogo.Length -ne $expectedStoreLogo.Length -or -not [System.Linq.Enumerable]::SequenceEqual($actualStoreLogo, $expectedStoreLogo)) {
                        throw "Store $arch Hub .msix Assets/Package/StoreLogo.scale-200.png does not match Assets/PackageStore."
                    }
                }
                finally { $msixZip.Dispose() }
                Write-Host "Verified Store $arch slice ($($pkgNode.FileName)) contains all 5 sub-app bundles, certificates, and Store icon assets."
            }

            $scale400Node = @($bm.Bundle.Packages.Package | Where-Object { $_.Type -eq 'resource' -and $_.FileName -like '*scale-400*' }) | Select-Object -First 1
            if ($scale400Node) {
                $scale400Entry = $bundleZip.GetEntry($scale400Node.FileName)
                if (!$scale400Entry) { throw "Store .msixbundle entry $($scale400Node.FileName) missing." }
                $extractedScale400 = Join-Path $tempDir $scale400Node.FileName
                [IO.Compression.ZipFileExtensions]::ExtractToFile($scale400Entry, $extractedScale400, $true)
                $scale400Zip = [IO.Compression.ZipFile]::OpenRead($extractedScale400)
                try {
                    $scale400LogoEntry = $scale400Zip.GetEntry('Assets/Package/StoreLogo.scale-400.png')
                    if (!$scale400LogoEntry) {
                        throw "Store scale-400 resource .msix is missing Assets/Package/StoreLogo.scale-400.png."
                    }
                    $expected400 = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot '../src/system/Rebound.Hub/Assets/PackageStore/StoreLogo.scale-400.png'))
                    $s400 = $scale400LogoEntry.Open()
                    $ms400 = [IO.MemoryStream]::new()
                    try { $s400.CopyTo($ms400) } finally { $s400.Dispose() }
                    $actual400 = $ms400.ToArray()
                    $ms400.Dispose()
                    if ($actual400.Length -ne $expected400.Length -or -not [System.Linq.Enumerable]::SequenceEqual($actual400, $expected400)) {
                        throw "Store scale-400 resource .msix Assets/Package/StoreLogo.scale-400.png does not match Assets/PackageStore."
                    }
                }
                finally { $scale400Zip.Dispose() }
                Write-Host "Verified Store scale-400 resource package ($($scale400Node.FileName)) matches Assets/PackageStore."
            }
        }
        finally { $bundleZip.Dispose() }
    }
    finally {
        if (Test-Path -LiteralPath $tempDir) { Remove-Item -LiteralPath $tempDir -Recurse -Force }
    }
}
finally {
    try {
        if (Test-Path -LiteralPath $hubUserTrust) { Remove-Item -LiteralPath $hubUserTrust }
    }
    catch { Write-Warning "Failed to remove user trust certificate: $_" }

    try {
        $installed = @(Get-AppxPackage | Where-Object Name -in $allNames)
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
        if (Test-Path -LiteralPath $hubMachineTrust) { Remove-Item -LiteralPath $hubMachineTrust }
    }
    catch { Write-Warning "Failed to remove Hub machine trust certificate: $_" }

    foreach ($thumbprint in $componentCertThumbprints) {
        try {
            $path = "Cert:/LocalMachine/TrustedPeople/$thumbprint"
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
        }
        catch { Write-Warning "Failed to remove component trust certificate ${thumbprint}: $_" }
    }

    $hubCertificate.Dispose()
}
