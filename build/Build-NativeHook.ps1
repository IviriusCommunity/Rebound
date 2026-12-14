[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceDirectory,
    [ValidateSet('x64','ARM64')][string[]]$Platforms = @('x64','ARM64')
)

$ErrorActionPreference = 'Stop'
$isArm64Host = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$requiredComponent = if ($isArm64Host -and ($Platforms -notcontains 'x64')) {
    'Microsoft.VisualStudio.Component.VC.Tools.ARM64'
}
else {
    'Microsoft.VisualStudio.Component.VC.Tools.x86.x64'
}
$vsMatches = @(& $vswhere -latest -products '*' -requires $requiredComponent -property installationPath)
if ($LASTEXITCODE -ne 0 -or $vsMatches.Count -eq 0 -or !$vsMatches[0]) { throw "Visual Studio C++ build tools ($requiredComponent) were not found." }
$vs = $vsMatches[0]
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvarsall.bat'
$cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source
if (!$cmake) { $cmake = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe' }
$ninja = (Get-Command ninja -ErrorAction SilentlyContinue).Source
if (!$ninja) { $ninja = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/Ninja/ninja.exe' }
foreach ($tool in @($vcvars, $cmake, $ninja)) {
    if (!(Test-Path -LiteralPath $tool -PathType Leaf)) { throw "Required build tool not found: $tool" }
}

$archMap = @{
    'x64'   = @{ Name = 'x64';   VcArch = if ($isArm64Host) { 'arm64_x64' } else { 'x64' } }
    'ARM64' = @{ Name = 'ARM64'; VcArch = if ($isArm64Host) { 'arm64' } else { 'x64_arm64' } }
}

Push-Location -LiteralPath $SourceDirectory
try {
    foreach ($platform in $Platforms) {
        $build = $archMap[$platform]
        $directory = "build/$($build.Name)"
        $scriptPath = Join-Path ([IO.Path]::GetTempPath()) "rebound-hook-$([guid]::NewGuid().ToString('N')).cmd"
        try {
            $lines = @(
                '@echo off'
                "call `"$vcvars`" $($build.VcArch)"
                'if errorlevel 1 exit /b %errorlevel%'
                "`"$cmake`" -S . -B `"$directory`" -G Ninja -DCMAKE_BUILD_TYPE=Release -DCMAKE_MAKE_PROGRAM=`"$ninja`""
                'if errorlevel 1 exit /b %errorlevel%'
                "`"$cmake`" --build `"$directory`" --config Release"
                'if errorlevel 1 exit /b %errorlevel%'
            )
            [IO.File]::WriteAllLines($scriptPath, $lines, [Text.UTF8Encoding]::new($false))
            & cmd.exe /d /c call $scriptPath
            if ($LASTEXITCODE -ne 0) { throw "Native build failed for $SourceDirectory ($($build.Name))." }
        }
        finally {
            if (Test-Path -LiteralPath $scriptPath) { Remove-Item -LiteralPath $scriptPath -Force }
        }
    }
}
finally { Pop-Location }
