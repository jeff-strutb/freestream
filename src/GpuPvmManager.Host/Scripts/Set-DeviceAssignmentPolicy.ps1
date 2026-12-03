#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  R1/R2: read, apply or check Group Policy ownership of the Server device-assignment policy.
.DESCRIPTION
  Args: { "action": "get" | "apply" | "detectGpo" }
  apply sets RequireSecureDeviceAssignment = 0 and RequireSupportedDeviceAssignment = 0 (DWORD) under
  HKLM\SOFTWARE\Policies\Microsoft\Windows\HyperV, then restarts vmms. Running VMs are unaffected.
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
        $key = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\HyperV'
        $names = @('RequireSecureDeviceAssignment', 'RequireSupportedDeviceAssignment')

        function Read-Policy {
            $vals = [ordered]@{ requireSecureDeviceAssignment = $null; requireSupportedDeviceAssignment = $null }
            if (Test-Path -LiteralPath $key) {
                $p = Get-ItemProperty -LiteralPath $key
                if ($null -ne $p.RequireSecureDeviceAssignment) { $vals.requireSecureDeviceAssignment = [int]$p.RequireSecureDeviceAssignment }
                if ($null -ne $p.RequireSupportedDeviceAssignment) { $vals.requireSupportedDeviceAssignment = [int]$p.RequireSupportedDeviceAssignment }
            }
            $vals.compliant = ($vals.requireSecureDeviceAssignment -eq 0 -and $vals.requireSupportedDeviceAssignment -eq 0)
            $vals
        }

        switch ([string]$A.action) {
            'get' {
                $script:Result = Read-Policy
            }
            'apply' {
                Send-Progress 10 'Setting device-assignment policy'
                if (-not (Test-Path -LiteralPath $key)) { New-Item -Path $key -Force | Out-Null }
                foreach ($n in $names) {
                    New-ItemProperty -LiteralPath $key -Name $n -PropertyType DWord -Value 0 -Force | Out-Null
                }
                Send-Progress 40 'Restarting the Hyper-V Virtual Machine Management service'
                Restart-Service -Name vmms -Force
                $deadline = (Get-Date).AddSeconds(60)
                while ((Get-Service -Name vmms).Status -ne 'Running') {
                    if ((Get-Date) -gt $deadline) { throw 'The vmms service did not return to Running within 60 seconds.' }
                    Start-Sleep -Milliseconds 500
                }
                Send-Progress 90 'Reading the policy back'
                $r = Read-Policy
                if (-not $r.compliant) { throw 'The policy values did not read back as 0 after applying.' }
                $script:Result = $r
            }
            'detectGpo' {
                $cs = Get-CimInstance Win32_ComputerSystem
                $managed = $false
                $detail = $null
                if ([bool]$cs.PartOfDomain) {
                    Send-Progress 20 'Reading the resultant set of policy (gpresult)'
                    $xmlPath = Join-Path $env:TEMP ("gpvm-gpresult-{0}.xml" -f [guid]::NewGuid().ToString('N'))
                    try {
                        & "$env:SystemRoot\System32\gpresult.exe" /scope computer /x $xmlPath /f 2>&1 | Out-Null
                        if (Test-Path -LiteralPath $xmlPath) {
                            $text = Get-Content -LiteralPath $xmlPath -Raw
                            foreach ($n in $names) {
                                if ($text -match [regex]::Escape($n)) { $managed = $true }
                            }
                            if ($text -match 'Policies\\Microsoft\\Windows\\HyperV') { $managed = $true }
                            if ($managed) { $detail = 'gpresult lists a Group Policy setting under Policies\Microsoft\Windows\HyperV.' }
                        } else {
                            $detail = 'gpresult produced no report; Group Policy ownership is unknown.'
                        }
                    } finally {
                        Remove-Item -LiteralPath $xmlPath -Force -ErrorAction SilentlyContinue
                    }
                }
                $script:Result = [ordered]@{ isDomainJoined = [bool]$cs.PartOfDomain; managedByGpo = $managed; detail = $detail }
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
