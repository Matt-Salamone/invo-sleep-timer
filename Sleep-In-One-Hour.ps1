<#
.SYNOPSIS
    Monitors off immediately (keyboard-only wake); PC stays awake for DelayMinutes (default 60),
    then sleeps with strict wake rules (approved keyboard or wired NIC WoL; other wakes rejected).
.DESCRIPTION
    Refactored transactional sleep & display guard with Raw Input observation, PowerCreateRequest
    ownership, durable recovery journal, and a detached transient elevated watchdog.
#>
[CmdletBinding()]
param(
    [ValidateRange(0, 525600)]
    [int]$DelayMinutes = 60,

    [ValidateRange(0, 31536000)]
    [int]$DelaySeconds = 3600,

    [ValidateRange(1, 120)]
    [int]$WakeObservationSeconds = 5,

    [ValidateRange(1, 20)]
    [int]$MaxSleepRetries = 5,

    [ValidateRange(1, 50)]
    [int]$MaxRejectedWakes = 5,

    [ValidateRange(10, 3600)]
    [int]$RejectedWakeWindowSeconds = 300,

    [ValidateRange(100, 30000)]
    [int]$DisplayFallbackIntervalMs = 2000,

    [ValidateRange(0, 5000)]
    [int]$LaunchKeySettleMs = 350,

    [ValidateRange(3, 100)]
    [int]$DisplayOscillationLimit = 12,

    [ValidateRange(5, 120)]
    [int]$DisplayOscillationWindowSeconds = 15,

    [bool]$StayAwakeAfterResume = $true,

    [switch]$DebugMode,
    [switch]$DryRun,
    [switch]$MonitorOnly,
    [switch]$RestoreOnly,
    [switch]$Cancel,

    # Internal watchdog parameters (do not invoke manually)
    [switch]$InternalWatchdog,
    [string]$WatchdogSessionId,
    [int]$WatchdogParentPid,
    [string]$WatchdogParentStartUtcTicks,
    [string]$WatchdogReadyEventName,
    [string]$WatchdogStopEventName
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $PSCommandPath }
$CoreScriptPath = Join-Path $ScriptDir 'Sleep-In-One-Hour.Core.ps1'
$GuardCsPath = Join-Path $ScriptDir 'Sleep-In-One-Hour.Guard.cs'

if (-not (Test-Path -LiteralPath $CoreScriptPath)) {
    throw "Required companion file missing: $CoreScriptPath"
}
if (-not (Test-Path -LiteralPath $GuardCsPath)) {
    throw "Required companion file missing: $GuardCsPath"
}

. $CoreScriptPath
$Paths = Get-TrustedSystemPaths

# Validate mutually exclusive modes
$modeCount = @($DryRun.IsPresent, $MonitorOnly.IsPresent, $RestoreOnly.IsPresent, $Cancel.IsPresent, $InternalWatchdog.IsPresent | Where-Object { $_ }).Count
if ($modeCount -gt 1) {
    throw "Specify at most one of -DryRun, -MonitorOnly, -RestoreOnly, -Cancel, or -InternalWatchdog."
}

if ($PSBoundParameters.ContainsKey('DelayMinutes') -and $PSBoundParameters.ContainsKey('DelaySeconds')) {
    throw "Specify either -DelayMinutes or -DelaySeconds, not both."
}

$promptForMinutes = (-not $PSBoundParameters.ContainsKey('DelayMinutes')) -and
                    (-not $PSBoundParameters.ContainsKey('DelaySeconds')) -and
                    (-not $DryRun) -and
                    (-not $MonitorOnly) -and
                    (-not $RestoreOnly) -and
                    (-not $Cancel) -and
                    (-not $InternalWatchdog)

if ($promptForMinutes) {
    if ([System.Threading.Thread]::CurrentThread.ApartmentState -ne [System.Threading.ApartmentState]::STA) {
        throw "Sleep-In-One-Hour requires a Single-Threaded Apartment (STA) PowerShell host."
    }
    $chosenMinutes = Show-DelayMinutesDialog -DefaultMinutes $DelayMinutes -MaxMinutes 525600
    if ($null -eq $chosenMinutes) {
        Write-Host "Cancelled by user."
        exit 0
    }
    $DelayMinutes = $chosenMinutes
    $PSBoundParameters['DelayMinutes'] = $chosenMinutes
}

$EffectiveDelaySeconds = if ($PSBoundParameters.ContainsKey('DelaySeconds')) {
    $DelaySeconds
}
else {
    $DelayMinutes * 60
}
$EffectiveDelayMinutes = [Math]::Round($EffectiveDelaySeconds / 60.0, 2)

$ActiveMutexName = 'Local\SleepInOneHour_ActiveSession_v1'
$CancelEventName = 'Local\SleepInOneHour_Cancel_v1'

# ---------------------------------------------------------------------------
# Mode: -Cancel (no elevation required; signals named cancel event)
# ---------------------------------------------------------------------------
if ($Cancel) {
    $probeMutex = $null
    $hasActive = $false
    try {
        if ([System.Threading.Mutex]::TryOpenExisting($ActiveMutexName, [ref]$probeMutex)) {
            $hasActive = $true
            $probeMutex.Dispose()
        }
    }
    catch {
        $hasActive = $true
    }

    if (-not $hasActive) {
        Write-Host "No active Sleep-In-One-Hour session was found."
        exit 0
    }

    try {
        $cancelEvt = [System.Threading.EventWaitHandle]::OpenExisting($CancelEventName)
        try {
            $null = $cancelEvt.Set()
            Write-Host "Cancellation signal sent to active Sleep-In-One-Hour session."
            exit 0
        }
        finally {
            $cancelEvt.Dispose()
        }
    }
    catch {
        Write-Warning "Active session detected, but cancel event could not be opened: $($_.Exception.Message)"
        exit 1
    }
}

# ---------------------------------------------------------------------------
# Mode: -DryRun (read-only preflight, no elevation, no mutations)
# ---------------------------------------------------------------------------
if ($DryRun) {
    Write-Host "=== Sleep-In-One-Hour DryRun (Read-Only Preflight) ==="
    Write-Host "Script: $PSCommandPath"
    Write-Host "Elevated: $(Test-IsAdministrator)"
    Write-Host "ApartmentState: $([System.Threading.Thread]::CurrentThread.ApartmentState)"
    Write-Host "Parameters: DelayMinutes=$EffectiveDelayMinutes (${EffectiveDelaySeconds}s), WakeObservationSeconds=$WakeObservationSeconds, MaxSleepRetries=$MaxSleepRetries, MaxRejectedWakes=$MaxRejectedWakes/${RejectedWakeWindowSeconds}s, StayAwakeAfterResume=$StayAwakeAfterResume"

    $sleepStates = Invoke-PowerCfg -Arguments @('/a') -PowerCfgExe $Paths.PowerCfgExe
    Write-Host "`n--- Supported Sleep States (powercfg /a) ---"
    Write-Host $sleepStates.Output

    try {
        $planSnap = Get-DisplayPlanSnapshot -PowerCfgExe $Paths.PowerCfgExe
        Write-Host "`n--- Active Power Plan ---"
        Write-Host "GUID: $($planSnap.SchemeGuid) ($($planSnap.SchemeName))"
        Write-Host "Current VIDEOIDLE: AC=$($planSnap.OriginalAcVideoIdle)s, DC=$($planSnap.OriginalDcVideoIdle)s"
    }
    catch {
        Write-Warning "Power plan query failed: $($_.Exception.Message)"
    }

    try {
        $wakePlan = Get-WakeDevicePlan -PowerCfgExe $Paths.PowerCfgExe
        Write-Host "`n--- Wake Device Plan ---"
        Write-Host "Original armed: $(if ($wakePlan.OriginalArmed.Count) { $wakePlan.OriginalArmed -join ', ' } else { 'NONE' })"
        Write-Host "Programmable: $(if ($wakePlan.Programmable.Count) { $wakePlan.Programmable -join ', ' } else { 'NONE' })"
        Write-Host "Desired armed: $(if ($wakePlan.DesiredArmed.Count) { $wakePlan.DesiredArmed -join ', ' } else { 'NONE' })"
        Write-Host "Planned disable: $(if ($wakePlan.ToDisable.Count) { $wakePlan.ToDisable -join ', ' } else { 'NONE' })"
        Write-Host "Planned enable: $(if ($wakePlan.ToEnable.Count) { $wakePlan.ToEnable -join ', ' } else { 'NONE' })"
        foreach ($w in $wakePlan.Warnings) { Write-Warning $w }
    }
    catch {
        Write-Warning "Wake device query failed: $($_.Exception.Message)"
    }

    $journal = Read-RecoveryJournal -JournalPath $Paths.JournalPath
    if ($journal) {
        Write-Warning "Existing recovery journal found (state=$($journal.state), sessionId=$($journal.sessionId)) at $($Paths.JournalPath)."
    }
    foreach ($leg in (Get-LegacyStateDiagnostics -LegacyWakePath $Paths.LegacyWake -LegacyDisplayPath $Paths.LegacyDisplay)) {
        Write-Warning $leg
    }

    Write-Host "`nDryRun complete. No system settings were modified."
    exit 0
}

# ---------------------------------------------------------------------------
# Mode: -InternalWatchdog (already elevated via detached launcher)
# ---------------------------------------------------------------------------
if ($InternalWatchdog) {
    if (-not $WatchdogSessionId -or $WatchdogParentPid -le 0 -or -not $WatchdogParentStartUtcTicks -or -not $WatchdogReadyEventName -or -not $WatchdogStopEventName) {
        throw "Invalid internal watchdog arguments."
    }

    Add-Type -Path $GuardCsPath -ReferencedAssemblies System.Windows.Forms, System.Drawing

    $logPath = Join-Path $Paths.LogsDir ("Sleep-In-One-Hour_watchdog_" + $WatchdogSessionId + ".log")
    $logger = New-Object SleepInOneHour.SessionLogger($logPath, $DebugMode.IsPresent)
    $readyEvt = $null
    $stopEvt = $null
    $parentProc = $null

    try {
        $logger.Info("Watchdog started for session=$WatchdogSessionId, parentPid=$WatchdogParentPid")
        $readyEvt = [System.Threading.EventWaitHandle]::OpenExisting($WatchdogReadyEventName)
        $stopEvt = [System.Threading.EventWaitHandle]::OpenExisting($WatchdogStopEventName)

        try {
            $parentProc = [System.Diagnostics.Process]::GetProcessById($WatchdogParentPid)
            if ($parentProc.StartTime.ToUniversalTime().Ticks.ToString() -ne $WatchdogParentStartUtcTicks) {
                $logger.Warn("Parent PID start time mismatch; parent already exited and PID was reused.")
                $parentProc = $null
            }
        }
        catch {
            $logger.Warn("Parent process $WatchdogParentPid not found at watchdog startup.")
            $parentProc = $null
        }

        $null = $readyEvt.Set()
        $logger.Info("Watchdog signaled readiness.")
        $logger.Flush()

        $normalStop = $false
        if ($null -ne $parentProc) {
            while ($true) {
                if ($stopEvt.WaitOne(500)) {
                    $normalStop = $true
                    break
                }
                if ($parentProc.HasExited) {
                    break
                }
            }
        }

        if ($normalStop) {
            $logger.Info("Watchdog received normal stop signal; exiting.")
            exit 0
        }

        $logger.Warn("Parent process exited unexpectedly; initiating journal recovery.")
        $logger.Flush()
        Start-Sleep -Milliseconds 400

        $restoreMutexName = "Local\SleepInOneHour_Restore_$WatchdogSessionId"
        $createdNew = $false
        $restoreMutex = New-Object System.Threading.Mutex($false, $restoreMutexName, [ref]$createdNew)
        $acquired = $false
        try {
            $acquired = $restoreMutex.WaitOne(15000)
            if ($acquired) {
                $res = Invoke-JournalRecovery -JournalPath $Paths.JournalPath -PowerCfgExe $Paths.PowerCfgExe -LogCallback {
                    param($m) $logger.Info($m)
                }
                if ($res.Found) {
                    $logger.Info("Watchdog recovery result: Verified=$($res.Verified)")
                    foreach ($d in $res.Discrepancies) { $logger.Warn("Recovery discrepancy: $d") }
                }
                [SleepInOneHour.DisplayCommandDispatcher]::BestEffortDisplaysOn()
                $logger.Info("Watchdog issued best-effort displays-on.")
            }
            else {
                $logger.Warn("Watchdog timed out waiting for restore mutex.")
            }
        }
        finally {
            if ($acquired) { $restoreMutex.ReleaseMutex() }
            $restoreMutex.Dispose()
        }
    }
    catch {
        $logger.Error("Watchdog error: $($_.Exception.ToString())")
        exit 1
    }
    finally {
        if ($parentProc) { $parentProc.Dispose() }
        if ($readyEvt) { $readyEvt.Dispose() }
        if ($stopEvt) { $stopEvt.Dispose() }
        $logger.Dispose()
    }
    exit 0
}

# ---------------------------------------------------------------------------
# Elevation check for modes that require Administrator (-RestoreOnly, Normal)
# ---------------------------------------------------------------------------
$needsElevation = (-not $MonitorOnly)
if ($needsElevation -and -not (Test-IsAdministrator)) {
    $argList = Build-ElevationArgumentList -ScriptPath $PSCommandPath -BoundParameters $PSBoundParameters
    Start-Process -FilePath $Paths.PowerShellExe -Verb RunAs -ArgumentList $argList | Out-Null
    exit 0
}

# Ensure STA for WinForms message loop when running guard
if (-not $RestoreOnly -and [System.Threading.Thread]::CurrentThread.ApartmentState -ne [System.Threading.ApartmentState]::STA) {
    throw "Sleep-In-One-Hour requires a Single-Threaded Apartment (STA) PowerShell host."
}

# ---------------------------------------------------------------------------
# Acquire single-instance mutex atomically
# ---------------------------------------------------------------------------
$mutexCreated = $false
$activeMutex = New-Object System.Threading.Mutex($false, $ActiveMutexName, [ref]$mutexCreated)
$hasActiveMutex = $false
try {
    try {
        $hasActiveMutex = $activeMutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $hasActiveMutex = $true
    }

    if (-not $hasActiveMutex) {
        if ($RestoreOnly) {
            Write-Warning "Cannot run -RestoreOnly while an active Sleep-In-One-Hour session is running."
            exit 1
        }
        Write-Host "Another Sleep-In-One-Hour session is already active. Exiting without modifying state."
        exit 0
    }

    # -----------------------------------------------------------------------
    # Mode: -RestoreOnly
    # -----------------------------------------------------------------------
    if ($RestoreOnly) {
        foreach ($leg in (Get-LegacyStateDiagnostics -LegacyWakePath $Paths.LegacyWake -LegacyDisplayPath $Paths.LegacyDisplay)) {
            Write-Warning $leg
        }

        $journal = Read-RecoveryJournal -JournalPath $Paths.JournalPath
        if (-not $journal) {
            Write-Host "No recovery journal found at $($Paths.JournalPath). Nothing to restore."
            exit 0
        }

        $res = Invoke-JournalRecovery -JournalPath $Paths.JournalPath -PowerCfgExe $Paths.PowerCfgExe -LogCallback {
            param($m) Write-Host $m
        }
        if ($res.Verified) {
            Write-Host "Recovery completed and verified successfully."
            exit 0
        }
        else {
            foreach ($d in $res.Discrepancies) { Write-Warning $d }
            Write-Error "Recovery completed with discrepancies. Journal preserved at $($Paths.JournalPath)."
            exit 1
        }
    }

    # -----------------------------------------------------------------------
    # Prepare logging & compile C# before any persistent mutations
    # -----------------------------------------------------------------------
    $sessionId = [Guid]::NewGuid().ToString('N').Substring(0, 12)
    $stamp = (Get-Date).ToString('yyyyMMdd_HHmmss')
    $logPath = Join-Path $Paths.LogsDir ("Sleep-In-One-Hour_${stamp}_${sessionId}.log")
    if (-not (Test-Path -LiteralPath $Paths.LogsDir)) {
        New-Item -ItemType Directory -Path $Paths.LogsDir -Force | Out-Null
    }
    Invoke-LogRetention -LogsDir $Paths.LogsDir -KeepCount 20

    Add-Type -Path $GuardCsPath -ReferencedAssemblies System.Windows.Forms, System.Drawing
    $logger = New-Object SleepInOneHour.SessionLogger($logPath, $DebugMode.IsPresent)

    try {
        $logger.Info("Session started: id=$sessionId, pid=$PID, elevated=$(Test-IsAdministrator), monitorOnly=$($MonitorOnly.IsPresent)")
        $logger.Info("Params: delay=${EffectiveDelaySeconds}s (${EffectiveDelayMinutes}m), wakeObs=${WakeObservationSeconds}s, maxRetries=$MaxSleepRetries, maxRejected=$MaxRejectedWakes/${RejectedWakeWindowSeconds}s, fallbackMs=$DisplayFallbackIntervalMs, launchSettleMs=$LaunchKeySettleMs, oscLimit=$DisplayOscillationLimit/${DisplayOscillationWindowSeconds}s, stayAwake=$StayAwakeAfterResume")

        $options = New-Object SleepInOneHour.GuardOptions
        $options.DelaySeconds = $EffectiveDelaySeconds
        $options.WakeObservationSeconds = $WakeObservationSeconds
        $options.MaxSleepRetries = $MaxSleepRetries
        $options.MaxRejectedWakes = $MaxRejectedWakes
        $options.RejectedWakeWindowSeconds = $RejectedWakeWindowSeconds
        $options.DisplayFallbackIntervalMs = $DisplayFallbackIntervalMs
        $options.LaunchKeySettleMs = $LaunchKeySettleMs
        $options.DisplayOscillationLimit = $DisplayOscillationLimit
        $options.DisplayOscillationWindowSeconds = $DisplayOscillationWindowSeconds
        $options.StayAwakeAfterResume = $StayAwakeAfterResume
        $options.MonitorOnly = $MonitorOnly.IsPresent
        $options.DebugMode = $DebugMode.IsPresent
        $options.SessionId = $sessionId
        $options.LogFilePath = $logPath
        $options.CancelEventName = $CancelEventName

        if ($MonitorOnly) {
            Write-Host "MonitorOnly guard active. Monitors off now (press any physical keyboard key, Ctrl+Alt+F12, or -Cancel to exit)."
            [SleepInOneHour.GuardRunner]::Run($options, $logger)
            exit 0
        }

        # -------------------------------------------------------------------
        # Normal Mode Preflight: Check prior interrupted journal & legacy files
        # -------------------------------------------------------------------
        foreach ($leg in (Get-LegacyStateDiagnostics -LegacyWakePath $Paths.LegacyWake -LegacyDisplayPath $Paths.LegacyDisplay)) {
            $logger.Warn($leg)
            Write-Warning $leg
        }

        $existingJournal = Read-RecoveryJournal -JournalPath $Paths.JournalPath
        if ($existingJournal) {
            $logger.Warn("Found interrupted recovery journal (session=$($existingJournal.sessionId), state=$($existingJournal.state)). Recovering before starting new session.")
            $prevRecovery = Invoke-JournalRecovery -JournalPath $Paths.JournalPath -PowerCfgExe $Paths.PowerCfgExe -LogCallback {
                param($m) $logger.Info($m)
            }
            if (-not $prevRecovery.Verified) {
                foreach ($d in $prevRecovery.Discrepancies) { $logger.Warn("Prior recovery discrepancy: $d") }
                $onlyHotplugMissing = $prevRecovery.PlanRestored -and (
                    @($prevRecovery.Discrepancies | Where-Object {
                        $_ -notmatch 'no longer in wake_programmable|is not armed after restore'
                    }).Count -eq 0
                )
                if ($onlyHotplugMissing) {
                    $archivePath = Join-Path $Paths.AppDataDir ("recovery-journal." + $existingJournal.sessionId + ".discrepancies.json")
                    Move-Item -LiteralPath $Paths.JournalPath -Destination $archivePath -Force
                    $logger.Warn("Power plan was restored; archived prior journal with USB/hotplug wake-name discrepancies to $archivePath and continuing.")
                }
                else {
                    throw "Previous session recovery was incomplete; aborting new session to avoid overwriting diagnostics. Run -RestoreOnly after inspecting $($Paths.JournalPath)."
                }
            }
            else {
                $logger.Info("Prior interrupted session recovered and verified.")
            }
        }

        $sleepStates = Invoke-PowerCfg -Arguments @('/a') -PowerCfgExe $Paths.PowerCfgExe
        $logger.Info("powercfg /a:`n$($sleepStates.Output)")
        if ($sleepStates.Output -notmatch 'Standby \(S3\)') {
            $logger.Warn("Standby (S3) was not reported as available by powercfg /a; SetSuspendState will request OS default sleep.")
        }

        $wakePlan = Get-WakeDevicePlan -PowerCfgExe $Paths.PowerCfgExe
        $planSnap = Get-DisplayPlanSnapshot -PowerCfgExe $Paths.PowerCfgExe

        $logger.Info("Original armed wake devices: $(if ($wakePlan.OriginalArmed.Count) { $wakePlan.OriginalArmed -join ', ' } else { 'NONE' })")
        $logger.Info("Desired armed wake devices: $(if ($wakePlan.DesiredArmed.Count) { $wakePlan.DesiredArmed -join ', ' } else { 'NONE' })")
        $logger.Info("Original power plan: $($planSnap.SchemeGuid) ($($planSnap.SchemeName)) AC=$($planSnap.OriginalAcVideoIdle)s DC=$($planSnap.OriginalDcVideoIdle)s")
        foreach ($w in $wakePlan.Warnings) { $logger.Warn($w) }

        $currentProc = [System.Diagnostics.Process]::GetCurrentProcess()
        $parentStartTicks = $currentProc.StartTime.ToUniversalTime().Ticks.ToString()

        $journal = [ordered]@{
            schemaVersion      = 1
            sessionId          = $sessionId
            createdUtc         = [DateTime]::UtcNow.ToString('o')
            state              = 'Initialized'
            ownerPid           = $PID
            ownerStartUtcTicks = $parentStartTicks
            watchdogPid        = $null
            wakeBaseline       = [ordered]@{
                originalArmed     = $wakePlan.OriginalArmed
                programmable      = $wakePlan.Programmable
                desiredArmed      = $wakePlan.DesiredArmed
                toDisable         = $wakePlan.ToDisable
                toEnable          = $wakePlan.ToEnable
                disabledBySession = @()
                enabledBySession  = @()
                warnings          = $wakePlan.Warnings
            }
            powerPlanBaseline  = [ordered]@{
                schemeGuid          = $planSnap.SchemeGuid
                schemeName          = $planSnap.SchemeName
                originalAcVideoIdle = $planSnap.OriginalAcVideoIdle
                originalDcVideoIdle = $planSnap.OriginalDcVideoIdle
                modifiedBySession   = $false
            }
            restoration        = [ordered]@{
                attempted     = $false
                wakeRestored  = $false
                planRestored  = $false
                verified      = $false
                discrepancies = @()
            }
        }
        Write-RecoveryJournal -JournalPath $Paths.JournalPath -Journal $journal

        # -------------------------------------------------------------------
        # Launch detached transient elevated watchdog BEFORE mutations
        # -------------------------------------------------------------------
        $readyName = "Local\SleepInOneHour_WdReady_$sessionId"
        $stopName = "Local\SleepInOneHour_WdStop_$sessionId"
        $readyEvt = New-Object System.Threading.EventWaitHandle($false, [System.Threading.EventResetMode]::ManualReset, $readyName)
        $stopEvt = New-Object System.Threading.EventWaitHandle($false, [System.Threading.EventResetMode]::ManualReset, $stopName)

        $wdCmdLine = "`"$($Paths.PowerShellExe)`" -NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -InternalWatchdog -WatchdogSessionId $sessionId -WatchdogParentPid $PID -WatchdogParentStartUtcTicks $parentStartTicks -WatchdogReadyEventName `"$readyName`" -WatchdogStopEventName `"$stopName`""
        if ($DebugMode) { $wdCmdLine += " -DebugMode" }

        $wdPid = [SleepInOneHour.DetachedLauncher]::StartDetachedHidden($Paths.PowerShellExe, $wdCmdLine)
        $logger.Info("Launched detached watchdog pid=$wdPid; waiting for readiness...")
        if (-not $readyEvt.WaitOne(10000)) {
            throw "Watchdog did not signal readiness within 10 seconds; aborting before system mutations."
        }
        $journal.watchdogPid = $wdPid
        $journal.state = 'Mutating'
        Write-RecoveryJournal -JournalPath $Paths.JournalPath -Journal $journal
        $logger.Info("Watchdog confirmed ready.")

        # -------------------------------------------------------------------
        # Protected transactional mutation + guard execution
        # -------------------------------------------------------------------
        $restoreMutexName = "Local\SleepInOneHour_Restore_$sessionId"
        try {
            Apply-WakeDevicePlan -Plan $wakePlan -Journal $journal -JournalPath $Paths.JournalPath -PowerCfgExe $Paths.PowerCfgExe
            Apply-DisplayPlanSuppression -PlanSnapshot $planSnap -Journal $journal -JournalPath $Paths.JournalPath -PowerCfgExe $Paths.PowerCfgExe

            $journal.state = 'Active'
            Write-RecoveryJournal -JournalPath $Paths.JournalPath -Journal $journal
            $logger.Info("All wake and display-plan settings applied and verified.")
            $logger.Flush()

            $wakeAt = (Get-Date).AddSeconds($EffectiveDelaySeconds).ToString('h:mm tt')
            Write-Host @"

Sleep guard active (Session $sessionId).
Monitors: off now. Mouse activity keeps them off.
Press any physical keyboard key (or Ctrl+Alt+F12 / Ctrl+C / close window / -Cancel) to exit and restore normal operation.
PC sleep at about $wakeAt (in $EffectiveDelayMinutes minutes / $EffectiveDelaySeconds seconds) if not cancelled.
Logs: $logPath

"@

            [SleepInOneHour.GuardRunner]::Run($options, $logger)
        }
        finally {
            $rmCreated = $false
            $restoreMutex = New-Object System.Threading.Mutex($false, $restoreMutexName, [ref]$rmCreated)
            $rmAcquired = $false
            try {
                $rmAcquired = $restoreMutex.WaitOne(15000)
                $res = Invoke-JournalRecovery -JournalPath $Paths.JournalPath -PowerCfgExe $Paths.PowerCfgExe -LogCallback {
                    param($m) $logger.Info($m)
                }
                if ($res.Found -and -not $res.Verified) {
                    foreach ($d in $res.Discrepancies) { $logger.Error("Restore discrepancy: $d") }
                }
                else {
                    $logger.Info("Configuration restored and verified.")
                }
            }
            finally {
                if ($rmAcquired) { $restoreMutex.ReleaseMutex() }
                $restoreMutex.Dispose()
            }

            $null = $stopEvt.Set()
            $readyEvt.Dispose()
            $stopEvt.Dispose()
            [SleepInOneHour.DisplayCommandDispatcher]::BestEffortDisplaysOn()
        }
    }
    catch {
        $logger.Error("Fatal error: $($_.Exception.ToString())")
        Write-Error $_
        exit 1
    }
    finally {
        $logger.Dispose()
    }
}
finally {
    if ($hasActiveMutex) {
        $activeMutex.ReleaseMutex()
    }
    $activeMutex.Dispose()
}
