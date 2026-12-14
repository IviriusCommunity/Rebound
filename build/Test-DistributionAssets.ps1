[CmdletBinding()]
param(
    [string]$AssetsDirectory = "$PSScriptRoot/../src/core/forge/Rebound.Forge.Assets",
    [ValidateSet('x64','ARM64','x64|ARM64')]
    [string]$Platform = 'x64|ARM64'
)

$ErrorActionPreference = 'Stop'
$targetPlatforms = @($Platform.Split('|'))

foreach ($architecture in 'x64', 'ARM64') {
    $minhook = Join-Path $AssetsDirectory "Libs/minhook-detours.$architecture.Release.dll"
    if (!(Test-Path -LiteralPath $minhook -PathType Leaf) -or (Get-Item -LiteralPath $minhook).Length -eq 0) {
        throw "Missing MinHook-Detours runtime asset: $minhook"
    }
}
foreach ($hook in 'About', 'Launcher', 'Run') {
    foreach ($architecture in $targetPlatforms) {
        $file = Join-Path $AssetsDirectory "Modding/DLLs/Rebound.Forge.Hooks.$hook.$architecture.dll"
        if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
            throw "Missing native Forge asset: $file"
        }
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($targetPlatform in $targetPlatforms) {
    $expectedArch = $targetPlatform.ToLowerInvariant()
    foreach ($app in 'About', 'ControlPanel', 'Cleanup', 'ServiceHost', 'Shell') {
        $bundleFile = Join-Path $AssetsDirectory "Modding/Packages/$targetPlatform/Rebound.$app.msixbundle"
        $certFile = Join-Path $AssetsDirectory "Modding/Packages/$targetPlatform/Rebound.$app.cer"
        if (!(Test-Path -LiteralPath $bundleFile -PathType Leaf) -or (Get-Item -LiteralPath $bundleFile).Length -eq 0) {
            throw "Missing packaged Forge asset: $bundleFile"
        }
        if (!(Test-Path -LiteralPath $certFile -PathType Leaf) -or (Get-Item -LiteralPath $certFile).Length -eq 0) {
            throw "Missing Forge package certificate: $certFile"
        }

        $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($certFile)
        try {
            $sig = Get-AuthenticodeSignature -LiteralPath $bundleFile
            if (!$sig.SignerCertificate -or $sig.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
                throw "Rebound.$app ($targetPlatform) bundle signature does not match $certFile."
            }
        }
        finally { $cert.Dispose() }

        $archive = [IO.Compression.ZipFile]::OpenRead($bundleFile)
        try {
            $entry = $archive.GetEntry('AppxMetadata/AppxBundleManifest.xml')
            if (!$entry) { throw "Bundle manifest is missing in $bundleFile" }
            $reader = [IO.StreamReader]::new($entry.Open())
            try { [xml]$bundleManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
            $architectures = @($bundleManifest.Bundle.Packages.Package | Where-Object Type -eq 'application' | ForEach-Object { $_.Architecture.ToLowerInvariant() })
            if ($expectedArch -notin $architectures -or $architectures.Count -ne 1) {
                throw "Rebound.$app ($targetPlatform) bundle must contain only $expectedArch (found: $($architectures -join ', '))."
            }
        }
        finally { $archive.Dispose() }
    }
}
