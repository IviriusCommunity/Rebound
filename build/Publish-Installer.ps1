[CmdletBinding()]
param([ValidateSet('x64','ARM64')][string]$Platform = 'x64')

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$output = Join-Path $root "artifacts/ci/installer/$Platform"
$rid = if ($Platform -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }
$installer = Join-Path $root 'eng/Rebound.Installer'
foreach ($asset in @('Rebound.Hub.msixbundle','Rebound.Hub.cer') +
    @('About','ControlPanel','Cleanup','ServiceHost','Shell' | ForEach-Object { "Certificates/Rebound.$_.cer" })) {
    if (!(Test-Path -LiteralPath (Join-Path $installer $asset) -PathType Leaf)) {
        throw "Missing installer asset: $asset. Build and stage the signed Hub first."
    }
}
& dotnet publish (Join-Path $installer 'Rebound.Installer.csproj') -c Release -r $rid `
    "-p:Platform=$Platform" -p:DebugType=None -p:DebugSymbols=false -o $output
if ($LASTEXITCODE -ne 0) { throw "Installer publication failed for $Platform." }
if (!(Test-Path -LiteralPath (Join-Path $output 'Rebound.Installer.exe') -PathType Leaf)) {
    throw 'Installer executable was not produced.'
}
$sidecars = @(Get-ChildItem -LiteralPath $output -File | Where-Object Extension -notin '.exe','.pdb')
if ($sidecars) { throw "Installer needs unexpected sidecar files: $($sidecars.Name -join ', ')" }
