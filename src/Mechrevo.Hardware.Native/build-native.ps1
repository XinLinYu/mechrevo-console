$ErrorActionPreference = 'Stop'

function Resolve-ClangPlusPlus {
    if (-not [string]::IsNullOrWhiteSpace($env:MECHREVO_CLANGXX) -and (Test-Path $env:MECHREVO_CLANGXX)) {
        return $env:MECHREVO_CLANGXX
    }
    $cmd = Get-Command clang++ -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $fallbacks = @(
        'C:\msys64\ucrt64\bin\clang++.exe',
        'C:\msys64\mingw64\bin\clang++.exe'
    )
    foreach ($candidate in $fallbacks) {
        if (Test-Path $candidate) { return $candidate }
    }
    return $null
}

function Resolve-VsDevCmd {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $installPath = (& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1)
        if (-not [string]::IsNullOrWhiteSpace($installPath)) {
            $devCmd = Join-Path $installPath 'Common7\Tools\VsDevCmd.bat'
            if (Test-Path $devCmd) { return $devCmd }
        }
    }
    return $null
}

$srcDir = $PSScriptRoot
$outDir = Join-Path $srcDir 'bin\x64\Release'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$outDll = Join-Path $outDir 'Mechrevo.Hardware.Native.dll'
$srcCpp = Join-Path $srcDir 'MechrevoNative.cpp'

$clang = Resolve-ClangPlusPlus
if ($clang) {
    Write-Host "Building native DLL with clang++: $clang" -ForegroundColor Cyan
    & $clang -std=c++20 -O2 -shared -static-libgcc -static-libstdc++ `
      -DUNICODE -D_UNICODE `
      -o $outDll `
      $srcCpp `
      -lsetupapi -ladvapi32 -lkernel32
    if ($LASTEXITCODE -ne 0) { throw "clang++ build failed (exit $LASTEXITCODE)." }
} else {
    $vsDevCmd = Resolve-VsDevCmd
    if (-not $vsDevCmd) {
        throw "Missing C++20 compiler (clang++ or Visual Studio MSVC cl.exe). Install LLVM-MinGW / MSYS2 UCRT64 clang++ or VS C++ Desktop Build Tools."
    }
    Write-Host "clang++ not found; building native DLL with MSVC via: $vsDevCmd" -ForegroundColor Yellow
    $objPath = Join-Path $outDir 'MechrevoNative.obj'
    $cmdLine = "`"$vsDevCmd`" -arch=amd64 -host_arch=amd64 -no_logo && cl.exe /nologo /std:c++20 /O2 /MT /EHsc /LD /DUNICODE /D_UNICODE /Fo:`"$objPath`" /Fe:`"$outDll`" `"$srcCpp`" /link /NOLOGO setupapi.lib advapi32.lib kernel32.lib"
    & cmd.exe /c $cmdLine
    if ($LASTEXITCODE -ne 0) { throw "MSVC cl.exe build failed (exit $LASTEXITCODE)." }
    foreach ($tempExt in @('.obj', '.exp', '.lib')) {
        $p = Join-Path $outDir ("Mechrevo.Hardware.Native$tempExt")
        if (Test-Path $p) { Remove-Item -Force $p }
    }
    if (Test-Path $objPath) { Remove-Item -Force $objPath }
}

if (-not (Test-Path $outDll)) { throw "Failed to emit $outDll" }
Get-Item $outDll | Select-Object FullName, Length, LastWriteTime
