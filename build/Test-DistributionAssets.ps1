[CmdletBinding()]
param(
    [string]$AssetsDirectory = "$PSScriptRoot/../src/core/forge/Rebound.Forge.Assets",
    [ValidateSet('x64','ARM64','x64|ARM64')]
    [string]$Platform = 'x64|ARM64'
)

$ErrorActionPreference = 'Stop'
$targetPlatforms = @($Platform.Split('|'))
$expectedArchitectures = @($targetPlatforms | ForEach-Object { $_.ToLowerInvariant() })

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
foreach ($app in 'About', 'ControlPanel', 'Cleanup', 'ServiceHost', 'Shell') {
    $file = Join-Path $AssetsDirectory "Modding/Packages/Rebound.$app.msixbundle"
    if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
        throw "Missing packaged Forge asset: $file"
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($file)
    try {
        $entry = $archive.GetEntry('AppxMetadata/AppxBundleManifest.xml')
        if (!$entry) { throw "Bundle manifest is missing in $file" }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml]$bundleManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $architectures = @($bundleManifest.Bundle.Packages.Package | Where-Object Type -eq 'application' | ForEach-Object { $_.Architecture.ToLowerInvariant() })
        foreach ($architecture in $expectedArchitectures) {
            if ($architecture -notin $architectures) { throw "Rebound.$app bundle is missing $architecture." }
        }
        foreach ($architecture in $architectures) {
            if ($architecture -notin $expectedArchitectures) { throw "Rebound.$app bundle contains unexpected architecture $architecture." }
        }
    }
    finally { $archive.Dispose() }
}
