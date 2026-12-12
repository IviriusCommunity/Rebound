[CmdletBinding()]
param([ValidateSet('x64','ARM64')][string]$Platform = 'x64')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$output = Join-Path $root "artifacts/injection-tests/native/$Platform"
New-Item -ItemType Directory -Path $output -Force | Out-Null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvarsall.bat'
$architecture = if ($Platform -eq 'ARM64') { 'x64_arm64' } else { 'x64' }
Push-Location $output
try {
    $source = Join-Path $PSScriptRoot 'native'
    & cmd.exe /d /c "call `"$vcvars`" $architecture && cl /nologo /O2 /EHsc /std:c++20 `"$source/target.cpp`" /Fe:Rebound.Injection.Target.exe /link /SUBSYSTEM:WINDOWS shell32.lib user32.lib && cl /nologo /O2 /EHsc /std:c++20 /LD `"$source/probe.cpp`" /Fe:Rebound.Injection.Probe.dll && cl /nologo /O2 /LD `"$source/slow.cpp`" /Fe:Rebound.Injection.Slow.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Native injection test build failed.' }
}
finally { Pop-Location }
