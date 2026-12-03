#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Adds or updates the VM's GPU partition adapter (R7, R10). VM must be Off (R3).
.DESCRIPTION
  Args: { vmId, instancePath, limits: { minVram, maxVram, optimalVram, minEncode, ... optimalCompute } }
  All limit values are decimal strings (Encode at 100% is UInt64.MaxValue).
  An adapter on a different GPU is removed first; the adapter is always added with -InstancePath.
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
        Assert-VmOff $vm
        $path = [string]$A.instancePath
        $hostGpu = Get-VMHostPartitionableGpu | Where-Object { [string]::Equals([string]$_.Name, $path, [StringComparison]::OrdinalIgnoreCase) }
        if (-not $hostGpu) { Stop-WithCategory 'NotFound' 'The selected GPU is not partitionable on this host.' }

        $existing = @(Get-VMGpuPartitionAdapter -VM $vm -ErrorAction SilentlyContinue)
        foreach ($ad in $existing) {
            if (-not [string]::Equals([string]$ad.InstancePath, $path, [StringComparison]::OrdinalIgnoreCase)) {
                Send-Progress 15 'Removing the adapter for the previous GPU'
                Remove-VMGpuPartitionAdapter -VMGpuPartitionAdapter $ad
            }
        }
        $adapter = Get-VMGpuPartitionAdapter -VM $vm -ErrorAction SilentlyContinue |
            Where-Object { [string]::Equals([string]$_.InstancePath, $path, [StringComparison]::OrdinalIgnoreCase) } |
            Select-Object -First 1
        if (-not $adapter) {
            Send-Progress 35 'Adding the GPU partition adapter'
            Add-VMGpuPartitionAdapter -VM $vm -InstancePath $path
            $adapter = Get-VMGpuPartitionAdapter -VM $vm |
                Where-Object { [string]::Equals([string]$_.InstancePath, $path, [StringComparison]::OrdinalIgnoreCase) } |
                Select-Object -First 1
        }

        Send-Progress 70 'Setting the GPU allocation'
        $L = $A.limits
        function P([string]$name) { [UInt64]::Parse([string]$L.$name, [Globalization.CultureInfo]::InvariantCulture) }
        Set-VMGpuPartitionAdapter -VMGpuPartitionAdapter $adapter `
            -MinPartitionVRAM (P 'minVram') -MaxPartitionVRAM (P 'maxVram') -OptimalPartitionVRAM (P 'optimalVram') `
            -MinPartitionEncode (P 'minEncode') -MaxPartitionEncode (P 'maxEncode') -OptimalPartitionEncode (P 'optimalEncode') `
            -MinPartitionDecode (P 'minDecode') -MaxPartitionDecode (P 'maxDecode') -OptimalPartitionDecode (P 'optimalDecode') `
            -MinPartitionCompute (P 'minCompute') -MaxPartitionCompute (P 'maxCompute') -OptimalPartitionCompute (P 'optimalCompute')

        $a = Get-VMGpuPartitionAdapter -VM $vm | Select-Object -First 1
        $script:Result = [ordered]@{
            instancePath = [string]$a.InstancePath
            optimalVram  = U64 $a.OptimalPartitionVRAM
            maxEncode    = U64 $a.MaxPartitionEncode
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
