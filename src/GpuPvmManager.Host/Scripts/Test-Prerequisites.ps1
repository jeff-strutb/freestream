#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Startup checks 2-4: Hyper-V role/feature installed, vmms running, Hyper-V module imports in 5.1.
.DESCRIPTION
  Args: {}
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
        $os = Get-CimInstance Win32_OperatingSystem
        $isServer = ([int]$os.ProductType -ne 1)
        # The vmms service exists only where Hyper-V is installed. The feature cmdlets take many seconds and
        # use DISM, so they only run when it's missing, to give the right answer.
        $svc = Get-Service -Name vmms -ErrorAction SilentlyContinue
        $featureInstalled = [bool]$svc
        $featureDetail = ''
        if ($isServer) {
            $featureDetail = 'Install-WindowsFeature -Name Hyper-V -IncludeManagementTools -Restart'
            if (-not $svc) {
                $f = Get-WindowsFeature -Name Hyper-V -ErrorAction SilentlyContinue
                $featureInstalled = [bool]($f -and $f.Installed)
            }
        } else {
            $featureDetail = 'Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All'
            if (-not $svc) {
                $f = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction SilentlyContinue
                $featureInstalled = [bool]($f -and [string]$f.State -eq 'Enabled')
            }
        }

        $vmmsRunning = [bool]($svc -and [string]$svc.Status -eq 'Running')

        $moduleOk = $false
        $moduleError = $null
        try { Import-Module Hyper-V -ErrorAction Stop; $moduleOk = $true } catch { $moduleError = $_.Exception.Message }

        $script:Result = [ordered]@{
            isServerSku       = $isServer
            osCaption         = [string]$os.Caption
            build             = [int]$os.BuildNumber
            hyperVInstalled   = $featureInstalled
            hyperVInstallHint = $featureDetail
            vmmsRunning       = $vmmsRunning
            vmmsExists        = [bool]$svc
            moduleImports     = $moduleOk
            moduleError       = $moduleError
            psVersion         = $PSVersionTable.PSVersion.ToString()
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
