#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs a vendor driver in a Windows guest that has a dedicated GPU (DDA), over PowerShell Direct.
.DESCRIPTION
  Args: { vmId, credentialBlob, folders: [host folder] }
  Each folder (an extracted driver INF folder) is copied to C:\ProgramData\GpuPvmManager\guestdriver\<n> and installed
  with pnputil /add-driver *.inf /subdirs /install. Returns the guest's display devices afterwards.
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
        if ([string]$vm.State -ne 'Running') { Stop-WithCategory 'InvalidArgument' "$($vm.Name) must be running." }
        $c = (Unprotect-Blob ([string]$A.credentialBlob)) | ConvertFrom-Json
        $cred = New-Object System.Management.Automation.PSCredential([string]$c.userName, (ConvertTo-SecureString ([string]$c.password) -AsPlainText -Force))
        $c = $null
        $session = $null
        try {
            Send-Progress 5 'Connecting to the guest'
            $session = New-PSSession -VMId $vm.Id -Credential $cred
            $root = 'C:\ProgramData\GpuPvmManager\guestdriver'
            Invoke-Command -Session $session -ArgumentList $root -ScriptBlock {
                param($root)
                if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
                New-Item -ItemType Directory -Path $root -Force | Out-Null
            }
            $folders = @($A.folders)
            $n = 0
            foreach ($f in $folders) {
                $n++
                Send-Progress ([int](10 + 50 * $n / [Math]::Max(1, $folders.Count))) "Copying $(Split-Path -Leaf $f)"
                $dest = "$root\$n"
                Invoke-Command -Session $session -ArgumentList $dest -ScriptBlock { param($d) New-Item -ItemType Directory -Path $d -Force | Out-Null }
                Copy-Item -ToSession $session -Path (Join-Path ([string]$f) '*') -Destination $dest -Recurse -Force
            }
            Send-Progress 70 'Installing the driver in the guest'
            $r = Invoke-Command -Session $session -ArgumentList $root -ScriptBlock {
                param($root)
                $out = & "$env:SystemRoot\System32\pnputil.exe" /add-driver "$root\*.inf" /subdirs /install 2>&1 | Out-String
                $code = $LASTEXITCODE
                $devices = @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue | ForEach-Object {
                    [pscustomobject]@{
                        friendlyName = [string]$_.FriendlyName; status = [string]$_.Status
                        driverVersion = [string](Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName DEVPKEY_Device_DriverVersion -ErrorAction SilentlyContinue).Data
                    }
                })
                [pscustomobject]@{ exitCode = $code; output = $out; devices = $devices }
            }
            if ($r.exitCode -ne 0 -and $r.exitCode -ne 3010 -and $r.exitCode -ne 259) { throw "pnputil in the guest failed ($($r.exitCode)): $($r.output)" }
            $script:Result = [ordered]@{
                rebootRequired = ($r.exitCode -eq 3010)
                devices = [object[]]@($r.devices | ForEach-Object { [ordered]@{ friendlyName = $_.friendlyName; status = $_.status; driverVersion = $_.driverVersion } })
            }
        }
        finally {
            if ($session) { Remove-PSSession -Session $session -ErrorAction SilentlyContinue }
            $cred = $null
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
