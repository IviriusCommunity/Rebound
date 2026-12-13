[CmdletBinding()]
param(
    [ValidateSet('x64','ARM64')][string[]]$Platforms = @('x64','ARM64')
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$destination = Join-Path $root 'src/core/forge/Rebound.Forge.Assets/Modding/DLLs'
New-Item -ItemType Directory -Path $destination -Force | Out-Null

foreach ($hook in @(
    'Rebound.Forge.Hooks.About',
    'Rebound.Forge.Hooks.Launcher',
    # 'Rebound.Forge.Hooks.Menus', # Not production ready.
    'Rebound.Forge.Hooks.Run'
)) {
    $source = Join-Path $root "src/core/forge/hooks/$hook"
    & "$PSScriptRoot/Build-NativeHook.ps1" -SourceDirectory $source -Platforms $Platforms
    foreach ($architecture in $Platforms) {
        $dll = Join-Path $source "bin/$hook.$architecture.dll"
        if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Missing native output: $dll" }
        Copy-Item -LiteralPath $dll -Destination $destination -Force
    }
}
