#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Lists the editions in a Windows ISO (install.wim or install.esd).
.DESCRIPTION
  Args: { "isoPath": "D:\\iso\\Win11.iso" }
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
        $iso = [string]$A.isoPath
        if (-not (Test-Path -LiteralPath $iso)) { Stop-WithCategory 'NotFound' "$iso doesn't exist." }
        $mounted = $false
        try {
            Send-Progress 20 'Mounting the ISO'
            $img = Mount-DiskImage -ImagePath $iso -StorageType ISO -PassThru
            $mounted = $true
            $vol = $img | Get-Volume | Select-Object -First 1
            if (-not $vol -or -not $vol.DriveLetter) { throw 'The ISO mounted without a drive letter.' }
            $root = "$($vol.DriveLetter):\"
            $wim = Join-Path $root 'sources\install.wim'
            if (-not (Test-Path -LiteralPath $wim)) { $wim = Join-Path $root 'sources\install.esd' }
            if (-not (Test-Path -LiteralPath $wim)) { Stop-WithCategory 'NotFound' 'The ISO has no sources\install.wim or sources\install.esd.' }
            Send-Progress 60 'Reading editions'
            $editions = @(Get-WindowsImage -ImagePath $wim | ForEach-Object {
                $detail = Get-WindowsImage -ImagePath $wim -Index $_.ImageIndex
                [ordered]@{
                    index       = [int]$_.ImageIndex
                    name        = [string]$_.ImageName
                    description = [string]$_.ImageDescription
                    sizeBytes   = U64 $_.ImageSize
                    languages   = [object[]]@($detail.Languages | ForEach-Object { [string]$_ })
                    architecture = [int]$detail.Architecture
                }
            })
            $script:Result = [ordered]@{ imageFile = (Split-Path -Leaf $wim); editions = [object[]]$editions }
        }
        finally {
            if ($mounted) { try { Dismount-DiskImage -ImagePath $iso | Out-Null } catch { } }
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
