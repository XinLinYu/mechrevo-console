<#
.SYNOPSIS
  One-click formal SemVer release helper:
  Updates <Version> in Directory.Build.props, runs unit tests, creates release commit & tag vX.Y.Z,
  and pushes main + tag to GitHub to trigger the automated GitHub Actions Release pipeline.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\tools\Publish-Release.ps1 -Version 1.0.1
  powershell -ExecutionPolicy Bypass -File .\tools\Publish-Release.ps1 -Bump patch
#>
param(
    [string]$Version = "",
    [ValidateSet("", "patch", "minor", "major")]
    [string]$Bump = "",
    [switch]$SkipTests,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

try {
    $propsPath = Join-Path $RepoRoot 'Directory.Build.props'
    $propsText = Get-Content -Path $propsPath -Raw -Encoding UTF8
    if ($propsText -notmatch '<Version>([^<]+)</Version>') {
        throw "Could not find <Version> in Directory.Build.props"
    }
    $currentVer = $Matches[1].Trim()

    if ([string]::IsNullOrWhiteSpace($Version)) {
        if ([string]::IsNullOrWhiteSpace($Bump)) {
            throw "Specify either -Version <X.Y.Z> or -Bump <patch|minor|major>. Current version: $currentVer"
        }
        if ($currentVer -notmatch '^(\d+)\.(\d+)\.(\d+)$') {
            throw "Current version '$currentVer' is not plain Major.Minor.Patch; pass -Version explicitly."
        }
        [int]$maj = $Matches[1]; [int]$min = $Matches[2]; [int]$pat = $Matches[3]
        switch ($Bump) {
            'major' { $maj++; $min = 0; $pat = 0 }
            'minor' { $min++; $pat = 0 }
            'patch' { $pat++ }
        }
        $Version = "$maj.$min.$pat"
    } else {
        $Version = $Version.Trim().TrimStart('v', 'V')
    }

    if ($Version -notmatch '^\d+\.\d+\.\d+([\-][0-9A-Za-z\.\-]+)?$') {
        throw "Invalid SemVer version: '$Version'"
    }

    $tag = "v$Version"
    $existingTag = git tag -l $tag
    if (-not [string]::IsNullOrWhiteSpace($existingTag)) {
        throw "Git tag '$tag' already exists."
    }

    Write-Host "Preparing release $tag (current: v$currentVer)..." -ForegroundColor Cyan

    if (-not $DryRun -and $Version -ne $currentVer) {
        $updatedProps = [regex]::Replace($propsText, '<Version>[^<]+</Version>', "<Version>$Version</Version>", 1)
        [System.IO.File]::WriteAllText($propsPath, $updatedProps, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "Updated Directory.Build.props -> $Version" -ForegroundColor Green
    }

    if (-not $SkipTests) {
        Write-Host "Running unit tests..." -ForegroundColor Cyan
        & dotnet test .\tests\Mechrevo.Hardware.Tests\Mechrevo.Hardware.Tests.csproj -c Release -p:Platform=x64 -p:Version=$Version
        if ($LASTEXITCODE -ne 0) { throw "Unit tests failed." }
    }

    if ($DryRun) {
        Write-Host "[DryRun] Would commit, tag '$tag', and push origin HEAD + $tag." -ForegroundColor Yellow
        return
    }

    $status = git status --porcelain
    if (-not [string]::IsNullOrWhiteSpace($status)) {
        git add Directory.Build.props
        $staged = git diff --cached --name-only
        if (-not [string]::IsNullOrWhiteSpace($staged)) {
            git commit -m "chore(release): bump version to $tag"
        }
    }

    git tag -a $tag -m "Release $tag"
    git push origin HEAD
    git push origin $tag

    Write-Host "`nPushed $tag to GitHub! GitHub Actions is now building & publishing the Release." -ForegroundColor Green
    Write-Host "Track progress: https://github.com/XinLinYu/mechrevo-console/actions" -ForegroundColor Cyan
}
finally {
    Pop-Location
}
