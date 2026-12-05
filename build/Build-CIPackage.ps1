[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Rebound.About','Rebound.ControlPanel','Rebound.Cleanup','Rebound.ServiceHost','Rebound.Shell','Rebound.Hub')]
    [string]$Name,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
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
if ($Name -eq 'Rebound.Hub') { & "$PSScriptRoot/Test-DistributionAssets.ps1" -AssetsDirectory $assets }
[xml]$manifest = Get-Content -LiteralPath (Join-Path $projectDirectory 'Package.appxmanifest') -Raw

# Preserve each package identity, including Cleanup's distinct Publisher.
$certificate = New-SelfSignedCertificate -Type Custom -Subject $manifest.Package.Identity.Publisher `
    -FriendlyName "$Name CI signing" -CertStoreLocation 'Cert:/CurrentUser/My' `
    -KeyAlgorithm RSA -KeyLength 2048 -KeyUsage DigitalSignature -HashAlgorithm SHA256 `
    -NotAfter (Get-Date).AddYears(1) `
    -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3','2.5.29.19={text}')
try {
    # Isolate this invocation so stale bundles cannot be selected from AppPackages.
    $packageDirectory = Join-Path $root "artifacts/ci/msix/$Name/$([guid]::NewGuid().ToString('N'))"
    $arguments = @(
        (Join-Path $projectDirectory "$Name.csproj"), '-restore', '-t:Build',
        '-p:Configuration=Release', '-p:Platform=x64', '-p:AppxBundle=Always',
        '-p:AppxBundlePlatforms=x64|ARM64', '-p:UapAppxPackageBuildMode=SideloadOnly',
        '-p:GenerateAppxPackageOnBuild=true', '-p:GenerateAppInstallerFile=false',
        "-p:SolutionDir=$root\", "-p:AppxPackageDir=$packageDirectory\",
        '-p:AppxPackageSigningEnabled=true', '-p:PackageCertificateKeyFile=',
        "-p:PackageCertificateThumbprint=$($certificate.Thumbprint)", '-verbosity:minimal', '-nologo'
    )
    & msbuild @arguments
    if ($LASTEXITCODE -ne 0) { throw "MSIX build failed for $Name." }
    $bundles = @(Get-ChildItem -LiteralPath $packageDirectory -Recurse -File -Filter '*.msixbundle')
    if ($bundles.Count -ne 1) { throw "Expected one $Name bundle, found $($bundles.Count)." }
    $signature = Get-AuthenticodeSignature -LiteralPath $bundles[0].FullName
    if ($signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
        throw "The $Name bundle was not signed with this build's certificate."
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($bundles[0].FullName)
    try {
        $entry = $archive.GetEntry('AppxMetadata/AppxBundleManifest.xml')
        if (!$entry) { throw 'Bundle manifest is missing.' }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml]$bundleManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $architectures = @($bundleManifest.Bundle.Packages.Package | Where-Object Type -eq 'application' | ForEach-Object Architecture)
        foreach ($architecture in 'x64','arm64') {
            if ($architecture -notin $architectures) { throw "$Name bundle is missing $architecture." }
        }
    }
    finally { $archive.Dispose() }
    $destination = if ($Name -eq 'Rebound.Hub') { $OutputDirectory } else { Join-Path $OutputDirectory 'Modding/Packages' }
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Copy-Item -LiteralPath $bundles[0].FullName -Destination (Join-Path $destination "$Name.msixbundle") -Force
    Export-Certificate -Cert $certificate -FilePath (Join-Path $destination "$Name.cer") | Out-Null
    if ($Name -eq 'Rebound.Hub') {
        $certificates = Join-Path $destination 'Certificates'
        New-Item -ItemType Directory -Path $certificates -Force | Out-Null
        Copy-Item -Path "$assets/Modding/Packages/*.cer" -Destination $certificates -Force
    }
}
finally { Remove-Item -LiteralPath "Cert:/CurrentUser/My/$($certificate.Thumbprint)" -DeleteKey }
