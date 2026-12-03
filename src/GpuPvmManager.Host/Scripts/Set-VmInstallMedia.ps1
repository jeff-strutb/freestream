#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Attaches a Linux seed ISO to a VM, reports an install's progress, and removes the install media when it's done.
.DESCRIPTION
  Args: { action: attachSeed, vmId, seedPath, pipe }, { action: status, vmId }, { action: finish, vmId, folder } or { action: clearSerial, vmId }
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
        if ([string]$A.action -eq 'status') {
            # What Hyper-V can see from outside the guest: how much it has written, and how busy it is.
            $disk = @(Get-VMHardDiskDrive -VM $vm) | Select-Object -First 1
            $script:Result = [ordered]@{
                state     = [string]$vm.State
                diskBytes = if ($disk) { U64 (Get-VHD -Path $disk.Path).FileSize } else { '0' }
                cpuUsage  = [int]$vm.CPUUsage
            }
            return
        }
        Assert-VmOff $vm
        switch ([string]$A.action) {
            'attachSeed' {
                Send-Progress 50 'Attaching the answer file'
                Add-VMDvdDrive -VM $vm -Path ([string]$A.seedPath) | Out-Null
                # The installer reports its steps over COM1; the app reads this pipe.
                Set-VMComPort -VM $vm -Number 1 -Path ([string]$A.pipe)
                $script:Result = [ordered]@{ vmId = [string]$vm.Id }
            }
            'finish' {
                $disk = @(Get-VMHardDiskDrive -VM $vm) | Select-Object -First 1
                if (-not $disk) { Stop-WithCategory 'NotFound' "$($vm.Name) has no virtual hard disk." }
                # A dynamic VHDX starts at a few MB; an installed system is gigabytes.
                $used = (Get-VHD -Path $disk.Path).FileSize
                if ($used -lt 1GB) {
                    Stop-WithCategory 'InvalidArgument' "$($vm.Name) turned off before anything was installed. Connect to it and start it to see the installer's message."
                }
                Send-Progress 40 'Removing the installer'
                foreach ($dvd in @(Get-VMDvdDrive -VM $vm)) { Remove-VMDvdDrive -VMDvdDrive $dvd }
                Set-VMFirmware -VM $vm -FirstBootDevice $disk
                if ($A.folder -and (Test-Path -LiteralPath ([string]$A.folder))) {
                    Remove-Item -LiteralPath ([string]$A.folder) -Recurse -Force
                }
                $script:Result = [ordered]@{ vmId = [string]$vm.Id; diskBytes = (U64 $used) }
            }
            'clearSerial' {
                Set-VMComPort -VM $vm -Number 1 -Path ''
                $script:Result = [ordered]@{ vmId = [string]$vm.Id }
            }
            default { Stop-WithCategory 'InvalidArgument' "Unknown action '$($A.action)'." }
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
