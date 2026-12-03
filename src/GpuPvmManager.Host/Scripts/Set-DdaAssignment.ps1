#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Dedicates a GPU to a VM (Discrete Device Assignment) or returns it to the host. VM must be Off (R3).
.DESCRIPTION
  Args:
   action "attach": { vmId, pnpId, locationPath, lowMmioBytes, highMmioBytes }
   action "detach": { vmId, locationPath }
  attach: Disable-PnpDevice, Dismount-VMHostAssignableDevice -Force, Set-VM (cache types, MMIO, stop action),
  Add-VMAssignableDevice. A failure after the dismount mounts the GPU back on the host before reporting.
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
        $loc = [string]$A.locationPath
        if (-not $loc) { Stop-WithCategory 'InvalidArgument' 'The GPU has no PCIe location path.' }

        function Enable-HostDevice([string]$LocationPath) {
            foreach ($d in @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue)) {
                $paths = @((Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName DEVPKEY_Device_LocationPaths -ErrorAction SilentlyContinue).Data)
                if ($paths -contains $LocationPath) { Enable-PnpDevice -InstanceId $d.InstanceId -Confirm:$false -ErrorAction SilentlyContinue; return [string]$d.FriendlyName }
            }
            $null
        }

        switch ([string]$A.action) {
            'attach' {
                $dismounted = $false
                try {
                    Send-Progress 15 'Disabling the GPU on the host'
                    Disable-PnpDevice -InstanceId ([string]$A.pnpId) -Confirm:$false
                    Send-Progress 35 'Dismounting the GPU from the host'
                    Dismount-VMHostAssignableDevice -LocationPath $loc -Force
                    $dismounted = $true
                    Send-Progress 60 'Preparing the virtual machine'
                    Set-VM -VM $vm -GuestControlledCacheTypes $true -AutomaticStopAction TurnOff `
                        -LowMemoryMappedIoSpace ([UInt64]::Parse([string]$A.lowMmioBytes)) `
                        -HighMemoryMappedIoSpace ([UInt64]::Parse([string]$A.highMmioBytes))
                    Send-Progress 80 'Assigning the GPU to the virtual machine'
                    Add-VMAssignableDevice -VM $vm -LocationPath $loc
                } catch {
                    $original = $_
                    if ($dismounted) {
                        try { Mount-VMHostAssignableDevice -LocationPath $loc } catch { }
                    }
                    try { Enable-PnpDevice -InstanceId ([string]$A.pnpId) -Confirm:$false -ErrorAction SilentlyContinue } catch { }
                    throw $original
                }
                $script:Result = [ordered]@{ attached = $true; locationPath = $loc }
            }
            'detach' {
                Send-Progress 20 'Removing the GPU from the virtual machine'
                Remove-VMAssignableDevice -VM $vm -LocationPath $loc
                Send-Progress 50 'Mounting the GPU on the host'
                Mount-VMHostAssignableDevice -LocationPath $loc
                Send-Progress 80 'Enabling the GPU on the host'
                Start-Sleep -Seconds 2
                $name = Enable-HostDevice $loc
                $script:Result = [ordered]@{ detached = $true; friendlyName = $name }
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
