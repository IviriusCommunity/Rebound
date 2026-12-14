[CmdletBinding()]
param(
    [ValidateSet('x64','ARM64')][string]$Platform = 'x64',
    [string]$OutputDirectory,
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$output = if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    Join-Path $root "artifacts/ci/installer/$Platform"
}
else {
    $OutputDirectory
}
$rid = if ($Platform -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }
$installer = Join-Path $root 'eng/Rebound.Installer'
foreach ($asset in 'Rebound.Hub.msixbundle','Rebound.Hub.cer') {
    if (!(Test-Path -LiteralPath (Join-Path $installer $asset) -PathType Leaf)) {
        throw "Missing installer asset: $asset. Build and stage the signed Hub first."
    }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$hubBundlePath = Join-Path $installer 'Rebound.Hub.msixbundle'
$expectedArch = $Platform.ToLowerInvariant()
$archive = [IO.Compression.ZipFile]::OpenRead($hubBundlePath)
try {
    $entry = $archive.GetEntry('AppxMetadata/AppxBundleManifest.xml')
    if (!$entry) { throw 'Staged Rebound.Hub bundle manifest is missing.' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml]$bundleManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $architectures = @($bundleManifest.Bundle.Packages.Package | Where-Object Type -eq 'application' | ForEach-Object { $_.Architecture.ToLowerInvariant() })
    if ($expectedArch -notin $architectures) {
        throw "Staged Rebound.Hub.msixbundle does not contain $expectedArch (found: $($architectures -join ', '))."
    }
}
finally { $archive.Dispose() }
& dotnet publish (Join-Path $installer 'Rebound.Installer.csproj') -c $Configuration -r $rid `
    "-p:Platform=$Platform" -p:DebugType=None -p:DebugSymbols=false -o $output
if ($LASTEXITCODE -ne 0) { throw "Installer publication failed for $Platform." }
if (!(Test-Path -LiteralPath (Join-Path $output 'Rebound.Installer.exe') -PathType Leaf)) {
    throw 'Installer executable was not produced.'
}
$sidecars = @(Get-ChildItem -LiteralPath $output -File | Where-Object Extension -notin '.exe','.pdb')
if ($sidecars) { throw "Installer needs unexpected sidecar files: $($sidecars.Name -join ', ')" }
