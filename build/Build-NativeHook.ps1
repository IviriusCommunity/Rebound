[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceDirectory)

$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -ne 0 -or !$vs) { throw 'Visual Studio C++ build tools were not found.' }
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvarsall.bat'
$cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source
if (!$cmake) { $cmake = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe' }
$ninja = (Get-Command ninja -ErrorAction SilentlyContinue).Source
if (!$ninja) { $ninja = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/Ninja/ninja.exe' }
foreach ($tool in @($vcvars, $cmake, $ninja)) {
    if (!(Test-Path -LiteralPath $tool -PathType Leaf)) { throw "Required build tool not found: $tool" }
}

Push-Location $SourceDirectory
try {
    foreach ($build in @(@{Name='x64'; VcArch='x64'}, @{Name='ARM64'; VcArch='x64_arm64'})) {
        $directory = "build/$($build.Name)"
        $command = @(
            "call `"$vcvars`" $($build.VcArch)",
            "`"$cmake`" -S . -B `"$directory`" -G Ninja -DCMAKE_BUILD_TYPE=Release -DCMAKE_MAKE_PROGRAM=`"$ninja`"",
            "`"$cmake`" --build `"$directory`" --config Release"
        ) -join ' && '
        & cmd.exe /d /c $command
        if ($LASTEXITCODE -ne 0) { throw "Native build failed for $SourceDirectory ($($build.Name))." }
    }
}
finally { Pop-Location }
