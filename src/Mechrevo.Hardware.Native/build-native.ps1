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
    throw "Missing C++20 LLVM-MinGW compiler (clang++). Install LLVM-MinGW / MSYS2 UCRT64 clang++ into PATH or set `$env:MECHREVO_CLANGXX."
}

$clang = Resolve-ClangPlusPlus
$srcDir = $PSScriptRoot
$outDir = Join-Path $srcDir 'bin\x64\Release'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$outDll = Join-Path $outDir 'Mechrevo.Hardware.Native.dll'

& $clang -std=c++20 -O2 -shared -static-libgcc -static-libstdc++ `
  -DUNICODE -D_UNICODE `
  -o $outDll `
  (Join-Path $srcDir 'MechrevoNative.cpp') `
  -lsetupapi -ladvapi32 -lkernel32

if (-not (Test-Path $outDll)) { throw "Failed to emit $outDll" }
Get-Item $outDll | Select-Object FullName, Length, LastWriteTime
