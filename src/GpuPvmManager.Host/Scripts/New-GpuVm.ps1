#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Create-VM run steps 3, 4 and 6: the VM itself, firmware and security, integration services (R13).
.DESCRIPTION
  Args:
   step "vm":          { name, path, vhdxPath, memoryStartupBytes, processorCount, switchName? }
   step "firmware":    { vmId, isoPath?, secureBootTemplate?, secureBoot? }   (isoPath = manual install: DVD added and first in
                       boot order; template MicrosoftWindows by default, MicrosoftUEFICertificateAuthority for Linux)
   step "integration": { vmId, disableKeys: [service GUID] }   turns these off; Shutdown and Heartbeat stay as they are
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

        switch ([string]$A.step) {
            'vm' {
                if (Get-VM -Name $A.name -ErrorAction SilentlyContinue) {
                    Stop-WithCategory 'InvalidArgument' "A virtual machine named $($A.name) already exists."
                }
                $p = @{
                    Name               = [string]$A.name
                    Generation         = 2
                    MemoryStartupBytes = [UInt64]::Parse([string]$A.memoryStartupBytes)
                    VHDPath            = [string]$A.vhdxPath
                    Path               = [string]$A.path
                }
                if ($A.switchName) { $p.SwitchName = [string]$A.switchName }
                Send-Progress 20 'Creating the virtual machine'
                $vm = New-VM @p
                Set-VMProcessor -VM $vm -Count ([int]$A.processorCount)
                Set-VMMemory -VM $vm -DynamicMemoryEnabled $false
                $script:Result = [ordered]@{ vmId = [string]$vm.Id; configPath = [string]$vm.Path }
            }
            'firmware' {
                $vm = Get-VmOrFail $A.vmId
                Assert-VmOff $vm
                Send-Progress 20 'Setting up Secure Boot'
                $template = if ($A.secureBootTemplate) { [string]$A.secureBootTemplate } else { 'MicrosoftWindows' }
                if ($A.secureBoot -eq $false) { Set-VMFirmware -VM $vm -EnableSecureBoot Off }
                else { Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate $template }
                Send-Progress 50 'Adding the Trusted Platform Module'
                Set-VMKeyProtector -VM $vm -NewLocalKeyProtector
                Enable-VMTPM -VM $vm
                if ($A.isoPath) {
                    Send-Progress 80 'Attaching the installation image'
                    $dvd = Add-VMDvdDrive -VM $vm -Path ([string]$A.isoPath) -Passthru
                    Set-VMFirmware -VM $vm -FirstBootDevice $dvd
                }
                $script:Result = [ordered]@{ vmId = [string]$vm.Id }
            }
            'integration' {
                $vm = Get-VmOrFail $A.vmId
                Send-Progress 30 'Turning off integration services'
                $changed = Disable-IntegrationServices $vm $A.disableKeys
                $script:Result = [ordered]@{ vmId = [string]$vm.Id; disabled = [object[]]$changed }
            }
            default { Stop-WithCategory 'InvalidArgument' "Unknown step '$($A.step)'." }
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
