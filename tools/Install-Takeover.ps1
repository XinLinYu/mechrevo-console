#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Lossless OEM Takeover Script: stops and disables OEM Mechrevo Control Center services & autostart
  (without uninstalling or deleting any OEM files), installs and starts MechrevoConsoleService,
  and optionally enables TrayOsd login autostart. Fully reversible via Restore-OriginalConsole.ps1.
#>
param(
    [int]$PauseOriginalGcuBridge = 1,
    [int]$DisableLegacyStartupTask = 1,
    [int]$RegisterTrayAutoStart = 1,
    [int]$LaunchTrayNow = 0
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'MechrevoConsoleService'
$RepoRoot = Split-Path -Parent $PSScriptRoot
$DataRoot = if (-not [string]::IsNullOrWhiteSpace($env:MECHREVO_CONSOLE_DATA_DIR)) {
    $env:MECHREVO_CONSOLE_DATA_DIR
} else {
    Join-Path $env:ProgramData 'MechrevoConsole'
}
$LogDir  = Join-Path $DataRoot 'logs'
$LogFile = Join-Path $LogDir 'takeover.log'

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
"" | Set-Content -Path $LogFile -Encoding UTF8

function Write-TakeoverLog {
    param([string]$Message, [string]$Color = 'Gray')
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    try { Write-Host $Message -ForegroundColor $Color } catch { }
}

try {
    Write-TakeoverLog "Install-Takeover started (PauseOEM=$PauseOriginalGcuBridge, DisableTask=$DisableLegacyStartupTask, RegTray=$RegisterTrayAutoStart, LaunchTray=$LaunchTrayNow)" 'Cyan'

    $ServiceCandidates = @(
        (Join-Path $RepoRoot 'app\Service\Mechrevo.Service.exe'),
        (Join-Path $RepoRoot 'dist\Service\Mechrevo.Service.exe'),
        (Join-Path $RepoRoot 'Service\Mechrevo.Service.exe'),
        (Join-Path $RepoRoot 'src\Mechrevo.Service\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\publish\Mechrevo.Service.exe'),
        (Join-Path $RepoRoot 'src\Mechrevo.Service\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\Mechrevo.Service.exe')
    )
    $TrayCandidates = @(
        (Join-Path $RepoRoot 'app\TrayOsd\Mechrevo.TrayOsd.exe'),
        (Join-Path $RepoRoot 'dist\TrayOsd\Mechrevo.TrayOsd.exe'),
        (Join-Path $RepoRoot 'TrayOsd\Mechrevo.TrayOsd.exe'),
        (Join-Path $RepoRoot 'src\Mechrevo.TrayOsd\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\publish\Mechrevo.TrayOsd.exe'),
        (Join-Path $RepoRoot 'src\Mechrevo.TrayOsd\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\Mechrevo.TrayOsd.exe')
    )

    $ServiceExe = $ServiceCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    $TrayExe    = $TrayCandidates    | Where-Object { Test-Path $_ } | Select-Object -First 1

    if (-not $ServiceExe) {
        throw "未找到硬件服务程序 Mechrevo.Service.exe"
    }
    Write-TakeoverLog "ServiceExe: $ServiceExe"

    # [1/4] Stop & disable OEM GCUBridge + OEM background processes + OEM UWP autostart
    Write-TakeoverLog '[1/4] 正在安全停止并屏蔽原厂控制中心服务与自启...' 'Cyan'
    if ($PauseOriginalGcuBridge -ne 0) {
        $orig = Get-Service -Name 'GCUBridge' -ErrorAction SilentlyContinue
        if ($orig) {
            # Disable startup FIRST so Windows SCM cannot auto-restart GCUBridge
            try {
                & sc.exe config GCUBridge start= disabled | Out-Null
                Set-Service -Name 'GCUBridge' -StartupType Disabled -ErrorAction SilentlyContinue
                Write-TakeoverLog '  -> 已将原厂 GCUBridge 启动类型设为禁用 (Disabled)' 'Yellow'
            } catch {
                Write-TakeoverLog "  -> WARN: 禁用 GCUBridge 自启失败: $($_.Exception.Message)" 'Yellow'
            }

            if ($orig.Status -ne 'Stopped') {
                Stop-Service -Name 'GCUBridge' -Force -ErrorAction SilentlyContinue
                for ($i = 0; $i -lt 20; $i++) {
                    Start-Sleep -Milliseconds 200
                    $cur = Get-Service -Name 'GCUBridge' -ErrorAction SilentlyContinue
                    if (-not $cur -or $cur.Status -eq 'Stopped') { break }
                }
            }
            # Fallback kill if GCUBridge process hung on shutdown
            Get-Process -Name 'GCUBridge' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Write-TakeoverLog '  -> 已停止原厂 GCUBridge 服务' 'Yellow'
        }

        $oemProcs = @('GCUService', 'OSDTpDetect', 'SystrayComponent', 'ControlCenter3', 'GamingCenter', 'UniwillService')
        Get-Process -Name $oemProcs -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 350
        # Second sweep in case GCUBridge spawned a child just before exiting
        Get-Process -Name $oemProcs -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Write-TakeoverLog '  -> 已结束全部原厂后台常驻进程' 'Yellow'

        # Block UWP ControlCenterTray autostart for current user & all loaded user hives
        $uwpSub = 'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\ControlCenter3_h329z55cwnj8g\ControlCenterTray'
        $hkcuUwp = "HKCU:\$uwpSub"
        if (Test-Path $hkcuUwp) {
            Set-ItemProperty -Path $hkcuUwp -Name 'State' -Value 1 -Type DWord -ErrorAction SilentlyContinue
        }
        Get-ChildItem 'Registry::HKEY_USERS' -ErrorAction SilentlyContinue | ForEach-Object {
            $sidKey = Join-Path $_.PSPath $uwpSub
            if (Test-Path $sidKey) {
                Set-ItemProperty -Path $sidKey -Name 'State' -Value 1 -Type DWord -ErrorAction SilentlyContinue
            }
        }
        Write-TakeoverLog '  -> 已屏蔽原厂 UWP 托盘开机自启' 'Yellow'
    }

    # [2/4] Install or update MechrevoConsoleService (avoids sc delete 1072 race!)
    Write-TakeoverLog '[2/4] 正在安装并启动独立硬件服务 MechrevoConsoleService...' 'Cyan'
    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($existing) {
        if ($existing.Status -ne 'Stopped') {
            Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
            for ($i = 0; $i -lt 30; $i++) {
                Start-Sleep -Milliseconds 200
                $cur = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
                if (-not $cur -or $cur.Status -eq 'Stopped') { break }
            }
        }
        Get-Process -Name 'Mechrevo.Service' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 200

        $cfgOut = (& sc.exe config $ServiceName binPath= "`"$ServiceExe`"" start= auto DisplayName= "Mechrevo Console Independent Hardware Engine" 2>&1) -join ' '
        $cfgCode = $LASTEXITCODE
        Write-TakeoverLog "  -> sc config exit=$cfgCode $cfgOut"
        if ($cfgCode -ne 0) {
            throw "更新硬件服务配置失败 (sc config exit $cfgCode): $cfgOut"
        }
    } else {
        $creOut = (& sc.exe create $ServiceName binPath= "`"$ServiceExe`"" start= auto DisplayName= "Mechrevo Console Independent Hardware Engine" 2>&1) -join ' '
        $creCode = $LASTEXITCODE
        Write-TakeoverLog "  -> sc create exit=$creCode $creOut"
        if ($creCode -ne 0) {
            throw "创建硬件服务失败 (sc create exit $creCode): $creOut"
        }
    }

    & sc.exe description $ServiceName "Mechrevo Console Independent Hardware Engine (ACPI EC / RAM Fan 1.5 / UEFI NVRAM / BatteryProtection2)" | Out-Null
    & sc.exe failure $ServiceName reset= 86400 actions= restart/3000/restart/5000/""/0 | Out-Null

    try {
        Start-Service -Name $ServiceName -ErrorAction Stop
    } catch {
        throw "启动 MechrevoConsoleService 失败: $($_.Exception.Message)"
    }

    $running = $false
    for ($i = 0; $i -lt 25; $i++) {
        $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($svc -and $svc.Status -eq 'Running') { $running = $true; break }
        Start-Sleep -Milliseconds 200
    }
    if (-not $running) {
        throw "硬件服务 MechrevoConsoleService 未能保持运行状态，请检查系统事件日志"
    }
    Write-TakeoverLog "  -> $ServiceName 已成功启动并运行！" 'Green'

    # [3/4] Disable legacy scheduled task Mechrevo-Startup-Balanced (non-fatal)
    if ($DisableLegacyStartupTask -ne 0) {
        Write-TakeoverLog '[3/4] 正在接管原 Mechrevo-Startup-Balanced 开机任务...' 'Cyan'
        try {
            $task = Get-ScheduledTask -TaskName 'Mechrevo-Startup-Balanced' -ErrorAction SilentlyContinue
            if ($task) {
                Disable-ScheduledTask -TaskName 'Mechrevo-Startup-Balanced' -ErrorAction SilentlyContinue | Out-Null
                Write-TakeoverLog '  -> 已禁用旧计划任务 Mechrevo-Startup-Balanced' 'Green'
            }
        } catch {
            Write-TakeoverLog "  -> WARN: 计划任务处理跳过: $($_.Exception.Message)" 'Yellow'
        }
    }

    # [4/4] Configure lightweight TrayOsd autostart
    Write-TakeoverLog '[4/4] 正在配置托盘守护开机自启...' 'Cyan'
    try {
        $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        if (($RegisterTrayAutoStart -ne 0) -and $TrayExe) {
            Set-ItemProperty -Path $runKey -Name 'MechrevoTrayOsd' -Value "`"$TrayExe`""
            Write-TakeoverLog "  -> 已注册登录自启: $TrayExe" 'Green'
            if ($LaunchTrayNow -ne 0) {
                Start-Process -FilePath $TrayExe
            }
        } elseif ($RegisterTrayAutoStart -eq 0) {
            Remove-ItemProperty -Path $runKey -Name 'MechrevoTrayOsd' -ErrorAction SilentlyContinue
            Write-TakeoverLog '  -> 已按偏好暂不注册开机自启' 'Gray'
        }
    } catch {
        Write-TakeoverLog "  -> WARN: 托盘自启项写入跳过: $($_.Exception.Message)" 'Yellow'
    }

    Write-TakeoverLog 'SUCCESS: 无损接管完成！原厂控制台与后台自启已安全屏蔽，随时可一键还原。' 'Green'
    exit 0
}
catch {
    Write-TakeoverLog "ERROR: $($_.Exception.Message)" 'Red'
    exit 1
}
