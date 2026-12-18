Set-StrictMode -Version Latest

function Get-TrustedSystemPaths {
    $sys32 = Join-Path $env:SystemRoot 'System32'
    return [PSCustomObject]@{
        PowerShellExe = Join-Path $sys32 'WindowsPowerShell\v1.0\powershell.exe'
        PowerCfgExe   = Join-Path $sys32 'powercfg.exe'
        AppDataDir    = Join-Path $env:LOCALAPPDATA 'Sleep-In-One-Hour'
        LogsDir       = Join-Path $env:LOCALAPPDATA 'Sleep-In-One-Hour\logs'
        JournalPath   = Join-Path $env:LOCALAPPDATA 'Sleep-In-One-Hour\recovery-journal.json'
        LegacyWake    = Join-Path $env:LOCALAPPDATA 'Sleep-In-One-Hour-disabled-wake-devices.txt'
        LegacyDisplay = Join-Path $env:LOCALAPPDATA 'Sleep-In-One-Hour-display-timeout.txt'
    }
}

function Test-IsAdministrator {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Build-ElevationArgumentList {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $false)][hashtable]$BoundParameters = @{}
    )

    $argsList = New-Object System.Collections.Generic.List[string]
    [void]$argsList.Add('-NoProfile')
    [void]$argsList.Add('-ExecutionPolicy')
    [void]$argsList.Add('Bypass')
    [void]$argsList.Add('-File')
    [void]$argsList.Add('"' + ($ScriptPath -replace '"', '\"') + '"')

    foreach ($key in ($BoundParameters.Keys | Sort-Object)) {
        $val = $BoundParameters[$key]
        if ($val -is [System.Management.Automation.SwitchParameter]) {
            if ($val.IsPresent) {
                [void]$argsList.Add('-' + $key)
            }
            else {
                [void]$argsList.Add('-' + $key + ':$false')
            }
        }
        elseif ($val -is [bool]) {
            if ($val) {
                [void]$argsList.Add('-' + $key + ':$true')
            }
            else {
                [void]$argsList.Add('-' + $key + ':$false')
            }
        }
        elseif ($null -ne $val) {
            $strVal = "$val"
            if ($strVal -match '[\s"]') {
                [void]$argsList.Add('-' + $key)
                [void]$argsList.Add('"' + ($strVal -replace '"', '\"') + '"')
            }
            else {
                [void]$argsList.Add('-' + $key)
                [void]$argsList.Add($strVal)
            }
        }
    }

    return $argsList.ToArray()
}

function Invoke-PowerCfg {
    param(
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [string]$PowerCfgExe = (Join-Path $env:SystemRoot 'System32\powercfg.exe')
    )

    $output = & $PowerCfgExe @Arguments 2>&1
    $exitCode = $LASTEXITCODE
    $text = ($output | ForEach-Object { "$_" }) -join [Environment]::NewLine
    return [PSCustomObject]@{
        ExitCode = $exitCode
        Output   = $text
        Lines    = @($output | ForEach-Object { "$_".Trim() })
    }
}

function Parse-PowerCfgDeviceList {
    param([string[]]$Lines)

    $devices = New-Object System.Collections.Generic.List[string]
    foreach ($raw in @($Lines)) {
        if ($null -eq $raw) { continue }
        $t = $raw.Trim()
        if (-not $t) { continue }
        if ($t -eq 'NONE') { continue }
        if ($t -match '^(Invalid|try|/)') { continue }
        [void]$devices.Add($t)
    }
    return [string[]]$devices.ToArray()
}

function Test-AllowedWakeDeviceExact {
    param(
        [Parameter(Mandatory = $true)][string]$DeviceName,
        [string[]]$AllowedPatterns = @(
            '^HID Keyboard Device(?: \(\d+\))?$',
            '^Realtek Gaming 2\.5GbE Family Controller(?: \(\d+\))?$'
        )
    )

    foreach ($pat in $AllowedPatterns) {
        if ($DeviceName -match $pat) {
            return $true
        }
    }
    return $false
}

function Get-WakeDevicePlan {
    param(
        [string]$PowerCfgExe = (Join-Path $env:SystemRoot 'System32\powercfg.exe'),
        [string[]]$AllowedPatterns = @(
            '^HID Keyboard Device(?: \(\d+\))?$',
            '^Realtek Gaming 2\.5GbE Family Controller(?: \(\d+\))?$'
        )
    )

    $armedRes = Invoke-PowerCfg -Arguments @('/devicequery', 'wake_armed') -PowerCfgExe $PowerCfgExe
    if ($armedRes.ExitCode -ne 0) {
        throw "powercfg /devicequery wake_armed failed (exit $($armedRes.ExitCode)): $($armedRes.Output)"
    }

    $progRes = Invoke-PowerCfg -Arguments @('/devicequery', 'wake_programmable') -PowerCfgExe $PowerCfgExe
    if ($progRes.ExitCode -ne 0) {
        throw "powercfg /devicequery wake_programmable failed (exit $($progRes.ExitCode)): $($progRes.Output)"
    }

    $originalArmed = @(Parse-PowerCfgDeviceList -Lines $armedRes.Lines)
    $programmable = @(Parse-PowerCfgDeviceList -Lines $progRes.Lines)

    $desiredSet = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($d in $programmable) {
        if ($d -and (Test-AllowedWakeDeviceExact -DeviceName $d -AllowedPatterns $AllowedPatterns)) {
            [void]$desiredSet.Add($d)
        }
    }
    foreach ($d in $originalArmed) {
        if ($d -and (Test-AllowedWakeDeviceExact -DeviceName $d -AllowedPatterns $AllowedPatterns)) {
            [void]$desiredSet.Add($d)
        }
    }

    $originalSet = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($d in $originalArmed) { [void]$originalSet.Add($d) }

    $toDisable = New-Object System.Collections.Generic.List[string]
    foreach ($d in $originalArmed) {
        if (-not $desiredSet.Contains($d)) {
            [void]$toDisable.Add($d)
        }
    }

    $toEnable = New-Object System.Collections.Generic.List[string]
    foreach ($d in $desiredSet) {
        if (-not $originalSet.Contains($d)) {
            [void]$toEnable.Add($d)
        }
    }

    $warnings = New-Object System.Collections.Generic.List[string]
    $hasApprovedKeyboard = $false
    foreach ($d in $desiredSet) {
        if ($d -match '^HID Keyboard Device(?: \(\d+\))?$') {
            $hasApprovedKeyboard = $true
            break
        }
    }
    if (-not $hasApprovedKeyboard) {
        [void]$warnings.Add('No approved HID Keyboard Device found in wake_programmable or wake_armed.')
    }

    return [PSCustomObject]@{
        OriginalArmed       = $originalArmed
        Programmable        = $programmable
        DesiredArmed        = @($desiredSet)
        ToDisable           = $toDisable.ToArray()
        ToEnable            = $toEnable.ToArray()
        HasApprovedKeyboard = $hasApprovedKeyboard
        Warnings            = $warnings.ToArray()
    }
}

function Get-DisplayPlanSnapshot {
    param([string]$PowerCfgExe = (Join-Path $env:SystemRoot 'System32\powercfg.exe'))

    $schemeRes = Invoke-PowerCfg -Arguments @('/getactivescheme') -PowerCfgExe $PowerCfgExe
    if ($schemeRes.ExitCode -ne 0) {
        throw "powercfg /getactivescheme failed (exit $($schemeRes.ExitCode)): $($schemeRes.Output)"
    }

    if ($schemeRes.Output -notmatch '([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(?:\s+\(([^)]+)\))?') {
        throw "Could not parse active power scheme GUID from: $($schemeRes.Output)"
    }

    $guid = $Matches[1].ToLowerInvariant()
    $name = if ($Matches[2]) { $Matches[2].Trim() } else { '' }

    $queryRes = Invoke-PowerCfg -Arguments @('/query', $guid, 'SUB_VIDEO', 'VIDEOIDLE') -PowerCfgExe $PowerCfgExe
    if ($queryRes.ExitCode -ne 0) {
        throw "powercfg /query $guid SUB_VIDEO VIDEOIDLE failed (exit $($queryRes.ExitCode)): $($queryRes.Output)"
    }

    if ($queryRes.Output -notmatch 'Current AC Power Setting Index:\s+0x([0-9a-fA-F]+)') {
        throw "Could not parse AC VIDEOIDLE index for scheme $guid."
    }
    $acVal = [Convert]::ToInt32($Matches[1], 16)

    if ($queryRes.Output -notmatch 'Current DC Power Setting Index:\s+0x([0-9a-fA-F]+)') {
        throw "Could not parse DC VIDEOIDLE index for scheme $guid."
    }
    $dcVal = [Convert]::ToInt32($Matches[1], 16)

    return [PSCustomObject]@{
        SchemeGuid          = $guid
        SchemeName          = $name
        OriginalAcVideoIdle = $acVal
        OriginalDcVideoIdle = $dcVal
    }
}

function Write-RecoveryJournal {
    param(
        [Parameter(Mandatory = $true)][string]$JournalPath,
        [Parameter(Mandatory = $true)]$Journal
    )

    $dir = Split-Path -Parent $JournalPath
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }

    $json = $Journal | ConvertTo-Json -Depth 8
    $tmpPath = "$JournalPath.tmp.$PID.$([Guid]::NewGuid().ToString('N'))"
    [System.IO.File]::WriteAllText($tmpPath, $json, (New-Object System.Text.UTF8Encoding($false)))

    if (Test-Path -LiteralPath $JournalPath) {
        [System.IO.File]::Replace($tmpPath, $JournalPath, [NullString]::Value, $true)
    }
    else {
        [System.IO.File]::Move($tmpPath, $JournalPath)
    }
}

function Read-RecoveryJournal {
    param([Parameter(Mandatory = $true)][string]$JournalPath)

    if (-not (Test-Path -LiteralPath $JournalPath)) {
        return $null
    }
    $raw = [System.IO.File]::ReadAllText($JournalPath, (New-Object System.Text.UTF8Encoding($false)))
    if ([string]::IsNullOrWhiteSpace($raw)) {
        return $null
    }
    return ($raw | ConvertFrom-Json)
}

function Apply-WakeDevicePlan {
    param(
        [Parameter(Mandatory = $true)]$Plan,
        [Parameter(Mandatory = $true)]$Journal,
        [Parameter(Mandatory = $true)][string]$JournalPath,
        [string]$PowerCfgExe = (Join-Path $env:SystemRoot 'System32\powercfg.exe')
    )

    if (($Plan.DesiredArmed.Count -eq 0) -and ($Plan.OriginalArmed.Count -gt 0)) {
        throw "Refusing to disable all wake devices when no approved wake device could be identified or armed."
    }

    $disabled = New-Object System.Collections.Generic.List[string]
    $enabled = New-Object System.Collections.Generic.List[string]

    foreach ($d in @($Plan.ToDisable)) {
        $res = Invoke-PowerCfg -Arguments @('/devicedisablewake', $d) -PowerCfgExe $PowerCfgExe
        if ($res.ExitCode -ne 0) {
            throw "Failed to disable wake for '$d' (exit $($res.ExitCode)): $($res.Output)"
        }
        [void]$disabled.Add($d)
        $Journal.wakeBaseline.disabledBySession = $disabled.ToArray()
        Write-RecoveryJournal -JournalPath $JournalPath -Journal $Journal
    }

    foreach ($d in @($Plan.ToEnable)) {
        $res = Invoke-PowerCfg -Arguments @('/deviceenablewake', $d) -PowerCfgExe $PowerCfgExe
        if ($res.ExitCode -ne 0) {
            throw "Failed to enable wake for '$d' (exit $($res.ExitCode)): $($res.Output)"
        }
        [void]$enabled.Add($d)
        $Journal.wakeBaseline.enabledBySession = $enabled.ToArray()
        Write-RecoveryJournal -JournalPath $JournalPath -Journal $Journal
    }

    $verifyRes = Invoke-PowerCfg -Arguments @('/devicequery', 'wake_armed') -PowerCfgExe $PowerCfgExe
    if ($verifyRes.ExitCode -ne 0) {
        throw "Wake verification query failed (exit $($verifyRes.ExitCode))."
    }
    $actualArmed = @(Parse-PowerCfgDeviceList -Lines $verifyRes.Lines)
    $actualSet = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($d in $actualArmed) { [void]$actualSet.Add($d) }

    foreach ($d in @($Plan.DesiredArmed)) {
        if (-not $actualSet.Contains($d)) {
            throw "Wake verification failed: expected '$d' to be armed, but it is not."
        }
    }
    foreach ($d in @($Plan.ToDisable)) {
        if ($actualSet.Contains($d)) {
            throw "Wake verification failed: expected '$d' to be disarmed, but it is still armed."
        }
    }
}

function Apply-DisplayPlanSuppression {
    param(
        [Parameter(Mandatory = $true)]$PlanSnapshot,
        [Parameter(Mandatory = $true)]$Journal,
        [Parameter(Mandatory = $true)][string]$JournalPath,
        [string]$PowerCfgExe = (Join-Path $env:SystemRoot 'System32\powercfg.exe')
    )

    $guid = $PlanSnapshot.SchemeGuid
    $Journal.powerPlanBaseline.modifiedBySession = $true
    Write-RecoveryJournal -JournalPath $JournalPath -Journal $Journal

    $r1 = Invoke-PowerCfg -Arguments @('/setacvalueindex', $guid, 'SUB_VIDEO', 'VIDEOIDLE', '0') -PowerCfgExe $PowerCfgExe
    if ($r1.ExitCode -ne 0) { throw "Failed to set AC VIDEOIDLE=0 on $guid (exit $($r1.ExitCode)): $($r1.Output)" }

    $r2 = Invoke-PowerCfg -Arguments @('/setdcvalueindex', $guid, 'SUB_VIDEO', 'VIDEOIDLE', '0') -PowerCfgExe $PowerCfgExe
    if ($r2.ExitCode -ne 0) { throw "Failed to set DC VIDEOIDLE=0 on $guid (exit $($r2.ExitCode)): $($r2.Output)" }

    $active = Get-DisplayPlanSnapshot -PowerCfgExe $PowerCfgExe
    if ($active.SchemeGuid -eq $guid) {
        $r3 = Invoke-PowerCfg -Arguments @('/setactive', $guid) -PowerCfgExe $PowerCfgExe
        if ($r3.ExitCode -ne 0) { throw "Failed to refresh active scheme $guid (exit $($r3.ExitCode))." }
    }

    $verify = Invoke-PowerCfg -Arguments @('/query', $guid, 'SUB_VIDEO', 'VIDEOIDLE') -PowerCfgExe $PowerCfgExe
    if ($verify.ExitCode -ne 0) { throw "Failed to verify VIDEOIDLE on $guid." }
    if ($verify.Output -notmatch 'Current AC Power Setting Index:\s+0x00000000' -or
        $verify.Output -notmatch 'Current DC Power Setting Index:\s+0x00000000') {
        throw "VIDEOIDLE verification failed on $guid after setting 0."
    }
}

function Invoke-JournalRecovery {
    param(
        [Parameter(Mandatory = $true)][string]$JournalPath,
        [string]$PowerCfgExe = (Join-Path $env:SystemRoot 'System32\powercfg.exe'),
        [scriptblock]$LogCallback = $null
    )

    $log = {
        param([string]$msg)
        if ($LogCallback) { & $LogCallback $msg }
    }

    $journal = Read-RecoveryJournal -JournalPath $JournalPath
    if ($null -eq $journal) {
        return [PSCustomObject]@{ Found = $false; Verified = $true; PlanRestored = $true; WakeRestored = $true; Discrepancies = @() }
    }

    if ($journal.state -eq 'Restored' -and $journal.restoration.verified) {
        return [PSCustomObject]@{ Found = $true; Verified = $true; PlanRestored = $true; WakeRestored = $true; Discrepancies = @() }
    }

    $discrepancies = New-Object System.Collections.Generic.List[string]
    $journal.state = 'Restoring'
    $journal.restoration.attempted = $true
    Write-RecoveryJournal -JournalPath $JournalPath -Journal $journal

    # 1. Restore wake devices
    $wakeOk = $true
    try {
        $progRes = Invoke-PowerCfg -Arguments @('/devicequery', 'wake_programmable') -PowerCfgExe $PowerCfgExe
        $progSet = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
        if ($progRes.ExitCode -eq 0) {
            foreach ($d in @(Parse-PowerCfgDeviceList -Lines $progRes.Lines)) { [void]$progSet.Add($d) }
        }

        foreach ($d in @($journal.wakeBaseline.disabledBySession)) {
            if (-not $d) { continue }
            if ($progSet.Count -gt 0 -and -not $progSet.Contains($d)) {
                [void]$discrepancies.Add("Device '$d' no longer in wake_programmable; skipped enable.")
                $wakeOk = $false
                continue
            }
            $r = Invoke-PowerCfg -Arguments @('/deviceenablewake', $d) -PowerCfgExe $PowerCfgExe
            if ($r.ExitCode -ne 0) {
                [void]$discrepancies.Add("Failed to re-enable wake on '$d' (exit $($r.ExitCode)).")
                $wakeOk = $false
            }
        }

        foreach ($d in @($journal.wakeBaseline.enabledBySession)) {
            if (-not $d) { continue }
            if ($progSet.Count -gt 0 -and -not $progSet.Contains($d)) {
                [void]$discrepancies.Add("Device '$d' no longer in wake_programmable; skipped disable.")
                $wakeOk = $false
                continue
            }
            $r = Invoke-PowerCfg -Arguments @('/devicedisablewake', $d) -PowerCfgExe $PowerCfgExe
            if ($r.ExitCode -ne 0) {
                [void]$discrepancies.Add("Failed to re-disable wake on '$d' (exit $($r.ExitCode)).")
                $wakeOk = $false
            }
        }

        $armedRes = Invoke-PowerCfg -Arguments @('/devicequery', 'wake_armed') -PowerCfgExe $PowerCfgExe
        if ($armedRes.ExitCode -ne 0) {
            [void]$discrepancies.Add("Could not query wake_armed to verify wake restoration.")
            $wakeOk = $false
        }
        else {
            $actualSet = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($d in @(Parse-PowerCfgDeviceList -Lines $armedRes.Lines)) { [void]$actualSet.Add($d) }
            foreach ($d in @($journal.wakeBaseline.originalArmed)) {
                if (-not $actualSet.Contains($d)) {
                    [void]$discrepancies.Add("Expected original armed device '$d' is not armed after restore.")
                    $wakeOk = $false
                }
            }
        }
    }
    catch {
        [void]$discrepancies.Add("Wake restoration exception: $($_.Exception.Message)")
        $wakeOk = $false
    }

    # 2. Restore power plan VIDEOIDLE on exact saved GUID
    $planOk = $true
    if ($journal.powerPlanBaseline -and $journal.powerPlanBaseline.modifiedBySession -and $journal.powerPlanBaseline.schemeGuid) {
        $guid = $journal.powerPlanBaseline.schemeGuid
        try {
            $ac = $journal.powerPlanBaseline.originalAcVideoIdle
            $dc = $journal.powerPlanBaseline.originalDcVideoIdle

            if ($null -ne $ac) {
                $rAc = Invoke-PowerCfg -Arguments @('/setacvalueindex', $guid, 'SUB_VIDEO', 'VIDEOIDLE', "$ac") -PowerCfgExe $PowerCfgExe
                if ($rAc.ExitCode -ne 0) {
                    [void]$discrepancies.Add("Failed to restore AC VIDEOIDLE=$ac on $guid (exit $($rAc.ExitCode)).")
                    $planOk = $false
                }
            }
            if ($null -ne $dc) {
                $rDc = Invoke-PowerCfg -Arguments @('/setdcvalueindex', $guid, 'SUB_VIDEO', 'VIDEOIDLE', "$dc") -PowerCfgExe $PowerCfgExe
                if ($rDc.ExitCode -ne 0) {
                    [void]$discrepancies.Add("Failed to restore DC VIDEOIDLE=$dc on $guid (exit $($rDc.ExitCode)).")
                    $planOk = $false
                }
            }

            $schemeRes = Invoke-PowerCfg -Arguments @('/getactivescheme') -PowerCfgExe $PowerCfgExe
            if ($schemeRes.ExitCode -eq 0 -and $schemeRes.Output -match '([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})') {
                if ($Matches[1].ToLowerInvariant() -eq $guid.ToLowerInvariant()) {
                    $null = Invoke-PowerCfg -Arguments @('/setactive', $guid) -PowerCfgExe $PowerCfgExe
                }
                else {
                    & $log "Active power plan changed to $($Matches[1]); restored $guid without switching active plan."
                }
            }

            $q = Invoke-PowerCfg -Arguments @('/query', $guid, 'SUB_VIDEO', 'VIDEOIDLE') -PowerCfgExe $PowerCfgExe
            if ($q.ExitCode -ne 0 -or
                ($null -ne $ac -and ($q.Output -notmatch 'Current AC Power Setting Index:\s+0x([0-9a-fA-F]+)' -or [Convert]::ToInt32($Matches[1], 16) -ne [int]$ac))) {
                [void]$discrepancies.Add("AC VIDEOIDLE verification failed on $guid.")
                $planOk = $false
            }
            if ($q.ExitCode -ne 0 -or
                ($null -ne $dc -and ($q.Output -notmatch 'Current DC Power Setting Index:\s+0x([0-9a-fA-F]+)' -or [Convert]::ToInt32($Matches[1], 16) -ne [int]$dc))) {
                [void]$discrepancies.Add("DC VIDEOIDLE verification failed on $guid.")
                $planOk = $false
            }
        }
        catch {
            [void]$discrepancies.Add("Power plan restoration exception: $($_.Exception.Message)")
            $planOk = $false
        }
    }

    $verified = ($wakeOk -and $planOk -and $discrepancies.Count -eq 0)
    $journal.restoration.wakeRestored = $wakeOk
    $journal.restoration.planRestored = $planOk
    $journal.restoration.verified = $verified
    $journal.restoration.discrepancies = $discrepancies.ToArray()
    $journal.state = if ($verified) { 'Restored' } else { 'Failed' }
    Write-RecoveryJournal -JournalPath $JournalPath -Journal $journal

    if ($verified) {
        Remove-Item -LiteralPath $JournalPath -Force -ErrorAction SilentlyContinue
    }

    return [PSCustomObject]@{
        Found         = $true
        Verified      = $verified
        PlanRestored  = $planOk
        WakeRestored  = $wakeOk
        Discrepancies = $discrepancies.ToArray()
    }
}

function Get-LegacyStateDiagnostics {
    param(
        [Parameter(Mandatory = $true)][string]$LegacyWakePath,
        [Parameter(Mandatory = $true)][string]$LegacyDisplayPath
    )

    $findings = New-Object System.Collections.Generic.List[string]
    if (Test-Path -LiteralPath $LegacyWakePath) {
        $item = Get-Item -LiteralPath $LegacyWakePath
        $lines = @(Get-Content -LiteralPath $LegacyWakePath -ErrorAction SilentlyContinue)
        [void]$findings.Add("Legacy wake state file present ($($item.LastWriteTime)): $LegacyWakePath ($($lines.Count) entries). Preserved without blind replay.")
    }
    if (Test-Path -LiteralPath $LegacyDisplayPath) {
        $item = Get-Item -LiteralPath $LegacyDisplayPath
        [void]$findings.Add("Legacy display timeout file present ($($item.LastWriteTime)): $LegacyDisplayPath. Preserved without blind replay.")
    }
    return $findings.ToArray()
}

function Show-DelayMinutesDialog {
    param(
        [int]$DefaultMinutes = 60,
        [int]$MaxMinutes = 525600
    )

    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing

    $form = New-Object System.Windows.Forms.Form
    $form.Text = 'Sleep Timer'
    $form.Size = New-Object System.Drawing.Size(320, 155)
    $form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::FixedDialog
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    $form.StartPosition = [System.Windows.Forms.FormStartPosition]::CenterScreen
    $form.TopMost = $true

    $label = New-Object System.Windows.Forms.Label
    $label.Text = 'Minutes until sleep:'
    $label.AutoSize = $true
    $label.Location = New-Object System.Drawing.Point(16, 18)
    $form.Controls.Add($label)

    $textBox = New-Object System.Windows.Forms.TextBox
    $textBox.Text = "$DefaultMinutes"
    $textBox.Size = New-Object System.Drawing.Size(270, 24)
    $textBox.Location = New-Object System.Drawing.Point(16, 42)
    $form.Controls.Add($textBox)

    $okButton = New-Object System.Windows.Forms.Button
    $okButton.Text = 'OK'
    $okButton.Size = New-Object System.Drawing.Size(85, 28)
    $okButton.Location = New-Object System.Drawing.Point(110, 78)
    $form.Controls.Add($okButton)

    $cancelButton = New-Object System.Windows.Forms.Button
    $cancelButton.Text = 'Cancel'
    $cancelButton.Size = New-Object System.Drawing.Size(85, 28)
    $cancelButton.Location = New-Object System.Drawing.Point(201, 78)
    $cancelButton.DialogResult = [System.Windows.Forms.DialogResult]::Cancel
    $form.Controls.Add($cancelButton)

    $form.AcceptButton = $okButton
    $form.CancelButton = $cancelButton

    $script:parsedMinutes = $null
    $okButton.Add_Click({
        $parsed = 0
        if ([int]::TryParse($textBox.Text.Trim(), [ref]$parsed) -and $parsed -ge 0 -and $parsed -le $MaxMinutes) {
            $script:parsedMinutes = $parsed
            $form.DialogResult = [System.Windows.Forms.DialogResult]::OK
            $form.Close()
        }
        else {
            [System.Windows.Forms.MessageBox]::Show(
                "Please enter a whole number of minutes between 0 and $MaxMinutes.",
                'Invalid Input',
                [System.Windows.Forms.MessageBoxButtons]::OK,
                [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
            $textBox.Focus()
            $textBox.SelectAll()
        }
    })

    $form.Add_Shown({
        $form.Activate()
        $textBox.Focus()
        $textBox.SelectAll()
    })

    try {
        $result = $form.ShowDialog()
        if ($result -eq [System.Windows.Forms.DialogResult]::OK) {
            return $script:parsedMinutes
        }
        return $null
    }
    finally {
        $form.Dispose()
    }
}

function Invoke-LogRetention {
    param(
        [Parameter(Mandatory = $true)][string]$LogsDir,
        [int]$KeepCount = 20
    )

    if (-not (Test-Path -LiteralPath $LogsDir)) { return }
    $files = @(Get-ChildItem -LiteralPath $LogsDir -Filter 'Sleep-In-One-Hour_*.log' -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTimeUtc -Descending)
    if ($files.Count -gt $KeepCount) {
        foreach ($f in $files[$KeepCount..($files.Count - 1)]) {
            Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue
        }
    }
}
