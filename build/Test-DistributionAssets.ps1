[CmdletBinding()]
param([string]$AssetsDirectory = "$PSScriptRoot/../src/core/forge/Rebound.Forge.Assets")

$ErrorActionPreference = 'Stop'
foreach ($hook in 'About', 'Launcher', 'Menus', 'Run') {
    foreach ($architecture in 'x64', 'ARM64') {
        $file = Join-Path $AssetsDirectory "Modding/DLLs/Rebound.Forge.Hooks.$hook.$architecture.dll"
        if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
            throw "Missing native Forge asset: $file"
        }
    }
}
foreach ($app in 'About', 'ControlPanel', 'Cleanup', 'ServiceHost', 'Shell') {
    foreach ($extension in 'msixbundle', 'cer') {
        $file = Join-Path $AssetsDirectory "Modding/Packages/Rebound.$app.$extension"
        if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
            throw "Missing packaged Forge asset: $file"
        }
    }
}
