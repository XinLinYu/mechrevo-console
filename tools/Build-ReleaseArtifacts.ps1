<#
.SYNOPSIS
  Builds all Mechrevo Console release artifacts locally or in CI:
  1. Compiles C++20 native bridge DLL (Mechrevo.Hardware.Native.dll)
  2. Runs xUnit tests (unless -SkipTests)
  3. Publishes Service, TrayOsd, and Console (x64 self-contained) into installer/stage
  4. Builds Inno Setup 6 installer: MechrevoConsole-Setup-v<Version>-x64.exe
  5. Packages portable zip: MechrevoConsole-Portable-v<Version>-win-x64.zip
  6. Generates SHA256SUMS.txt for mandatory updater integrity verification
#>
param(
    [string]$Version = "",
    [string]$MinInPlaceUpgradeVersion = "1.0.0",
    [string]$OutputDir = "",
    [switch]$SkipTests,
    [switch]$SkipNativeBuild
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot

function Get-VersionFromBuildProps {
    $propsPath = Join-Path $RepoRoot 'Directory.Build.props'
    [xml]$xml = Get-Content -Path $propsPath -Raw -Encoding UTF8
    $v = ($xml.Project.PropertyGroup.Version | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($v)) {
        throw "Could not read <Version> from Directory.Build.props"
    }
    return $v.Trim().TrimStart('v', 'V')
}

function Resolve-IsccPath {
    if (-not [string]::IsNullOrWhiteSpace($env:INNO_SETUP_ISCC) -and (Test-Path $env:INNO_SETUP_ISCC)) {
        return $env:INNO_SETUP_ISCC
    }
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    throw "Inno Setup 6 compiler (ISCC.exe) not found. Install Inno Setup 6 or set `$env:INNO_SETUP_ISCC."
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Get-VersionFromBuildProps
} else {
    $Version = $Version.Trim().TrimStart('v', 'V')
}

if ($Version -notmatch '^\d+\.\d+\.\d+([\-+][0-9A-Za-z\.\-]+)?$') {
    throw "Invalid SemVer version: '$Version'. Expected Major.Minor.Patch (e.g. 1.0.0)."
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot 'release-artifacts'
} else {
    $OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
}

$StageDir = Join-Path $RepoRoot 'installer\stage'
$IssPath  = Join-Path $RepoRoot 'installer\MechrevoConsole.iss'
$IsccExe  = Resolve-IsccPath

Write-Host "=== Mechrevo Console Release Builder v$Version ===" -ForegroundColor Cyan
Write-Host "RepoRoot : $RepoRoot"
Write-Host "OutputDir: $OutputDir"
Write-Host "ISCC     : $IsccExe"

# [1/6] Build C++20 Native DLL
if (-not $SkipNativeBuild) {
    Write-Host "`n[1/6] Building C++20 native hardware bridge..." -ForegroundColor Cyan
    & (Join-Path $RepoRoot 'src\Mechrevo.Hardware.Native\build-native.ps1')
    if ($LASTEXITCODE -ne 0) { throw "Native C++20 build failed (exit $LASTEXITCODE)." }
} else {
    Write-Host "`n[1/6] Skipping native build (-SkipNativeBuild)." -ForegroundColor Yellow
}

# [2/6] Run unit tests
if (-not $SkipTests) {
    Write-Host "`n[2/6] Running unit tests..." -ForegroundColor Cyan
    & dotnet test (Join-Path $RepoRoot 'tests\Mechrevo.Hardware.Tests\Mechrevo.Hardware.Tests.csproj') `
        -c Release -p:Platform=x64 -p:Version=$Version
    if ($LASTEXITCODE -ne 0) { throw "Unit tests failed (exit $LASTEXITCODE)." }
} else {
    Write-Host "`n[2/6] Skipping unit tests (-SkipTests)." -ForegroundColor Yellow
}

# [3/6] Clean stage & output directories and publish all 3 components
Write-Host "`n[3/6] Publishing Service, TrayOsd, and Console (v$Version)..." -ForegroundColor Cyan
if (Test-Path $StageDir) { Remove-Item -Recurse -Force $StageDir }
New-Item -ItemType Directory -Force -Path $StageDir | Out-Null
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$publishTargets = @(
    @{ Project = 'src\Mechrevo.Service\Mechrevo.Service.csproj'; SubDir = 'Service' },
    @{ Project = 'src\Mechrevo.TrayOsd\Mechrevo.TrayOsd.csproj'; SubDir = 'TrayOsd' },
    @{ Project = 'src\Mechrevo.Console\Mechrevo.Console.csproj'; SubDir = 'Console' }
)

foreach ($t in $publishTargets) {
    $dest = Join-Path $StageDir $t.SubDir
    Write-Host "  -> dotnet publish $($t.Project) -> $dest"
    & dotnet publish (Join-Path $RepoRoot $t.Project) `
        -c Release -r win-x64 -p:Platform=x64 -p:Version=$Version -o $dest
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($t.Project) (exit $LASTEXITCODE)." }
}

# Copy takeover/restore scripts & docs into stage root
$stageTools = Join-Path $StageDir 'tools'
New-Item -ItemType Directory -Force -Path $stageTools | Out-Null
Copy-Item -Path (Join-Path $RepoRoot 'tools\Install-Takeover.ps1') -Destination $stageTools -Force
Copy-Item -Path (Join-Path $RepoRoot 'tools\Restore-OriginalConsole.ps1') -Destination $stageTools -Force
Copy-Item -Path (Join-Path $RepoRoot 'LICENSE') -Destination $StageDir -Force
Copy-Item -Path (Join-Path $RepoRoot 'README.md') -Destination $StageDir -Force
if (Test-Path (Join-Path $RepoRoot 'README.zh-CN.md')) {
    Copy-Item -Path (Join-Path $RepoRoot 'README.zh-CN.md') -Destination $StageDir -Force
}

# [4/6] Compile Inno Setup 6 Installer
Write-Host "`n[4/6] Building Inno Setup 6 installer..." -ForegroundColor Cyan
$setupFileName = "MechrevoConsole-Setup-v$Version-x64.exe"
$setupFullPath = Join-Path $OutputDir $setupFileName
if (Test-Path $setupFullPath) { Remove-Item -Force $setupFullPath }

& $IsccExe `
    "/DMyAppVersion=$Version" `
    "/DMinInPlaceUpgradeVersion=$MinInPlaceUpgradeVersion" `
    "/DStageDir=$StageDir" `
    "/DOutputDir=$OutputDir" `
    $IssPath
if ($LASTEXITCODE -ne 0) { throw "ISCC.exe failed (exit $LASTEXITCODE)." }
if (-not (Test-Path $setupFullPath)) { throw "Expected installer not created: $setupFullPath" }

# [5/6] Package Portable ZIP
Write-Host "`n[5/6] Packaging portable ZIP..." -ForegroundColor Cyan
$zipFileName = "MechrevoConsole-Portable-v$Version-win-x64.zip"
$zipFullPath = Join-Path $OutputDir $zipFileName
if (Test-Path $zipFullPath) { Remove-Item -Force $zipFullPath }
Compress-Archive -Path (Join-Path $StageDir '*') -DestinationPath $zipFullPath -CompressionLevel Optimal
if (-not (Test-Path $zipFullPath)) { throw "Expected portable ZIP not created: $zipFullPath" }

# [6/6] Generate SHA256SUMS.txt (strict LF format: "<64-hex>  <filename>")
Write-Host "`n[6/6] Generating SHA256SUMS.txt..." -ForegroundColor Cyan
$sumsPath = Join-Path $OutputDir 'SHA256SUMS.txt'
$sumLines = @()
foreach ($artifact in @($setupFullPath, $zipFullPath)) {
    $hash = (Get-FileHash -Path $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = Split-Path -Leaf $artifact
    $sumLines += "$hash  $name"
}
[System.IO.File]::WriteAllText($sumsPath, ($sumLines -join "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))

Write-Host "`n=== Release Artifacts Ready ===" -ForegroundColor Green
Get-ChildItem $OutputDir | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
Write-Host "SHA256SUMS.txt:" -ForegroundColor Cyan
Get-Content $sumsPath
