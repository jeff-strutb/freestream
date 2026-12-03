#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Changes virtual processors, startup memory and/or applies the GPU-P settings (R5, R6, R13). VM must be Off (R3).
.DESCRIPTION
  Args: { vmId, processorCount?, startupMemoryBytes?, gpuSettings?: { highMmioBytes, disableIntegrationKeys: [GUID] } }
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
        function Disable-IntegrationServices($Vm, $Keys) {
            # Keys are service GUIDs (the last segment of the service Id), stable across host languages.
            $changed = @()
            foreach ($svc in @(Get-VMIntegrationService -VM $Vm)) {
                $key = (([string]$svc.Id) -split '\\')[-1].ToUpperInvariant()
                if ((@($Keys) -contains $key) -and $svc.Enabled) {
                    Disable-VMIntegrationService -VMIntegrationService $svc
                    $changed += [string]$svc.Name
                }
            }
            ,$changed
        }

        $vm = Get-VmOrFail $A.vmId
        Assert-VmOff $vm
        if ($null -ne $A.processorCount) {
            Send-Progress 20 'Setting virtual processors'
            Set-VMProcessor -VM $vm -Count ([int]$A.processorCount)
        }
        if ($A.gpuSettings) {
            Send-Progress 40 'Applying GPU partitioning settings'
            Set-VMMemory -VM $vm -DynamicMemoryEnabled $false
            $low = if ($A.gpuSettings.lowMmioBytes) { [UInt64]::Parse([string]$A.gpuSettings.lowMmioBytes) } else { [UInt64]1GB }
            Set-VM -VM $vm -GuestControlledCacheTypes $true -LowMemoryMappedIoSpace $low `
                -HighMemoryMappedIoSpace ([UInt64]::Parse([string]$A.gpuSettings.highMmioBytes)) `
                -AutomaticStopAction TurnOff -CheckpointType Disabled
            Send-Progress 55 'Turning off integration services'
            Disable-IntegrationServices $vm $A.gpuSettings.disableIntegrationKeys | Out-Null
        }
        if ($null -ne $A.startupMemoryBytes) {
            Send-Progress 70 'Setting startup memory'
            Set-VMMemory -VM $vm -StartupBytes ([UInt64]::Parse([string]$A.startupMemoryBytes))
        }
        $vm = Get-VM -Id $vm.Id
        $script:Result = [ordered]@{
            processorCount     = [int]$vm.ProcessorCount
            memoryStartupBytes = U64 $vm.MemoryStartup
            highMmioBytes      = U64 $vm.HighMemoryMappedIoSpace
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
