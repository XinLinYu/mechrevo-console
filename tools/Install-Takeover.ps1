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
    [int]$LaunchTrayNow = 0,
    [int]$SimulateServiceStartFailure = 0
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'MechrevoConsoleService'
$RepoRoot = Split-Path -Parent $PSScriptRoot
$DataRoot = if (-not [string]::IsNullOrWhiteSpace($env:MECHREVO_CONSOLE_DATA_DIR)) {
    $env:MECHREVO_CONSOLE_DATA_DIR
} else {
    Join-Path $env:ProgramData 'MechrevoConsole'
}
$LogDir              = Join-Path $DataRoot 'logs'
$LogFile             = Join-Path $LogDir 'takeover.log'
$RollbackReceiptFile = Join-Path $LogDir 'takeover-rollback-status.txt'
$SnapshotFile        = Join-Path $DataRoot 'oem-takeover-snapshot.json'
$BackupDir           = Join-Path $DataRoot 'oem-startup-backup'
$script:ExitCodeRollbackVerified   = 42
$script:ExitCodeRollbackUnverified = 43

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
"" | Set-Content -Path $LogFile -Encoding UTF8
if (Test-Path $RollbackReceiptFile) { Remove-Item -Path $RollbackReceiptFile -Force -ErrorAction SilentlyContinue }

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
        $tmpPath = "$SnapshotFile.$PID.tmp"
        Set-Content -Path $tmpPath -Value $json -Encoding UTF8
        Move-Item -Path $tmpPath -Destination $SnapshotFile -Force
        return $true
    } catch {
        Write-TakeoverLog "  -> WARN: 写入接管快照失败: $($_.Exception.Message)" 'Yellow'
        return $false
    }
}

function Get-ServiceStartModeDword {
    param([string]$Name)
    try {
        $sp = Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$Name" -ErrorAction SilentlyContinue
        if ($null -ne $sp -and $null -ne $sp.Start) { return [int]$sp.Start }
    } catch { }
    return -1
}

function Convert-StartModeToScArg {
    param([int]$Mode)
    switch ($Mode) {
        3 { return 'demand' }
        4 { return 'disabled' }
        default { return 'auto' }
    }
}

function Set-ServiceStartModeVerified {
    param([string]$Name, [int]$TargetMode)
    $scArg = Convert-StartModeToScArg $TargetMode
    $out = (& sc.exe config $Name start= $scArg 2>&1) -join ' '
    $code = $LASTEXITCODE
    $actual = Get-ServiceStartModeDword $Name
    if ($code -ne 0 -or $actual -ne $TargetMode) {
        throw "配置服务 $Name 启动类型 ($scArg) 校验失败: exit=$code actual=$actual expected=$TargetMode detail=$out"
    }
}

$script:KnownOemServices       = @('GCUBridge', 'MyUNIWillService', 'UniwillService', 'ControlCenterService', 'GamingCenterService', 'MechrevoControlService')
$script:ModifiedOemServices    = New-Object System.Collections.Generic.List[object]
$script:ModifiedUwpTasks       = New-Object System.Collections.Generic.List[object]
$script:ModifiedRunApproved    = New-Object System.Collections.Generic.List[object]
$script:MovedStartupLinks      = New-Object System.Collections.Generic.List[object]
$script:DisabledScheduledTasks = New-Object System.Collections.Generic.List[object]
$script:OurServiceExistedBefore = $false
$script:OurServicePrevStart     = -1
$script:OurServiceModified      = $false
$script:CurrentSnapshot         = $null

function Resolve-OemServiceRollbackTarget {
    param(
        [int]$SnapshotOriginalStartMode = -1,
        [bool]$SnapshotWasRunning = $false,
        [bool]$HasSnapshotEntry = $false,
        [int]$CurrentStartMode = -1,
        [bool]$CurrentWasRunning = $false,
        [bool]$IsOverwriteUpgrade = $false,
        [bool]$IsKnownOemService = $false
    )

    # Always prefer pre-takeover snapshot state over the already-disabled state left by an older version during overwrite upgrade.
    if ($HasSnapshotEntry -and ($SnapshotOriginalStartMode -in @(2, 3))) {
        return [pscustomobject]@{
            StartMode   = $SnapshotOriginalStartMode
            ShouldStart = ($SnapshotWasRunning -or ($SnapshotOriginalStartMode -eq 2))
        }
    }

    if ($HasSnapshotEntry -and ($SnapshotOriginalStartMode -eq 4)) {
        if ($IsOverwriteUpgrade -and $IsKnownOemService) {
            return [pscustomobject]@{ StartMode = 2; ShouldStart = $true }
        }
        return [pscustomobject]@{ StartMode = 4; ShouldStart = $false }
    }

    if (($CurrentStartMode -eq 4) -and $IsOverwriteUpgrade -and $IsKnownOemService) {
        return [pscustomobject]@{ StartMode = 2; ShouldStart = $true }
    }

    $norm = switch ($CurrentStartMode) {
        3 { 3 }
        4 { 4 }
        default { 2 }
    }
    return [pscustomobject]@{
        StartMode   = $norm
        ShouldStart = ($CurrentWasRunning -or ($norm -eq 2))
    }
}

function Invoke-TakeoverRollback {
    param([string]$FailureReason)
    Write-TakeoverLog "ROLLBACK: 安装/接管失败 ($FailureReason)，正在自动回滚并恢复原厂服务至可用状态..." 'Yellow'
    $rollbackFailures = New-Object System.Collections.Generic.List[string]
    $ourServiceConfirmedStopped = $false
    $ourServiceConfirmedManualOrRemoved = $false

    # 1. Stop MechrevoConsoleService FIRST and verify it is either:
    #    (a) explicitly Stopped with 0 residual processes AND read back as Manual (3), OR
    #    (b) confirmed removed from both SCM and Services registry with 0 residual processes.
    #    Only when this gate passes may rollback alter OEM startup config or start OEM services.
    if ($script:OurServiceModified -or $script:OurServiceExistedBefore) {
        try {
            $ourSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
            if ($ourSvc -and $ourSvc.Status -ne 'Stopped') {
                Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
                for ($i = 0; $i -lt 15; $i++) {
                    Start-Sleep -Milliseconds 200
                    $cur = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
                    if ($cur -and $cur.Status -eq 'Stopped') { break }
                    if (-not $script:OurServiceExistedBefore -and -not $cur) { break }
                }
            }
            Get-Process -Name 'Mechrevo.Service' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            $ourProcsAfterStop = @(Get-Process -Name 'Mechrevo.Service' -ErrorAction SilentlyContinue | Where-Object { $null -ne $_ })
            $ourAfterStop = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

            if ($script:OurServiceExistedBefore) {
                # Existing service on overwrite upgrade MUST be explicitly observed as Stopped with zero residual Mechrevo.Service processes (null/unknown is NOT Stopped!)
                if ($null -ne $ourAfterStop -and $ourAfterStop.Status -eq 'Stopped' -and $ourProcsAfterStop.Count -eq 0) {
                    $ourServiceConfirmedStopped = $true
                } else {
                    $stLabel = if ($null -ne $ourAfterStop) { [string]$ourAfterStop.Status } else { 'Unknown' }
                    $rollbackFailures.Add("$ServiceName 未能确认停止 (status=$stLabel, procs=$($ourProcsAfterStop.Count))")
                    Write-TakeoverLog "  -> ROLLBACK ERROR: $ServiceName 未能确认停止 (status=$stLabel, procs=$($ourProcsAfterStop.Count))" 'Red'
                }

                if ($null -ne $ourSvc -or $null -ne $ourAfterStop) {
                    $global:LASTEXITCODE = 0
                    $cfgOurOut = (& sc.exe config $ServiceName start= demand 2>&1) -join ' '
                    $cfgOurCode = $LASTEXITCODE
                    $actualOur = Get-ServiceStartModeDword $ServiceName
                    if ($cfgOurCode -ne 0 -or $actualOur -ne 3) {
                        $rollbackFailures.Add("$ServiceName 设为手动失败 (exit=$cfgOurCode, 读回=$actualOur)")
                        Write-TakeoverLog "  -> ROLLBACK ERROR: 覆盖升级失败回滚 $ServiceName 设为手动未确认 (exit=$cfgOurCode, 期望=3, 读回=$actualOur) $cfgOurOut" 'Red'
                    } else {
                        $ourServiceConfirmedManualOrRemoved = $true
                        Write-TakeoverLog "  -> ROLLBACK: 覆盖升级失败，已将 $ServiceName 设为手动 (读回=$actualOur) 以防重启后与原厂冲突" 'Yellow'
                    }
                }
            } else {
                if (($null -eq $ourAfterStop -or $ourAfterStop.Status -eq 'Stopped') -and $ourProcsAfterStop.Count -eq 0) {
                    $ourServiceConfirmedStopped = $true
                } else {
                    $stLabel = if ($null -ne $ourAfterStop) { [string]$ourAfterStop.Status } else { 'Unknown' }
                    $rollbackFailures.Add("$ServiceName 未能确认停止 (status=$stLabel, procs=$($ourProcsAfterStop.Count))")
                    Write-TakeoverLog "  -> ROLLBACK ERROR: $ServiceName 未能确认停止 (status=$stLabel, procs=$($ourProcsAfterStop.Count))" 'Red'
                }

                if ($null -ne $ourAfterStop) {
                    $global:LASTEXITCODE = 0
                    $delOut = (& sc.exe delete $ServiceName 2>&1) -join ' '
                    $delCode = $LASTEXITCODE
                    if ($delCode -ne 0) {
                        $rollbackFailures.Add("移除新创建的 $ServiceName 失败 (exit=$delCode)")
                        Write-TakeoverLog "  -> ROLLBACK ERROR: 移除本次新创建的 $ServiceName 失败 (exit=$delCode) $delOut" 'Red'
                    } else {
                        $removedVerified = $false
                        for ($d = 0; $d -lt 10; $d++) {
                            $chkSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
                            $chkStart = Get-ServiceStartModeDword $ServiceName
                            if ($null -eq $chkSvc -and $chkStart -lt 0) {
                                $removedVerified = $true
                                break
                            }
                            Start-Sleep -Milliseconds 150
                        }
                        if ($removedVerified) {
                            $ourServiceConfirmedManualOrRemoved = $true
                            Write-TakeoverLog "  -> ROLLBACK: 已移除本次新创建的 $ServiceName 并核验确认" 'Yellow'
                        } else {
                            $rollbackFailures.Add("移除新创建的 $ServiceName 后仍检测到残留注册项")
                            Write-TakeoverLog "  -> ROLLBACK ERROR: 移除本次新创建的 $ServiceName 后未能核验已移除 $delOut" 'Red'
                        }
                    }
                } else {
                    $chkStart = Get-ServiceStartModeDword $ServiceName
                    if ($chkStart -lt 0 -and $ourProcsAfterStop.Count -eq 0) {
                        $ourServiceConfirmedManualOrRemoved = $true
                    } else {
                        $rollbackFailures.Add("$ServiceName 未能确认移除 (start=$chkStart, procs=$($ourProcsAfterStop.Count))")
                        Write-TakeoverLog "  -> ROLLBACK ERROR: $ServiceName 未能确认移除 (start=$chkStart, procs=$($ourProcsAfterStop.Count))" 'Red'
                    }
                }
            }
        } catch {
            $ourServiceConfirmedStopped = $false
            $ourServiceConfirmedManualOrRemoved = $false
            $rollbackFailures.Add("$ServiceName 回滚异常: $($_.Exception.Message)")
            Write-TakeoverLog "  -> ROLLBACK ERROR ($ServiceName): $($_.Exception.Message)" 'Red'
        }
    } else {
        try {
            $liveOur = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
            $liveProcs = @(Get-Process -Name 'Mechrevo.Service' -ErrorAction SilentlyContinue | Where-Object { $null -ne $_ })
            $liveStart = Get-ServiceStartModeDword $ServiceName
            if ($null -eq $liveOur -and $liveStart -lt 0 -and $liveProcs.Count -eq 0) {
                $ourServiceConfirmedStopped = $true
                $ourServiceConfirmedManualOrRemoved = $true
            } elseif ($null -ne $liveOur -and $liveOur.Status -eq 'Stopped' -and $liveStart -eq 3 -and $liveProcs.Count -eq 0) {
                $ourServiceConfirmedStopped = $true
                $ourServiceConfirmedManualOrRemoved = $true
            } else {
                $stLabel = if ($null -ne $liveOur) { [string]$liveOur.Status } else { 'Unknown' }
                $rollbackFailures.Add("$ServiceName 未确认停止且为手动或已移除 (status=$stLabel, start=$liveStart, procs=$($liveProcs.Count))")
                Write-TakeoverLog "  -> ROLLBACK ERROR: $ServiceName 未确认停止且为手动或已移除 (status=$stLabel, start=$liveStart, procs=$($liveProcs.Count))" 'Red'
            }
        } catch {
            $ourServiceConfirmedStopped = $false
            $ourServiceConfirmedManualOrRemoved = $false
            $rollbackFailures.Add("查询 $ServiceName 状态异常: $($_.Exception.Message)")
            Write-TakeoverLog "  -> ROLLBACK ERROR: 查询 $ServiceName 状态异常: $($_.Exception.Message)" 'Red'
        }
    }

    $ourServiceSafeForOemRestore = ($ourServiceConfirmedStopped -and $ourServiceConfirmedManualOrRemoved)

    # 2. Restore OEM services to pre-takeover usable state (preferring snapshot over already-disabled state from an older version)
    $restoreQueue = New-Object System.Collections.Generic.List[object]
    $queuedNames = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    for ($i = $script:ModifiedOemServices.Count - 1; $i -ge 0; $i--) {
        $item = $script:ModifiedOemServices[$i]
        if ($queuedNames.Add($item.Name)) {
            $restoreQueue.Add($item)
        }
    }

    if ($PauseOriginalGcuBridge -ne 0 -and $script:CurrentSnapshot -and $script:CurrentSnapshot.Services) {
        foreach ($snapSvc in @($script:CurrentSnapshot.Services)) {
            if (-not $snapSvc -or [string]::IsNullOrWhiteSpace($snapSvc.Name)) { continue }
            if ($queuedNames.Add($snapSvc.Name)) {
                $curMode = Get-ServiceStartModeDword $snapSvc.Name
                $liveObj = Get-Service -Name $snapSvc.Name -ErrorAction SilentlyContinue
                $restoreQueue.Add([pscustomobject]@{
                    Name                = $snapSvc.Name
                    SnapshotOrigStart   = [int]$snapSvc.OriginalStartMode
                    SnapshotWasRunning  = [bool]$snapSvc.WasRunning
                    HasSnapshotEntry    = $true
                    PrevStartMode       = $curMode
                    PrevWasRunning      = ($null -ne $liveObj -and $liveObj.Status -eq 'Running')
                    IsKnownOemService   = ($script:KnownOemServices -contains $snapSvc.Name)
                })
            }
        }
    }

    foreach ($item in $restoreQueue) {
        try {
            $svcObj = Get-Service -Name $item.Name -ErrorAction SilentlyContinue
            if (-not $svcObj) { continue }

            $target = Resolve-OemServiceRollbackTarget `
                -SnapshotOriginalStartMode ([int]$item.SnapshotOrigStart) `
                -SnapshotWasRunning ([bool]$item.SnapshotWasRunning) `
                -HasSnapshotEntry ([bool]$item.HasSnapshotEntry) `
                -CurrentStartMode ([int]$item.PrevStartMode) `
                -CurrentWasRunning ([bool]$item.PrevWasRunning) `
                -IsOverwriteUpgrade ([bool]$script:OurServiceExistedBefore) `
                -IsKnownOemService ([bool]$item.IsKnownOemService)

            if (-not $ourServiceSafeForOemRestore) {
                $rollbackFailures.Add("因 $ServiceName 未确认停止且读回手动（或已移除），已保留原厂服务 $($item.Name) 当前启动配置且未启动")
                Write-TakeoverLog "  -> ROLLBACK ERROR: $ServiceName 未通过停机/手动/移除门禁 (stopped=$ourServiceConfirmedStopped, manualOrRemoved=$ourServiceConfirmedManualOrRemoved)，保留原厂服务 $($item.Name) 当前启动配置且不调用 Start-Service" 'Red'
                continue
            }

            $restoreArg = Convert-StartModeToScArg ([int]$target.StartMode)
            $global:LASTEXITCODE = 0
            $scOut = (& sc.exe config $item.Name start= $restoreArg 2>&1) -join ' '
            $scCode = $LASTEXITCODE
            $actual = Get-ServiceStartModeDword $item.Name
            if ($scCode -ne 0 -or $actual -ne [int]$target.StartMode) {
                $rollbackFailures.Add("原厂服务 $($item.Name) 启动类型恢复失败 (exit=$scCode, 期望=$($target.StartMode), 读回=$actual)")
                Write-TakeoverLog "  -> ROLLBACK ERROR: 恢复原厂服务 $($item.Name) 启动类型失败 -> $restoreArg (exit=$scCode, 期望=$($target.StartMode), 读回=$actual) $scOut" 'Red'
            } else {
                Write-TakeoverLog "  -> ROLLBACK: 恢复原厂服务 $($item.Name) 启动类型 -> $restoreArg (期望=$($target.StartMode), 读回=$actual)" 'Yellow'
            }

            if ($target.ShouldStart) {
                $svc = Get-Service -Name $item.Name -ErrorAction SilentlyContinue
                if ($svc -and $svc.Status -ne 'Running' -and $actual -ne 4) {
                    try { Start-Service -Name $item.Name -ErrorAction Stop } catch { }
                    for ($w = 0; $w -lt 25; $w++) {
                        Start-Sleep -Milliseconds 200
                        $svc = Get-Service -Name $item.Name -ErrorAction SilentlyContinue
                        if ($svc -and $svc.Status -eq 'Running') { break }
                    }
                }
                $finalSt = if ($svc) { [string]$svc.Status } else { 'Missing' }
                if ($finalSt -ne 'Running') {
                    $rollbackFailures.Add("原厂服务 $($item.Name) 未能恢复运行 (status=$finalSt)")
                    Write-TakeoverLog "  -> ROLLBACK ERROR: 重新拉起原厂服务 $($item.Name) 失败 状态=$finalSt" 'Red'
                } else {
                    Write-TakeoverLog "  -> ROLLBACK: 重新拉起原厂服务 $($item.Name) 状态=$finalSt" 'Green'
                }
            }
        } catch {
            $rollbackFailures.Add("原厂服务 $($item.Name) 回滚异常: $($_.Exception.Message)")
            Write-TakeoverLog "  -> ROLLBACK ERROR ($($item.Name)): $($_.Exception.Message)" 'Red'
        }
    }

    if (-not $ourServiceSafeForOemRestore) {
        Write-TakeoverLog "  -> ROLLBACK ERROR: 因 $ServiceName 未通过停机/手动/移除门禁，已跳过恢复原厂自启入口以防止两套软件双自启" 'Red'
        Write-TakeoverLog ("ROLLBACK FAILED: 部分服务或启动项回滚未确认成功，原厂服务可能仍不可用！失败项: " + ($rollbackFailures -join '；')) 'Red'
        return $false
    }

    # 3. Restore UWP StartupTasks to pre-takeover snapshot state (plus any new items modified in this run)
    $restoredUwp = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if ($PauseOriginalGcuBridge -ne 0 -and $script:CurrentSnapshot -and $script:CurrentSnapshot.UwpTasks) {
        foreach ($u in @($script:CurrentSnapshot.UwpTasks)) {
            if (-not $u -or [string]::IsNullOrWhiteSpace($u.RegistryPath)) { continue }
            if ($restoredUwp.Add($u.RegistryPath) -and (Test-Path $u.RegistryPath)) {
                try {
                    $origState = if ($null -ne $u.OriginalState) { [int]$u.OriginalState } else { 2 }
                    Set-ItemProperty -Path $u.RegistryPath -Name 'State' -Value $origState -Type DWord -ErrorAction Stop
                } catch {
                    $rollbackFailures.Add("恢复 UWP 自启项失败 ($($u.RegistryPath)): $($_.Exception.Message)")
                }
            }
        }
    }
    foreach ($u in $script:ModifiedUwpTasks) {
        if ($restoredUwp.Add($u.RegistryPath) -and (Test-Path $u.RegistryPath)) {
            try {
                Set-ItemProperty -Path $u.RegistryPath -Name 'State' -Value ([int]$u.PrevState) -Type DWord -ErrorAction Stop
            } catch {
                $rollbackFailures.Add("恢复 UWP 自启项失败 ($($u.RegistryPath)): $($_.Exception.Message)")
            }
        }
    }

    # 4. Restore StartupApproved entries to pre-takeover snapshot state (plus any new items modified in this run)
    $restoredRun = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if ($PauseOriginalGcuBridge -ne 0 -and $script:CurrentSnapshot -and $script:CurrentSnapshot.RunApproved) {
        foreach ($r in @($script:CurrentSnapshot.RunApproved)) {
            if (-not $r -or [string]::IsNullOrWhiteSpace($r.ApprovedKeyPath) -or [string]::IsNullOrWhiteSpace($r.ValueName)) { continue }
            $k = "$($r.ApprovedKeyPath)|$($r.ValueName)"
            if ($restoredRun.Add($k) -and (Test-Path $r.ApprovedKeyPath)) {
                try {
                    if ($r.ExistedBefore -and -not [string]::IsNullOrWhiteSpace($r.OriginalBytesBase64)) {
                        $bytes = [Convert]::FromBase64String($r.OriginalBytesBase64)
                        Set-ItemProperty -Path $r.ApprovedKeyPath -Name $r.ValueName -Value $bytes -Type Binary -ErrorAction Stop
                    } else {
                        Remove-ItemProperty -Path $r.ApprovedKeyPath -Name $r.ValueName -ErrorAction SilentlyContinue
                    }
                } catch {
                    $rollbackFailures.Add("恢复 StartupApproved 失败 ($($r.ValueName)): $($_.Exception.Message)")
                }
            }
        }
    }
    foreach ($r in $script:ModifiedRunApproved) {
        $k = "$($r.ApprovedKeyPath)|$($r.ValueName)"
        if ($restoredRun.Add($k) -and (Test-Path $r.ApprovedKeyPath)) {
            try {
                if ($r.ExistedBefore -and -not [string]::IsNullOrWhiteSpace($r.PrevBytesBase64)) {
                    $bytes = [Convert]::FromBase64String($r.PrevBytesBase64)
                    Set-ItemProperty -Path $r.ApprovedKeyPath -Name $r.ValueName -Value $bytes -Type Binary -ErrorAction Stop
                } else {
                    Remove-ItemProperty -Path $r.ApprovedKeyPath -Name $r.ValueName -ErrorAction SilentlyContinue
                }
            } catch {
                $rollbackFailures.Add("恢复 StartupApproved 失败 ($($r.ValueName)): $($_.Exception.Message)")
            }
        }
    }

    # 5. Restore moved startup .lnk files (snapshot + current run)
    $restoredLinks = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if ($PauseOriginalGcuBridge -ne 0 -and $script:CurrentSnapshot -and $script:CurrentSnapshot.StartupLinks) {
        foreach ($l in @($script:CurrentSnapshot.StartupLinks)) {
            if (-not $l -or [string]::IsNullOrWhiteSpace($l.BackupPath) -or [string]::IsNullOrWhiteSpace($l.OriginalPath)) { continue }
            if ($restoredLinks.Add($l.BackupPath) -and (Test-Path $l.BackupPath)) {
                try {
                    $parentDir = Split-Path -Parent $l.OriginalPath
                    if (-not (Test-Path $parentDir)) { New-Item -ItemType Directory -Force -Path $parentDir | Out-Null }
                    Move-Item -Path $l.BackupPath -Destination $l.OriginalPath -Force -ErrorAction Stop
                } catch {
                    $rollbackFailures.Add("恢复启动快捷方式失败 ($($l.OriginalPath)): $($_.Exception.Message)")
                }
            }
        }
    }
    foreach ($l in $script:MovedStartupLinks) {
        if ($restoredLinks.Add($l.BackupPath) -and (Test-Path $l.BackupPath)) {
            try {
                Move-Item -Path $l.BackupPath -Destination $l.OriginalPath -Force -ErrorAction Stop
            } catch {
                $rollbackFailures.Add("恢复启动快捷方式失败 ($($l.OriginalPath)): $($_.Exception.Message)")
            }
        }
    }

    # 6. Re-enable scheduled tasks (snapshot + current run)
    $restoredTasks = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if ($PauseOriginalGcuBridge -ne 0 -and $script:CurrentSnapshot -and $script:CurrentSnapshot.ScheduledTasks) {
        foreach ($t in @($script:CurrentSnapshot.ScheduledTasks)) {
            if (-not $t -or [string]::IsNullOrWhiteSpace($t.TaskName) -or (-not $t.WasEnabled)) { continue }
            $tPath = if ([string]::IsNullOrWhiteSpace($t.TaskPath)) { '\' } else { $t.TaskPath }
            if ($restoredTasks.Add("$tPath$($t.TaskName)")) {
                try {
                    Enable-ScheduledTask -TaskPath $tPath -TaskName $t.TaskName -ErrorAction Stop | Out-Null
                } catch {
                    $rollbackFailures.Add("恢复计划任务失败 ($tPath$($t.TaskName)): $($_.Exception.Message)")
                }
            }
        }
    }
    foreach ($t in $script:DisabledScheduledTasks) {
        if ($restoredTasks.Add("$($t.TaskPath)$($t.TaskName)")) {
            try {
                Enable-ScheduledTask -TaskPath $t.TaskPath -TaskName $t.TaskName -ErrorAction Stop | Out-Null
            } catch {
                $rollbackFailures.Add("恢复计划任务失败 ($($t.TaskPath)$($t.TaskName)): $($_.Exception.Message)")
            }
        }
    }

    if ($rollbackFailures.Count -eq 0) {
        Write-TakeoverLog 'ROLLBACK: 原厂服务与启动项已按接管前可用状态回滚完毕。' 'Yellow'
        return $true
    }

    Write-TakeoverLog ("ROLLBACK FAILED: 部分服务或启动项回滚未确认成功，原厂服务可能仍不可用！失败项: " + ($rollbackFailures -join '；')) 'Red'
    return $false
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

    $preExistingOurSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($preExistingOurSvc) {
        $script:OurServiceExistedBefore = $true
        $script:OurServicePrevStart = Get-ServiceStartModeDword $ServiceName
    }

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
    $script:CurrentSnapshot = $snapshot

    # [1/4] Dynamically discover & disable OEM services, processes, UWP StartupTasks, Win32 Run & Startup links
    Write-TakeoverLog '[1/4] 正在动态扫描并安全屏蔽原厂控制中心服务与全部自启入口...' 'Cyan'
    if ($PauseOriginalGcuBridge -ne 0) {
        # (1a) User-mode OEM Windows Services (strictly excluding kernel drivers such as UWACPIDriver)
        $knownOemSvcs = $script:KnownOemServices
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

        # Record all OEM service snapshots FIRST and persist snapshot atomically BEFORE mutating ANY OEM service!
        $oemServiceWork = New-Object System.Collections.Generic.List[object]
        foreach ($oemSvcName in $targetServices) {
            $orig = Get-Service -Name $oemSvcName -ErrorAction SilentlyContinue
            if (-not $orig) { continue }

            $curStartMode = Get-ServiceStartModeDword $oemSvcName
            if ($curStartMode -lt 0) { $curStartMode = 2 }
            $curWasRunning = ($orig.Status -eq 'Running')
            $isKnownOem = $knownOemSvcs -contains $oemSvcName

            $alreadySnap = $snapshot.Services | Where-Object { $_.Name -eq $oemSvcName } | Select-Object -First 1
            if ($alreadySnap) {
                $snapOrigStart = if ($null -ne $alreadySnap.PSObject.Properties['OriginalStartMode']) { [int]$alreadySnap.OriginalStartMode } else { 2 }
                $snapWasRunning = if ($null -ne $alreadySnap.PSObject.Properties['WasRunning']) { [bool]$alreadySnap.WasRunning } else { $true }
                $resolvedOrig = Resolve-OemServiceRollbackTarget `
                    -SnapshotOriginalStartMode $snapOrigStart `
                    -SnapshotWasRunning $snapWasRunning `
                    -HasSnapshotEntry $true `
                    -CurrentStartMode $curStartMode `
                    -CurrentWasRunning $curWasRunning `
                    -IsOverwriteUpgrade ([bool]$script:OurServiceExistedBefore) `
                    -IsKnownOemService $isKnownOem
                $alreadySnap | Add-Member -NotePropertyName 'OriginalStartMode' -NotePropertyValue ([int]$resolvedOrig.StartMode) -Force
                $alreadySnap | Add-Member -NotePropertyName 'WasRunning' -NotePropertyValue ([bool]$resolvedOrig.ShouldStart) -Force
                $svcOrigStart = [int]$resolvedOrig.StartMode
                $svcOrigWasRunning = [bool]$resolvedOrig.ShouldStart
            } else {
                $resolvedOrig = Resolve-OemServiceRollbackTarget `
                    -HasSnapshotEntry $false `
                    -CurrentStartMode $curStartMode `
                    -CurrentWasRunning $curWasRunning `
                    -IsOverwriteUpgrade ([bool]$script:OurServiceExistedBefore) `
                    -IsKnownOemService $isKnownOem
                $svcOrigStart = [int]$resolvedOrig.StartMode
                $svcOrigWasRunning = [bool]$resolvedOrig.ShouldStart
                $snapshot.Services += [pscustomobject]@{
                    Name              = $oemSvcName
                    OriginalStartMode = $svcOrigStart
                    WasRunning        = $svcOrigWasRunning
                }
            }

            $oemServiceWork.Add([pscustomobject]@{
                Name               = $oemSvcName
                OrigStartMode      = $svcOrigStart
                OrigWasRunning     = $svcOrigWasRunning
                HasSnapshotEntry   = $true
                PrevStartMode      = $curStartMode
                PrevWasRunning     = $curWasRunning
                IsKnownOemService  = $isKnownOem
            })
        }

        if ($oemServiceWork.Count -gt 0) {
            if (-not (Save-Snapshot $snapshot)) {
                throw "修改原厂服务前无法落盘接管快照 ($SnapshotFile)，已中止接管以防丢失原厂状态"
            }
            Write-TakeoverLog "  -> 已在修改前保存原厂服务快照 ($($oemServiceWork.Count) 项)" 'Gray'
        }

        foreach ($work in $oemServiceWork) {
            $oemSvcName = $work.Name
            $targetMode = if ($RegisterTrayAutoStart -ne 0) { 4 } else { [int]$work.OrigStartMode }
            $script:ModifiedOemServices.Add([pscustomobject]@{
                Name               = $oemSvcName
                SnapshotOrigStart  = [int]$work.OrigStartMode
                SnapshotWasRunning = [bool]$work.OrigWasRunning
                HasSnapshotEntry   = [bool]$work.HasSnapshotEntry
                PrevStartMode      = [int]$work.PrevStartMode
                PrevWasRunning     = [bool]$work.PrevWasRunning
                IsKnownOemService  = [bool]$work.IsKnownOemService
            })

            Set-ServiceStartModeVerified -Name $oemSvcName -TargetMode $targetMode
            if ($RegisterTrayAutoStart -ne 0) {
                Write-TakeoverLog "  -> 已禁用原厂服务自启并读回确认: $oemSvcName" 'Yellow'
            } else {
                $origScStart = Convert-StartModeToScArg $targetMode
                Write-TakeoverLog "  -> 当前未开启本软件自启，已确认原厂服务启动类型 ($origScStart): $oemSvcName" 'Gray'
            }

            $liveSvc = Get-Service -Name $oemSvcName -ErrorAction SilentlyContinue
            if ($liveSvc -and $liveSvc.Status -ne 'Stopped') {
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
                        $script:ModifiedUwpTasks.Add([pscustomobject]@{ RegistryPath = $taskPath; PrevState = $origState })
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

                $curRunExisted = $false
                $curRunB64 = ''
                try {
                    $curApProps = Get-ItemProperty -Path $spec.ApprovedPath -ErrorAction SilentlyContinue
                    if ($null -ne $curApProps -and $null -ne $curApProps.PSObject.Properties[$valName]) {
                        $curRunExisted = $true
                        $curRunB64 = [Convert]::ToBase64String([byte[]]$curApProps.$valName)
                    }
                } catch { }

                try {
                    Set-ItemProperty -Path $spec.ApprovedPath -Name $valName -Value $disabledBytes -Type Binary -ErrorAction SilentlyContinue
                    $script:ModifiedRunApproved.Add([pscustomobject]@{
                        ApprovedKeyPath = $spec.ApprovedPath
                        ValueName       = $valName
                        ExistedBefore   = $curRunExisted
                        PrevBytesBase64 = $curRunB64
                    })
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
                        $script:MovedStartupLinks.Add([pscustomobject]@{
                            OriginalPath = $lnk
                            BackupPath   = $backupPath
                        })
                        Write-TakeoverLog "  -> 已暂存移除原厂启动快捷方式: $($_.Name)" 'Yellow'
                    }
                }
            }
        }
        Save-Snapshot $snapshot | Out-Null
    }

    # [2/4] Install or update MechrevoConsoleService (avoids sc delete 1072 race!)
    Write-TakeoverLog '[2/4] 正在安装并启动独立硬件服务 MechrevoConsoleService...' 'Cyan'
    $svcStartArg = if ($RegisterTrayAutoStart -ne 0) { 'auto' } else { 'demand' }
    $svcTargetDword = if ($RegisterTrayAutoStart -ne 0) { 2 } else { 3 }
    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($existing) {
        $script:OurServiceExistedBefore = $true
        $script:OurServicePrevStart = Get-ServiceStartModeDword $ServiceName
        $script:OurServiceModified = $true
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

        $cfgOut = (& sc.exe config $ServiceName binPath= "`"$ServiceExe`"" start= $svcStartArg DisplayName= "Mechrevo Console Independent Hardware Engine" 2>&1) -join ' '
        $cfgCode = $LASTEXITCODE
        Write-TakeoverLog "  -> sc config ($svcStartArg) exit=$cfgCode $cfgOut"
        if ($cfgCode -ne 0) {
            throw "更新硬件服务配置失败 (sc config exit $cfgCode): $cfgOut"
        }
    } else {
        $script:OurServiceExistedBefore = $false
        $script:OurServiceModified = $true
        $creOut = (& sc.exe create $ServiceName binPath= "`"$ServiceExe`"" start= $svcStartArg DisplayName= "Mechrevo Console Independent Hardware Engine" 2>&1) -join ' '
        $creCode = $LASTEXITCODE
        Write-TakeoverLog "  -> sc create ($svcStartArg) exit=$creCode $creOut"
        if ($creCode -ne 0) {
            throw "创建硬件服务失败 (sc create exit $creCode): $creOut"
        }
    }

    $actualOurStart = Get-ServiceStartModeDword $ServiceName
    if ($actualOurStart -ne $svcTargetDword) {
        throw "核验 $ServiceName 启动类型失败 (期望=$svcTargetDword, 实际=$actualOurStart)"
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

    if ($SimulateServiceStartFailure -ne 0) {
        throw "已按验收失败注入参数 (-SimulateServiceStartFailure) 模拟 MechrevoConsoleService 启动失败"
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
                    $script:DisabledScheduledTasks.Add([pscustomobject]@{ TaskPath = $tPath; TaskName = $tName })
                    Write-TakeoverLog "  -> 已禁用计划任务: $tPath$tName" 'Green'
                }
            }
        } catch {
            Write-TakeoverLog "  -> WARN: 计划任务处理跳过: $($_.Exception.Message)" 'Yellow'
        }
    }

    Save-Snapshot $snapshot | Out-Null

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
    $errMsg = $_.Exception.Message
    Write-TakeoverLog "ERROR: $errMsg" 'Red'
    $rbOk = $false
    try {
        $rbOk = [bool](Invoke-TakeoverRollback -FailureReason $errMsg)
    } catch {
        Write-TakeoverLog "ROLLBACK FAILED: 回滚过程发生未预期异常: $($_.Exception.Message)" 'Red'
        $rbOk = $false
    }
    $receiptText = if ($rbOk) { 'ROLLBACK_VERIFIED' } else { 'ROLLBACK_UNVERIFIED' }
    try {
        [System.IO.File]::WriteAllText($RollbackReceiptFile, $receiptText, (New-Object System.Text.UTF8Encoding($false)))
    } catch { }
    if ($rbOk) { exit $script:ExitCodeRollbackVerified } else { exit $script:ExitCodeRollbackUnverified }
}
