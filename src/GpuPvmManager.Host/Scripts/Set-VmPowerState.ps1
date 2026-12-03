#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Start, graceful Shut down (with timeout), Turn off, or delete saved state.
.DESCRIPTION
  Args: { vmId, action: "start"|"shutdown"|"turnoff"|"deleteSavedState"|"waitHeartbeat", timeoutSeconds? }
  waitHeartbeat waits until the guest's Heartbeat integration service reports OK (the guest OS is up).
  shutdown returns completed=false (not an error) on timeout or when the guest refuses, so the app can
  offer Turn off behind a second confirmation.
#>

[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$ArgsJson)

# ---- Common runner contract (identical in every script) ---------------------------------
# One JSON object on stdout: { ok, data, error }. Progress on stderr: ##progress|<pct>|<text>.
# Never prompts. Runnable on its own from an elevated console with -ArgsJson <path>.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
$InformationPreference = 'SilentlyContinue'
$VerbosePreference = 'SilentlyContinue'
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
# Windows PowerShell 5.1 serializes PSObject-wrapped arrays as {value, Count} because of the System.Array
# type data; removing it makes ConvertTo-Json emit plain JSON arrays.
try { Remove-TypeData -TypeName System.Array -ErrorAction Stop } catch { }

function Send-Progress([int]$Percent, [string]$Text) { [Console]::Error.WriteLine("##progress|$Percent|$Text") }

function Stop-WithCategory([string]$Category, [string]$Message) {
    $ex = New-Object System.InvalidOperationException($Message)
    $rec = New-Object System.Management.Automation.ErrorRecord($ex, "GpuPvm.$Category",
        [System.Management.Automation.ErrorCategory]::InvalidOperation, $null)
    throw $rec
}

function Test-Cancel {
    if ($A -and $A.cancelFile -and (Test-Path -LiteralPath $A.cancelFile)) {
        Stop-WithCategory 'Cancelled' 'The operation was cancelled.'
    }
}

function Write-Envelope([bool]$Ok, $Data, $Err) {
    $o = [ordered]@{ ok = $Ok; data = $Data; error = $Err }
    $json = ConvertTo-Json -InputObject $o -Depth 12 -Compress
    # Into the file the app names, so finishing never waits on the app reading stdout.
    if ($A -and $A.resultFile) { [IO.File]::WriteAllText([string]$A.resultFile, $json, (New-Object System.Text.UTF8Encoding($false))) }
    else { [Console]::Out.WriteLine($json) }
}

function ConvertTo-ErrorObject($e) {
    $fqid = [string]$e.FullyQualifiedErrorId
    $cat = [string]$e.CategoryInfo.Category
    if ($fqid -match '^GpuPvm\.(\w+)') { $cat = $Matches[1] }
    [ordered]@{
        message               = [string]$e.Exception.Message
        category              = $cat
        fullyQualifiedErrorId = $fqid
        scriptStackTrace      = [string]$e.ScriptStackTrace
    }
}

function Get-VmOrFail([string]$Id) {
    $vm = Get-VM -Id $Id -ErrorAction SilentlyContinue
    if (-not $vm) { Stop-WithCategory 'NotFound' "No virtual machine with ID $Id exists on this host." }
    $vm
}

function Assert-VmOff($Vm) {
    $state = [string]$Vm.State
    if ($state -ne 'Off') {
        Stop-WithCategory 'VmNotOff' "$($Vm.Name) is $state. Turn off the virtual machine to apply these changes."
    }
}

function Unprotect-Blob([string]$Base64) {
    Add-Type -AssemblyName System.Security
    $bytes = [Convert]::FromBase64String($Base64)
    $entropy = [Text.Encoding]::UTF8.GetBytes('GpuPvmManager')
    $plain = [System.Security.Cryptography.ProtectedData]::Unprotect($bytes, $entropy,
        [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    try { [Text.Encoding]::UTF8.GetString($plain) } finally { [Array]::Clear($plain, 0, $plain.Length) }
}

function U64($v) { if ($null -eq $v) { return '0' } ([UInt64]$v).ToString([Globalization.CultureInfo]::InvariantCulture) }
function ToIso($d) { if ($null -eq $d) { return $null } ([DateTime]$d).ToUniversalTime().ToString('o') }

$A = $null
$script:Result = $null
$exitCode = 0
try {
    $A = Get-Content -LiteralPath $ArgsJson -Raw -Encoding UTF8 | ConvertFrom-Json
    & {
        Import-Module Hyper-V
        $vm = Get-VmOrFail $A.vmId
        $completed = $true
        $reason = $null
        switch ([string]$A.action) {
            'start' {
                Send-Progress 30 "Starting $($vm.Name)"
                Start-VM -VM $vm
            }
            'shutdown' {
                if ([string]$vm.State -ne 'Off') {
                    $timeout = if ($A.timeoutSeconds) { [int]$A.timeoutSeconds } else { 120 }
                    Send-Progress 20 "Shutting down $($vm.Name)"
                    $job = Stop-VM -VM $vm -Confirm:$false -AsJob
                    try {
                        $finished = Wait-Job -Job $job -Timeout $timeout
                        if (-not $finished) {
                            $completed = $false
                            $reason = "$($vm.Name) didn't shut down within $timeout seconds."
                            Stop-Job -Job $job
                        } elseif ([string]$job.State -eq 'Failed') {
                            $completed = $false
                            $reason = [string]$job.ChildJobs[0].JobStateInfo.Reason.Message
                            if (-not $reason) { $reason = "The guest refused to shut down." }
                        }
                    } finally {
                        Remove-Job -Job $job -Force -ErrorAction SilentlyContinue
                    }
                }
            }
            'turnoff' {
                Send-Progress 30 "Turning off $($vm.Name)"
                Stop-VM -VM $vm -TurnOff -Force -Confirm:$false
            }
            'waitHeartbeat' {
                $timeout = if ($A.timeoutSeconds) { [int]$A.timeoutSeconds } else { 300 }
                $deadline = (Get-Date).AddSeconds($timeout)
                Send-Progress 10 "Waiting for $($vm.Name) to finish starting"
                $completed = $false
                while ((Get-Date) -lt $deadline) {
                    $hb = Get-VMIntegrationService -VM $vm |
                        Where-Object { ([string]$_.Id).ToUpperInvariant().EndsWith('57164F39-9115-4E78-AB55-382F3BD5422D') -or $_.Name -eq 'Heartbeat' } |
                        Select-Object -First 1
                    if ($hb -and [string]$hb.PrimaryOperationalStatus -eq 'Ok') { $completed = $true; break }
                    Start-Sleep -Seconds 2
                }
                if (-not $completed) { $reason = "$($vm.Name) didn't report a heartbeat within $timeout seconds." }
            }
            'deleteSavedState' {
                if ([string]$vm.State -eq 'Saved') { Remove-VMSavedState -VM $vm }
            }
            default { Stop-WithCategory 'InvalidArgument' "Unknown action '$($A.action)'." }
        }
        $vm = Get-VM -Id $vm.Id
        $script:Result = [ordered]@{ completed = $completed; reason = $reason; state = [string]$vm.State }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
