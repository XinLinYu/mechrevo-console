#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Lossless OEM Takeover Script (ADR-0009):
  Dynamically discovers and disables OEM Mechrevo / Uniwill / TongFang Control Center
  user-mode services, UWP StartupTasks, Win32 Run items (via StartupApproved), scheduled tasks,
  and startup shortcuts while strictly excluding kernel drivers (UWACPIDriver / ACPIDriver).
  Saves an idempotent snapshot to %ProgramData%\MechrevoConsole\oem-takeover-snapshot.json
  so Restore-OriginalConsole.ps1 can 100% faithfully restore the original OEM state.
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
$LogDir       = Join-Path $DataRoot 'logs'
$LogFile      = Join-Path $LogDir 'takeover.log'
$SnapshotFile = Join-Path $DataRoot 'oem-takeover-snapshot.json'
$BackupDir    = Join-Path $DataRoot 'oem-startup-backup'

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
"" | Set-Content -Path $LogFile -Encoding UTF8

function Write-TakeoverLog {
    param([string]$Message, [string]$Color = 'Gray')
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    try { Write-Host $Message -ForegroundColor $Color } catch { }
}

function Test-IsExcludedNonOem {
    param([string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) { return $false }
    $exclusions = @(
        'Mechrevo.Console', 'Mechrevo.TrayOsd', 'Mechrevo.Service',
        'MechrevoConsole', 'MechrevoTrayOsd',
        'Microsoft.GamingApp', 'Microsoft.GamingServices', 'Microsoft.Xbox',
        'GamingServices', 'Hecate', 'Asus', 'Razer', 'Logitech'
    )
    foreach ($ex in $exclusions) {
        if ($Text.IndexOf($ex, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
}

function Test-IsKernelDriverName {
    param([string]$Name)
    if ([string]::IsNullOrWhiteSpace($Name)) { return $false }
    $drivers = @('UWACPIDriver', 'ACPIDriver', 'ACPI', 'SparkIO')
    foreach ($d in $drivers) {
        if ($Name.Equals($d, [System.StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    if ($Name.IndexOf('ACPIDriver', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    return $false
}

function Test-MatchesOemToken {
    param([string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) { return $false }
    if (Test-IsExcludedNonOem $Text) { return $false }
    if (Test-IsKernelDriverName $Text) { return $false }
    $tokens = @(
        'ControlCenter', 'GamingCenter', 'GCUBridge', 'GCUService',
        'Uniwill', 'MyControlCenter', 'SystrayComponent', 'OSDTpDetect',
        '机械革命电竞控制台', '机械革命控制中心'
    )
    foreach ($tok in $tokens) {
        if ($Text.IndexOf($tok, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
}

function Load-OrCreateSnapshot {
    $snap = [ordered]@{
        SchemaVersion  = 1
        CreatedUtc     = (Get-Date).ToUniversalTime().ToString('o')
        UpdatedUtc     = (Get-Date).ToUniversalTime().ToString('o')
        Services       = @()
        UwpTasks       = @()
        RunApproved    = @()
        ScheduledTasks = @()
        StartupLinks   = @()
    }
    if (Test-Path $SnapshotFile) {
        try {
            $raw = Get-Content -Path $SnapshotFile -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($raw) {
                if ($raw.CreatedUtc) { $snap.CreatedUtc = $raw.CreatedUtc }
                if ($raw.Services)       { $snap.Services       = @($raw.Services) }
                if ($raw.UwpTasks)       { $snap.UwpTasks       = @($raw.UwpTasks) }
                if ($raw.RunApproved)    { $snap.RunApproved    = @($raw.RunApproved) }
                if ($raw.ScheduledTasks) { $snap.ScheduledTasks = @($raw.ScheduledTasks) }
                if ($raw.StartupLinks)   { $snap.StartupLinks   = @($raw.StartupLinks) }
            }
        } catch {
            Write-TakeoverLog "  -> WARN: 读取历史接管快照失败，将创建新快照: $($_.Exception.Message)" 'Yellow'
        }
    }
    return $snap
}

function Save-Snapshot {
    param($Snap)
    try {
        $Snap.UpdatedUtc = (Get-Date).ToUniversalTime().ToString('o')
        $json = $Snap | ConvertTo-Json -Depth 6
        Set-Content -Path $SnapshotFile -Value $json -Encoding UTF8
    } catch {
        Write-TakeoverLog "  -> WARN: 写入接管快照失败: $($_.Exception.Message)" 'Yellow'
    }
}

function Get-ShortcutTargetPath {
    param([string]$LnkPath)
    try {
        $shell = New-Object -ComObject WScript.Shell
        $sc = $shell.CreateShortcut($LnkPath)
        $target = $sc.TargetPath
        [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
        return $target
    } catch {
        return ''
    }
}

function Ensure-DataDirectoryAcl {
    param([string]$RootPath)
    $targets = @(
        $RootPath,
        (Join-Path $RootPath 'config'),
        (Join-Path $RootPath 'logs'),
        (Join-Path $RootPath 'updates')
    )
    $usersSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinUsersSid, $null)
    $inherit = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        $usersSid,
        [System.Security.AccessControl.FileSystemRights]::Modify,
        $inherit,
        [System.Security.AccessControl.PropagationFlags]::None,
        [System.Security.AccessControl.AccessControlType]::Allow
    )
    foreach ($dir in $targets) {
        try {
            if (-not (Test-Path $dir)) {
                New-Item -ItemType Directory -Force -Path $dir | Out-Null
            }
            $acl = Get-Acl -Path $dir
            $acl.SetAccessRule($rule)
            Set-Acl -Path $dir -AclObject $acl
        } catch {
            Write-TakeoverLog "  -> WARN: 设置数据目录权限跳过 ($dir): $($_.Exception.Message)" 'Yellow'
        }
    }
}

try {
    Ensure-DataDirectoryAcl $DataRoot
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

    $snapshot = Load-OrCreateSnapshot

    # [1/4] Dynamically discover & disable OEM services, processes, UWP StartupTasks, Win32 Run & Startup links
    Write-TakeoverLog '[1/4] 正在动态扫描并安全屏蔽原厂控制中心服务与全部自启入口...' 'Cyan'
    if ($PauseOriginalGcuBridge -ne 0) {
        # (1a) User-mode OEM Windows Services (strictly excluding kernel drivers such as UWACPIDriver)
        $knownOemSvcs = @('GCUBridge', 'MyUNIWillService', 'UniwillService', 'ControlCenterService', 'GamingCenterService', 'MechrevoControlService')
        $targetServices = New-Object System.Collections.Generic.List[string]
        try {
            $svcRoot = 'HKLM:\SYSTEM\CurrentControlSet\Services'
            Get-ChildItem -Path $svcRoot -ErrorAction SilentlyContinue | ForEach-Object {
                $name = $_.PSChildName
                if ((Test-IsExcludedNonOem $name) -or (Test-IsKernelDriverName $name)) { return }
                $props = Get-ItemProperty -Path $_.PSPath -ErrorAction SilentlyContinue
                if (-not $props) { return }
                $svcType = 0
                if ($null -ne $props.Type) { $svcType = [int]$props.Type }
                # Never touch kernel/filesystem drivers (bits 0..1 set without Win32 bits 4..5)
                if ((($svcType -band 0x03) -ne 0) -and (($svcType -band 0x30) -eq 0)) { return }

                $imgPath = [string]$props.ImagePath
                $isKnown = $knownOemSvcs -contains $name
                $isOemPath = (-not [string]::IsNullOrWhiteSpace($imgPath)) -and ($imgPath -match '\\OEM\\') -and (Test-MatchesOemToken $imgPath)
                if ($isKnown -or $isOemPath) {
                    if (-not $targetServices.Contains($name)) { $targetServices.Add($name) }
                }
            }
        } catch {
            Write-TakeoverLog "  -> WARN: 枚举服务项时异常: $($_.Exception.Message)" 'Yellow'
        }

        foreach ($oemSvcName in $targetServices) {
            $orig = Get-Service -Name $oemSvcName -ErrorAction SilentlyContinue
            if (-not $orig) { continue }

            $alreadySnap = $snapshot.Services | Where-Object { $_.Name -eq $oemSvcName } | Select-Object -First 1
            if (-not $alreadySnap) {
                $regStart = 2
                try {
                    $sp = Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$oemSvcName" -ErrorAction SilentlyContinue
                    if ($null -ne $sp.Start) { $regStart = [int]$sp.Start }
                } catch { }
                $snapshot.Services += [pscustomobject]@{
                    Name              = $oemSvcName
                    OriginalStartMode = $regStart
                    WasRunning        = ($orig.Status -eq 'Running')
                }
            }

            try {
                & sc.exe config $oemSvcName start= disabled | Out-Null
                Set-Service -Name $oemSvcName -StartupType Disabled -ErrorAction SilentlyContinue
                Write-TakeoverLog "  -> 已禁用原厂服务: $oemSvcName" 'Yellow'
            } catch {
                Write-TakeoverLog "  -> WARN: 禁用 $oemSvcName 自启失败: $($_.Exception.Message)" 'Yellow'
            }

            if ($orig.Status -ne 'Stopped') {
                Stop-Service -Name $oemSvcName -Force -ErrorAction SilentlyContinue
                for ($i = 0; $i -lt 20; $i++) {
                    Start-Sleep -Milliseconds 200
                    $cur = Get-Service -Name $oemSvcName -ErrorAction SilentlyContinue
                    if (-not $cur -or $cur.Status -eq 'Stopped') { break }
                }
            }
            Get-Process -Name $oemSvcName -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Write-TakeoverLog "  -> 已停止原厂服务: $oemSvcName" 'Yellow'
        }

        # (1b) Stop OEM running processes (known names + executables under Program Files\OEM\)
        $oemProcs = @(
            'GCUService', 'OSDTpDetect', 'SystrayComponent',
            'ControlCenter', 'ControlCenter3', 'ControlCenterU', 'ControlCenterTray',
            'GamingCenter', 'GamingCenterTray', 'UniwillService', 'MechrevoControlCenter', 'GCUBridge'
        )
        for ($pass = 0; $pass -lt 2; $pass++) {
            Get-Process -Name $oemProcs -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            try {
                Get-Process -ErrorAction SilentlyContinue | ForEach-Object {
                    try {
                        $pPath = $_.Path
                        if (-not [string]::IsNullOrWhiteSpace($pPath) -and ($pPath -match '\\Program Files( \(x86\))?\\OEM\\') -and (-not (Test-IsExcludedNonOem $pPath))) {
                            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
                        }
                    } catch { }
                }
            } catch { }
            if ($pass -eq 0) { Start-Sleep -Milliseconds 350 }
        }
        Write-TakeoverLog '  -> 已结束全部原厂控制中心后台与托盘进程' 'Yellow'

        # (1c) Block ALL OEM UWP StartupTasks across HKCU and all loaded user hives in HKEY_USERS
        $uwpBaseRel = 'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData'
        $userHiveRoots = New-Object System.Collections.Generic.List[string]
        $userHiveRoots.Add('HKCU:')
        Get-ChildItem 'Registry::HKEY_USERS' -ErrorAction SilentlyContinue | ForEach-Object {
            if ($_.PSChildName -notmatch '_Classes$' -and $_.PSChildName -ne '.DEFAULT') {
                $userHiveRoots.Add($_.PSPath)
            }
        }

        $seenUwpPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        $uwpBlockedCount = 0
        foreach ($hiveRoot in $userHiveRoots) {
            $uwpRoot = Join-Path $hiveRoot $uwpBaseRel
            if (-not (Test-Path $uwpRoot)) { continue }

            Get-ChildItem -Path $uwpRoot -ErrorAction SilentlyContinue | ForEach-Object {
                $pkgName = $_.PSChildName
                if (-not (Test-MatchesOemToken $pkgName)) { return }

                Get-ChildItem -Path $_.PSPath -ErrorAction SilentlyContinue | ForEach-Object {
                    $taskPath = $_.PSPath
                    $taskName = $_.PSChildName
                    $taskProps = Get-ItemProperty -Path $taskPath -ErrorAction SilentlyContinue
                    $hasState = ($null -ne $taskProps) -and ($null -ne $taskProps.PSObject.Properties['State'])
                    $isKnownTask = $taskName -match 'ControlCenter|GamingCenter|Tray|Startup'
                    if (-not ($hasState -or $isKnownTask)) { return }

                    if (-not $seenUwpPaths.Add($taskPath)) { return }
                    $origState = if ($hasState) { [int]$taskProps.State } else { 2 }

                    $alreadySnap = $snapshot.UwpTasks | Where-Object { $_.RegistryPath -eq $taskPath } | Select-Object -First 1
                    if (-not $alreadySnap) {
                        $snapshot.UwpTasks += [pscustomobject]@{
                            RegistryPath  = $taskPath
                            OriginalState = $origState
                        }
                    }

                    try {
                        Set-ItemProperty -Path $taskPath -Name 'State' -Value 1 -Type DWord -ErrorAction SilentlyContinue
                        $uwpBlockedCount++
                        Write-TakeoverLog "  -> 已屏蔽 UWP 自启项: $pkgName\$taskName (原状态=$origState)" 'Yellow'
                    } catch { }
                }
            }
        }
        if ($uwpBlockedCount -eq 0) {
            Write-TakeoverLog '  -> 未发现活跃的原厂 UWP 自启项' 'Gray'
        }

        # (1d) Disable OEM Win32 Run entries via Windows StartupApproved (preserves original Run values!)
        $runSpecs = New-Object System.Collections.Generic.List[object]
        $runSpecs.Add([pscustomobject]@{ RunPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'; ApprovedPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run' })
        $runSpecs.Add([pscustomobject]@{ RunPath = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run'; ApprovedPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32' })
        foreach ($hiveRoot in $userHiveRoots) {
            $runSpecs.Add([pscustomobject]@{
                RunPath      = (Join-Path $hiveRoot 'Software\Microsoft\Windows\CurrentVersion\Run')
                ApprovedPath = (Join-Path $hiveRoot 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run')
            })
        }

        $disabledBytes = [byte[]](3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
        $seenApproved = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($spec in $runSpecs) {
            if (-not (Test-Path $spec.RunPath)) { continue }
            $runProps = Get-ItemProperty -Path $spec.RunPath -ErrorAction SilentlyContinue
            if (-not $runProps) { continue }

            foreach ($prop in $runProps.PSObject.Properties) {
                if ($prop.Name -in @('PSPath', 'PSParentPath', 'PSChildName', 'PSDrive', 'PSProvider')) { continue }
                $valName = [string]$prop.Name
                $valData = [string]$prop.Value
                if ((Test-IsExcludedNonOem $valName) -or (Test-IsExcludedNonOem $valData)) { continue }

                $isOemRun = (Test-MatchesOemToken $valName) -or (Test-MatchesOemToken $valData) -or ($valData -match '\\OEM\\')
                if (-not $isOemRun) { continue }

                $dedupeKey = "$($spec.ApprovedPath)|$valName"
                if (-not $seenApproved.Add($dedupeKey)) { continue }

                if (-not (Test-Path $spec.ApprovedPath)) {
                    New-Item -Path $spec.ApprovedPath -Force | Out-Null
                }

                $alreadySnap = $snapshot.RunApproved | Where-Object { $_.ApprovedKeyPath -eq $spec.ApprovedPath -and $_.ValueName -eq $valName } | Select-Object -First 1
                if (-not $alreadySnap) {
                    $existed = $false
                    $origB64 = ''
                    try {
                        $apProps = Get-ItemProperty -Path $spec.ApprovedPath -ErrorAction SilentlyContinue
                        if ($null -ne $apProps -and $null -ne $apProps.PSObject.Properties[$valName]) {
                            $rawBytes = [byte[]]$apProps.$valName
                            $existed = $true
                            $origB64 = [Convert]::ToBase64String($rawBytes)
                        }
                    } catch { }
                    $snapshot.RunApproved += [pscustomobject]@{
                        ApprovedKeyPath     = $spec.ApprovedPath
                        ValueName           = $valName
                        ExistedBefore       = $existed
                        OriginalBytesBase64 = $origB64
                    }
                }

                try {
                    Set-ItemProperty -Path $spec.ApprovedPath -Name $valName -Value $disabledBytes -Type Binary -ErrorAction SilentlyContinue
                    Write-TakeoverLog "  -> 已通过 StartupApproved 屏蔽原厂启动项: $valName" 'Yellow'
                } catch { }
            }
        }

        # (1e) Back up & move OEM Startup folder .lnk shortcuts (non-destructive)
        $startupDirs = New-Object System.Collections.Generic.List[string]
        $commonStartup = [Environment]::GetFolderPath('CommonStartup')
        if (-not [string]::IsNullOrWhiteSpace($commonStartup) -and (Test-Path $commonStartup)) { $startupDirs.Add($commonStartup) }
        $userStartup = [Environment]::GetFolderPath('Startup')
        if (-not [string]::IsNullOrWhiteSpace($userStartup) -and (Test-Path $userStartup)) { $startupDirs.Add($userStartup) }

        # Also inspect loaded interactive user profile startup folders (for when script runs elevated as another admin)
        try {
            Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList' -ErrorAction SilentlyContinue | ForEach-Object {
                $pImg = (Get-ItemProperty -Path $_.PSPath -ErrorAction SilentlyContinue).ProfileImagePath
                if (-not [string]::IsNullOrWhiteSpace($pImg)) {
                    $cand = Join-Path $pImg 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup'
                    if ((Test-Path $cand) -and (-not $startupDirs.Contains($cand))) { $startupDirs.Add($cand) }
                }
            }
        } catch { }

        foreach ($dir in $startupDirs) {
            Get-ChildItem -Path $dir -Filter '*.lnk' -ErrorAction SilentlyContinue | ForEach-Object {
                $lnk = $_.FullName
                $target = Get-ShortcutTargetPath $lnk
                if ((Test-IsExcludedNonOem $_.Name) -or (Test-IsExcludedNonOem $target)) { return }
                if ((Test-MatchesOemToken $_.Name) -or (Test-MatchesOemToken $target) -or ($target -match '\\OEM\\')) {
                    New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null
                    $backupName = "{0}_{1}" -f ([Guid]::NewGuid().ToString('N').Substring(0, 8)), $_.Name
                    $backupPath = Join-Path $BackupDir $backupName
                    Move-Item -Path $lnk -Destination $backupPath -Force -ErrorAction SilentlyContinue
                    if (Test-Path $backupPath) {
                        $snapshot.StartupLinks += [pscustomobject]@{
                            OriginalPath = $lnk
                            BackupPath   = $backupPath
                        }
                        Write-TakeoverLog "  -> 已暂存移除原厂启动快捷方式: $($_.Name)" 'Yellow'
                    }
                }
            }
        }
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

    # Grant Authenticated Users narrow Start/Stop/Query permissions (RP/WP/LC) ONLY on MechrevoConsoleService (ADR-0010)
    # so "彻底退出" cleanly stops the service and reopening Console restarts it with zero UAC (cannot alter config/binPath/DACL).
    try {
        $sdRaw = ((& sc.exe sdshow $ServiceName 2>&1) | Where-Object { $_ -match '^D:' } | Select-Object -First 1)
        if (-not [string]::IsNullOrWhiteSpace($sdRaw)) {
            $sdTrim = $sdRaw.Trim()
            $auAce = '(A;;CCLCSWRPWPLOCRRC;;;AU)'
            if ($sdTrim.IndexOf($auAce, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
                $saclIdx = $sdTrim.IndexOf('S:(')
                $newSddl = if ($saclIdx -gt 0) {
                    $sdTrim.Insert($saclIdx, $auAce)
                } else {
                    $sdTrim + $auAce
                }
                $sdSetOut = (& sc.exe sdset $ServiceName $newSddl 2>&1) -join ' '
                Write-TakeoverLog "  -> 已配置服务受控启停权限 (AU RP/WP/LC): exit=$LASTEXITCODE $sdSetOut" 'Gray'
            }
        }
    } catch {
        Write-TakeoverLog "  -> WARN: 配置服务受控启停权限跳过: $($_.Exception.Message)" 'Yellow'
    }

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

    # [3/4] Disable legacy & OEM scheduled tasks (non-fatal, snapshotted for lossless restore)
    if ($DisableLegacyStartupTask -ne 0 -or $PauseOriginalGcuBridge -ne 0) {
        Write-TakeoverLog '[3/4] 正在接管原厂及旧版开机计划任务...' 'Cyan'
        try {
            Get-ScheduledTask -ErrorAction SilentlyContinue | ForEach-Object {
                $tName = $_.TaskName
                $tPath = $_.TaskPath
                if (Test-IsExcludedNonOem $tName) { return }

                $isLegacy = ($DisableLegacyStartupTask -ne 0) -and ($tName -eq 'Mechrevo-Startup-Balanced')
                $isOemTask = $false
                if ($PauseOriginalGcuBridge -ne 0) {
                    if (Test-MatchesOemToken $tName) {
                        $isOemTask = $true
                    } elseif ($_.Actions) {
                        foreach ($act in $_.Actions) {
                            $execStr = "$($act.Execute) $($act.Arguments)"
                            if ((-not (Test-IsExcludedNonOem $execStr)) -and ((Test-MatchesOemToken $execStr) -or ($execStr -match '\\OEM\\'))) {
                                $isOemTask = $true
                                break
                            }
                        }
                    }
                }

                if (-not ($isLegacy -or $isOemTask)) { return }

                $alreadySnap = $snapshot.ScheduledTasks | Where-Object { $_.TaskPath -eq $tPath -and $_.TaskName -eq $tName } | Select-Object -First 1
                if (-not $alreadySnap) {
                    $snapshot.ScheduledTasks += [pscustomobject]@{
                        TaskPath   = $tPath
                        TaskName   = $tName
                        WasEnabled = ($_.State -ne 'Disabled')
                    }
                }

                if ($_.State -ne 'Disabled') {
                    Disable-ScheduledTask -TaskPath $tPath -TaskName $tName -ErrorAction SilentlyContinue | Out-Null
                    Write-TakeoverLog "  -> 已禁用计划任务: $tPath$tName" 'Green'
                }
            }
        } catch {
            Write-TakeoverLog "  -> WARN: 计划任务处理跳过: $($_.Exception.Message)" 'Yellow'
        }
    }

    Save-Snapshot $snapshot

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

    Write-TakeoverLog 'SUCCESS: 无损接管完成！原厂控制台服务与全部自启入口已安全屏蔽并留存还原快照。' 'Green'
    exit 0
}
catch {
    Write-TakeoverLog "ERROR: $($_.Exception.Message)" 'Red'
    exit 1
}
