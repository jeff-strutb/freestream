#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Remove partially created virtual machine: deletes only what the failed run created.
.DESCRIPTION
  Args: { vmId?, vhdxPaths: [path], folders: [path] }
  Folders are listed only if the run created them, so they're removed recursively.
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
    [Console]::Out.WriteLine((ConvertTo-Json -InputObject $o -Depth 12 -Compress))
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
        $removed = New-Object System.Collections.ArrayList
        if ($A.vmId) {
            $vm = Get-VM -Id $A.vmId -ErrorAction SilentlyContinue
            if ($vm) {
                if ([string]$vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force -Confirm:$false }
                foreach ($ad in @(Get-VMGpuPartitionAdapter -VM $vm -ErrorAction SilentlyContinue)) { Remove-VMGpuPartitionAdapter -VMGpuPartitionAdapter $ad }
                Remove-VM -VM $vm -Force
                [void]$removed.Add("virtual machine $($vm.Name)")
            }
        }
        foreach ($p in @($A.vhdxPaths)) {
            if (-not $p) { continue }
            try { Dismount-VHD -Path $p -ErrorAction SilentlyContinue } catch { }
            if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force; [void]$removed.Add($p) }
        }
        foreach ($f in @($A.folders)) {
            if (-not $f) { continue }
            if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Recurse -Force; [void]$removed.Add($f) }
        }
        $script:Result = [ordered]@{ removed = [object[]]$removed.ToArray() }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
