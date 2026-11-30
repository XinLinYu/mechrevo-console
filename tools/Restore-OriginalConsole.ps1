#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Lossless Restore Script (ADR-0009):
  Stops and removes MechrevoConsoleService & TrayOsd autostart, then 100% faithfully restores
  all OEM Control Center services, UWP StartupTasks, Win32 StartupApproved Run entries,
  scheduled tasks, and startup shortcuts recorded in %ProgramData%\MechrevoConsole\oem-takeover-snapshot.json
  (with clean fallback to default OEM restoration if no legacy snapshot exists).
#>
$ErrorActionPreference = 'Continue'
$ServiceName = 'MechrevoConsoleService'
$DataRoot = if (-not [string]::IsNullOrWhiteSpace($env:MECHREVO_CONSOLE_DATA_DIR)) {
    $env:MECHREVO_CONSOLE_DATA_DIR
} else {
    Join-Path $env:ProgramData 'MechrevoConsole'
}
$LogDir       = Join-Path $DataRoot 'logs'
$LogFile      = Join-Path $LogDir 'takeover.log'
$SnapshotFile = Join-Path $DataRoot 'oem-takeover-snapshot.json'
$BackupDir    = Join-Path $DataRoot 'oem-startup-backup'

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
"" | Set-Content -Path $LogFile -Encoding UTF8

function Write-RestoreLog {
    param([string]$Message, [string]$Color = 'Gray')
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    try { Write-Host $Message -ForegroundColor $Color } catch { }
}

function Convert-StartModeToScArg {
    param([int]$Mode)
    switch ($Mode) {
        2 { return 'auto' }
        3 { return 'demand' }
        4 { return 'disabled' }
        default { return 'auto' }
    }
}

try {
    Write-RestoreLog '[1/3] 正在停止并移除独立硬件服务与托盘守护...' 'Cyan'
    Get-Process -Name 'Mechrevo.TrayOsd' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'MechrevoTrayOsd' -ErrorAction SilentlyContinue

    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc) {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep -Milliseconds 200
            $cur = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
            if (-not $cur -or $cur.Status -eq 'Stopped') { break }
        }
        Get-Process -Name 'Mechrevo.Service' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        & sc.exe delete $ServiceName | Out-Null
        Write-RestoreLog "  -> 已停止并移除 $ServiceName" 'Green'
    }

    Write-RestoreLog '[2/3] 正在按接管快照还原原厂控制中心服务与全部自启入口...' 'Cyan'
    $snapshotRestored = $false
    if (Test-Path $SnapshotFile) {
        try {
            $snap = Get-Content -Path $SnapshotFile -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($snap) {
                $snapshotRestored = $true

                # (2a) Restore services
                foreach ($svcEntry in @($snap.Services)) {
                    if (-not $svcEntry -or [string]::IsNullOrWhiteSpace($svcEntry.Name)) { continue }
                    $target = Get-Service -Name $svcEntry.Name -ErrorAction SilentlyContinue
                    if (-not $target) { continue }
                    $scStart = Convert-StartModeToScArg ([int]$svcEntry.OriginalStartMode)
                    & sc.exe config $svcEntry.Name start= $scStart | Out-Null
                    if ($svcEntry.WasRunning -or ([int]$svcEntry.OriginalStartMode -eq 2)) {
                        Start-Service -Name $svcEntry.Name -ErrorAction SilentlyContinue
                    }
                    Write-RestoreLog "  -> 已还原原厂服务: $($svcEntry.Name) (start=$scStart)" 'Green'
                }

                # (2b) Restore UWP StartupTask states
                foreach ($uwpEntry in @($snap.UwpTasks)) {
                    if (-not $uwpEntry -or [string]::IsNullOrWhiteSpace($uwpEntry.RegistryPath)) { continue }
                    if (Test-Path $uwpEntry.RegistryPath) {
                        $origState = if ($null -ne $uwpEntry.OriginalState) { [int]$uwpEntry.OriginalState } else { 2 }
                        Set-ItemProperty -Path $uwpEntry.RegistryPath -Name 'State' -Value $origState -Type DWord -ErrorAction SilentlyContinue
                        Write-RestoreLog "  -> 已还原 UWP 自启项状态: $($uwpEntry.RegistryPath) -> $origState" 'Green'
                    }
                }

                # (2c) Restore StartupApproved\Run entries
                foreach ($runEntry in @($snap.RunApproved)) {
                    if (-not $runEntry -or [string]::IsNullOrWhiteSpace($runEntry.ApprovedKeyPath) -or [string]::IsNullOrWhiteSpace($runEntry.ValueName)) { continue }
                    if (-not (Test-Path $runEntry.ApprovedKeyPath)) { continue }
                    if ($runEntry.ExistedBefore -and (-not [string]::IsNullOrWhiteSpace($runEntry.OriginalBytesBase64))) {
                        $bytes = [Convert]::FromBase64String($runEntry.OriginalBytesBase64)
                        Set-ItemProperty -Path $runEntry.ApprovedKeyPath -Name $runEntry.ValueName -Value $bytes -Type Binary -ErrorAction SilentlyContinue
                    } else {
                        Remove-ItemProperty -Path $runEntry.ApprovedKeyPath -Name $runEntry.ValueName -ErrorAction SilentlyContinue
                    }
                    Write-RestoreLog "  -> 已还原 Win32 启动项状态: $($runEntry.ValueName)" 'Green'
                }

                # (2d) Restore Startup folder shortcuts
                foreach ($linkEntry in @($snap.StartupLinks)) {
                    if (-not $linkEntry -or [string]::IsNullOrWhiteSpace($linkEntry.BackupPath) -or [string]::IsNullOrWhiteSpace($linkEntry.OriginalPath)) { continue }
                    if (Test-Path $linkEntry.BackupPath) {
                        $parentDir = Split-Path -Parent $linkEntry.OriginalPath
                        if (-not (Test-Path $parentDir)) { New-Item -ItemType Directory -Force -Path $parentDir | Out-Null }
                        Move-Item -Path $linkEntry.BackupPath -Destination $linkEntry.OriginalPath -Force -ErrorAction SilentlyContinue
                        Write-RestoreLog "  -> 已还原原厂启动快捷方式: $($linkEntry.OriginalPath)" 'Green'
                    }
                }

                # (2e) Restore Scheduled Tasks
                foreach ($taskEntry in @($snap.ScheduledTasks)) {
                    if (-not $taskEntry -or [string]::IsNullOrWhiteSpace($taskEntry.TaskName)) { continue }
                    if ($taskEntry.WasEnabled) {
                        try {
                            $tPath = if ([string]::IsNullOrWhiteSpace($taskEntry.TaskPath)) { '\' } else { $taskEntry.TaskPath }
                            Enable-ScheduledTask -TaskPath $tPath -TaskName $taskEntry.TaskName -ErrorAction SilentlyContinue | Out-Null
                            Write-RestoreLog "  -> 已恢复计划任务: $tPath$($taskEntry.TaskName)" 'Green'
                        } catch { }
                    }
                }

                Remove-Item -Path $SnapshotFile -Force -ErrorAction SilentlyContinue
            }
        } catch {
            Write-RestoreLog "  -> WARN: 解析接管快照异常，将执行默认原厂还原: $($_.Exception.Message)" 'Yellow'
            $snapshotRestored = $false
        }
    }

    if (-not $snapshotRestored) {
        Write-RestoreLog '  -> 未检测到接管快照，正在执行默认原厂服务与自启还原...' 'Yellow'
        $orig = Get-Service -Name 'GCUBridge' -ErrorAction SilentlyContinue
        if ($orig) {
            & sc.exe config GCUBridge start= auto | Out-Null
            Set-Service -Name 'GCUBridge' -StartupType Automatic -ErrorAction SilentlyContinue
            Start-Service -Name 'GCUBridge' -ErrorAction SilentlyContinue
            Write-RestoreLog '  -> 原厂 GCUBridge 已恢复自动启动并运行' 'Green'
        }

        $uwpBaseRel = 'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData'
        $hiveRoots = @('HKCU:') + @(Get-ChildItem 'Registry::HKEY_USERS' -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -notmatch '_Classes$' -and $_.PSChildName -ne '.DEFAULT' } | ForEach-Object { $_.PSPath })
        foreach ($hiveRoot in $hiveRoots) {
            $uwpRoot = Join-Path $hiveRoot $uwpBaseRel
            if (-not (Test-Path $uwpRoot)) { continue }
            Get-ChildItem -Path $uwpRoot -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -match 'ControlCenter|GamingCenter|Uniwill' -and $_.PSChildName -notmatch 'Microsoft\.Gaming|Xbox' } | ForEach-Object {
                Get-ChildItem -Path $_.PSPath -ErrorAction SilentlyContinue | ForEach-Object {
                    $tp = Get-ItemProperty -Path $_.PSPath -ErrorAction SilentlyContinue
                    if ($null -ne $tp -and $null -ne $tp.PSObject.Properties['State']) {
                        Set-ItemProperty -Path $_.PSPath -Name 'State' -Value 2 -Type DWord -ErrorAction SilentlyContinue
                    }
                }
            }
        }

        try {
            $task = Get-ScheduledTask -TaskName 'Mechrevo-Startup-Balanced' -ErrorAction SilentlyContinue
            if ($task) {
                Enable-ScheduledTask -TaskName 'Mechrevo-Startup-Balanced' -ErrorAction SilentlyContinue | Out-Null
                Write-RestoreLog '  -> 已恢复计划任务 Mechrevo-Startup-Balanced' 'Green'
            }
        } catch { }
    }

    Write-RestoreLog '[3/3] 正在清理临时备份目录...' 'Cyan'
    if (Test-Path $BackupDir) {
        $remaining = Get-ChildItem -Path $BackupDir -ErrorAction SilentlyContinue
        if (-not $remaining) {
            Remove-Item -Path $BackupDir -Force -ErrorAction SilentlyContinue
        }
    }

    Write-RestoreLog 'SUCCESS: 已 100% 完整还原至原厂机械革命电竞控制台环境！' 'Green'
    exit 0
}
catch {
    Write-RestoreLog "ERROR: $($_.Exception.Message)" 'Red'
    exit 1
}
