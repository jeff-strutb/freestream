#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Builds the diagnostics zip: app logs, journal, Get-VMHostPartitionableGpu | fl *, Get-VM | fl * with
  each VM's GPU adapter, R1 registry values, the three Hyper-V logs for 24 h, OS/build, GPU driver versions.
.DESCRIPTION
  Args: { zipPath, appLogDir, journalPath, settingsPath }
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
        $work = Join-Path $env:TEMP ("GpuPvmDiag-{0}" -f [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $work -Force | Out-Null
        try {
            function Save-Text([string]$Name, [scriptblock]$Block) {
                $file = Join-Path $work $Name
                try { (& $Block | Out-String -Width 4096) | Set-Content -LiteralPath $file -Encoding UTF8 }
                catch { "FAILED: $($_.Exception.Message)" | Set-Content -LiteralPath $file -Encoding UTF8 }
            }

            Send-Progress 5 'Copying app logs and journal'
            if ($A.appLogDir -and (Test-Path -LiteralPath $A.appLogDir)) {
                Copy-Item -LiteralPath $A.appLogDir -Destination (Join-Path $work 'logs') -Recurse -Force
            }
            foreach ($f in @($A.journalPath, $A.settingsPath)) {
                if ($f -and (Test-Path -LiteralPath $f)) { Copy-Item -LiteralPath $f -Destination $work -Force }
            }

            Send-Progress 20 'Reading host and virtual machines'
            Save-Text 'host-os.txt' { Get-CimInstance Win32_OperatingSystem | Format-List Caption, Version, BuildNumber, OSArchitecture, ProductType, LastBootUpTime }
            Save-Text 'vmhost.txt' { Get-VMHost | Format-List * }
            Save-Text 'partitionable-gpus.txt' { Get-VMHostPartitionableGpu | Format-List * }
            Save-Text 'vms.txt' { Get-VM | Format-List * }
            Save-Text 'vm-gpu-adapters.txt' { foreach ($v in Get-VM) { "=== $($v.Name) ($($v.Id))"; Get-VMGpuPartitionAdapter -VM $v -ErrorAction SilentlyContinue | Format-List * } }
            Save-Text 'device-policy.txt' {
                $k = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\HyperV'
                if (Test-Path -LiteralPath $k) { Get-ItemProperty -LiteralPath $k | Format-List RequireSecureDeviceAssignment, RequireSupportedDeviceAssignment } else { 'Key not present.' }
            }
            Save-Text 'gpu-drivers.txt' { Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass='DISPLAY'" | Format-List DeviceName, DeviceID, DriverVersion, DriverDate, InfName, Manufacturer }

            Send-Progress 50 'Exporting Hyper-V event logs (24 hours)'
            $q = '*[System[TimeCreated[timediff(@SystemTime) <= 86400000]]]'
            foreach ($log in @('Microsoft-Windows-Hyper-V-Worker-Admin', 'Microsoft-Windows-Hyper-V-VMMS-Admin', 'Microsoft-Windows-Hyper-V-Compute-Admin')) {
                $short = $log -replace '^Microsoft-Windows-Hyper-V-', ''
                & "$env:SystemRoot\System32\wevtutil.exe" epl $log (Join-Path $work "$short.evtx") "/q:$q" 2>&1 | Out-Null
                Save-Text "$short.txt" { Get-WinEvent -FilterHashtable @{ LogName = $log; StartTime = (Get-Date).AddHours(-24) } -ErrorAction SilentlyContinue | Format-List TimeCreated, Id, LevelDisplayName, Message }
            }

            Send-Progress 85 'Compressing'
            $zip = [string]$A.zipPath
            if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
            Compress-Archive -Path (Join-Path $work '*') -DestinationPath $zip -CompressionLevel Optimal
            $script:Result = [ordered]@{ zipPath = $zip; sizeBytes = U64 (Get-Item -LiteralPath $zip).Length }
        }
        finally {
            Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
