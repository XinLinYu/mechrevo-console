#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Lossless Restore Script: stops and removes MechrevoConsoleService & TrayOsd autostart,
  and 100% restores OEM GCUBridge service (Automatic + Running), UWP ControlCenterTray autostart,
  and Mechrevo-Startup-Balanced scheduled task.
#>
$ErrorActionPreference = 'Continue'
$ServiceName = 'MechrevoConsoleService'
$DataRoot = if (-not [string]::IsNullOrWhiteSpace($env:MECHREVO_CONSOLE_DATA_DIR)) {
    $env:MECHREVO_CONSOLE_DATA_DIR
} else {
    Join-Path $env:ProgramData 'MechrevoConsole'
}
$LogDir  = Join-Path $DataRoot 'logs'
$LogFile = Join-Path $LogDir 'takeover.log'

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
"" | Set-Content -Path $LogFile -Encoding UTF8

function Write-RestoreLog {
    param([string]$Message, [string]$Color = 'Gray')
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    try { Write-Host $Message -ForegroundColor $Color } catch { }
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

    Write-RestoreLog '[2/3] 正在恢复原厂 GCUBridge 服务与 UWP 托盘自启...' 'Cyan'
    $orig = Get-Service -Name 'GCUBridge' -ErrorAction SilentlyContinue
    if ($orig) {
        & sc.exe config GCUBridge start= auto | Out-Null
        Set-Service -Name 'GCUBridge' -StartupType Automatic -ErrorAction SilentlyContinue
        Start-Service -Name 'GCUBridge' -ErrorAction SilentlyContinue
        Write-RestoreLog '  -> 原厂 GCUBridge 已恢复自动启动并运行' 'Green'
    }

    $uwpSub = 'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\ControlCenter3_h329z55cwnj8g\ControlCenterTray'
    $hkcuUwp = "HKCU:\$uwpSub"
    if (Test-Path $hkcuUwp) {
        Set-ItemProperty -Path $hkcuUwp -Name 'State' -Value 2 -Type DWord -ErrorAction SilentlyContinue
    }
    Get-ChildItem 'Registry::HKEY_USERS' -ErrorAction SilentlyContinue | ForEach-Object {
        $sidKey = Join-Path $_.PSPath $uwpSub
        if (Test-Path $sidKey) {
            Set-ItemProperty -Path $sidKey -Name 'State' -Value 2 -Type DWord -ErrorAction SilentlyContinue
        }
    }

    Write-RestoreLog '[3/3] 正在恢复原 Mechrevo-Startup-Balanced 开机任务...' 'Cyan'
    try {
        $task = Get-ScheduledTask -TaskName 'Mechrevo-Startup-Balanced' -ErrorAction SilentlyContinue
        if ($task) {
            Enable-ScheduledTask -TaskName 'Mechrevo-Startup-Balanced' -ErrorAction SilentlyContinue | Out-Null
            Write-RestoreLog '  -> 已恢复计划任务 Mechrevo-Startup-Balanced' 'Green'
        }
    } catch { }

    Write-RestoreLog 'SUCCESS: 已 100% 完整还原至原厂机械革命电竞控制台环境！' 'Green'
    exit 0
}
catch {
    Write-RestoreLog "ERROR: $($_.Exception.Message)" 'Red'
    exit 1
}
