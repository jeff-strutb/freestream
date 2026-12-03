#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Every VM on the host (or one, by vmId) with the settings the proven rules check and its GPU adapters.
.DESCRIPTION
  Args: { "vmId": "<guid or null>" }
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
        $vms = if ($A.vmId) { @(Get-VmOrFail $A.vmId) } else { @(Get-VM) }
        $gsiGuid = '6C09BB55-D683-4DA0-8931-C9BF705F6480'
        $list = New-Object System.Collections.ArrayList
        foreach ($vm in $vms) {
            $adapters = @(Get-VMGpuPartitionAdapter -VM $vm -ErrorAction SilentlyContinue | ForEach-Object {
                [ordered]@{
                    id           = [string]$_.Id
                    instancePath = [string]$_.InstancePath
                    limits       = [ordered]@{
                        minVram = U64 $_.MinPartitionVRAM;       maxVram = U64 $_.MaxPartitionVRAM;       optimalVram = U64 $_.OptimalPartitionVRAM
                        minEncode = U64 $_.MinPartitionEncode;   maxEncode = U64 $_.MaxPartitionEncode;   optimalEncode = U64 $_.OptimalPartitionEncode
                        minDecode = U64 $_.MinPartitionDecode;   maxDecode = U64 $_.MaxPartitionDecode;   optimalDecode = U64 $_.OptimalPartitionDecode
                        minCompute = U64 $_.MinPartitionCompute; maxCompute = U64 $_.MaxPartitionCompute; optimalCompute = U64 $_.OptimalPartitionCompute
                    }
                }
            })
            $disk = Get-VMHardDiskDrive -VM $vm | Where-Object { $_.ControllerNumber -eq 0 -and $_.ControllerLocation -eq 0 } | Select-Object -First 1
            $secureBoot = $false
            $template = ''
            if ([int]$vm.Generation -eq 2) {
                $fw = Get-VMFirmware -VM $vm -ErrorAction SilentlyContinue
                $secureBoot = [bool]($fw -and [string]$fw.SecureBoot -eq 'On')
                if ($fw) { $template = [string]$fw.SecureBootTemplate }
            }
            $dedicated = @(Get-VMAssignableDevice -VM $vm -ErrorAction SilentlyContinue | ForEach-Object {
                [ordered]@{ locationPath = [string]$_.LocationPath; instanceId = (([string]$_.InstanceID) -replace '^PCIP\\', 'PCI\').ToUpperInvariant(); name = [string]$_.Name }
            })
            $sec = Get-VMSecurity -VM $vm -ErrorAction SilentlyContinue
            $services = @(Get-VMIntegrationService -VM $vm -ErrorAction SilentlyContinue)
            $gsi = $services |
                Where-Object { ([string]$_.Id).ToUpperInvariant().EndsWith($gsiGuid) -or $_.Name -eq 'Guest Service Interface' } |
                Select-Object -First 1
            $ics = @($services | ForEach-Object {
                [ordered]@{ key = (([string]$_.Id) -split '\\')[-1].ToUpperInvariant(); name = [string]$_.Name; enabled = [bool]$_.Enabled }
            })
            [void]$list.Add([ordered]@{
                id                       = [string]$vm.Id
                name                     = [string]$vm.Name
                state                    = [string]$vm.State
                generation               = [int]$vm.Generation
                version                  = [string]$vm.Version
                processorCount           = [int]$vm.ProcessorCount
                memoryStartupBytes       = U64 $vm.MemoryStartup
                memoryAssignedBytes      = U64 $vm.MemoryAssigned
                dynamicMemory            = [bool]$vm.DynamicMemoryEnabled
                lowMmioBytes             = U64 $vm.LowMemoryMappedIoSpace
                highMmioBytes            = U64 $vm.HighMemoryMappedIoSpace
                guestControlledCacheTypes = [bool]$vm.GuestControlledCacheTypes
                automaticStopAction      = [string]$vm.AutomaticStopAction
                checkpointType           = [string]$vm.CheckpointType
                path                     = [string]$vm.Path
                diskPath                 = if ($disk) { [string]$disk.Path } else { $null }
                secureBoot               = $secureBoot
                tpmEnabled               = [bool]($sec -and $sec.TpmEnabled)
                guestServiceInterface    = [bool]($gsi -and $gsi.Enabled)
                integrationServices      = [object[]]$ics
                secureBootTemplate       = $template
                dedicatedDevices         = [object[]]$dedicated
                gpuAdapters              = [object[]]$adapters
            })
        }
        $script:Result = [ordered]@{ vms = [object[]]$list.ToArray() }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
