#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Enumerates the host driver files for one GPU (R11), matched by PnP ID, never by name.
.DESCRIPTION
  Args: { pnpId }
  Win32_PnPSignedDriver (DeviceClass DISPLAY, DeviceID = pnpId), then Win32_PnPSignedDriverCIMDataFile
  where Antecedent.DeviceID = pnpId. Files under \DriverStore\FileRepository\<repo>\ become repo folders
  (copied whole, once); everything else is a loose file mirrored to the same path in the guest.
  On AMD, also the non-display store folders holding atio6axx/atioglxx/amdocl64/amdvlk64.dll (componentFolders), which
  Windows guests need for OpenGL, OpenCL and Vulkan; openGlFolders names the copied folders that hold atio6axx.dll.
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
        $pnp = [string]$A.pnpId
        Send-Progress 10 'Finding the GPU driver'
        $drv = Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass='DISPLAY'" |
            Where-Object { [string]::Equals([string]$_.DeviceID, $pnp, [StringComparison]::OrdinalIgnoreCase) } |
            Select-Object -First 1
        if (-not $drv) { Stop-WithCategory 'DriverNotFound' "No display driver is installed for $pnp." }

        Send-Progress 30 'Listing driver files (this can take a minute)'
        $names = @(Get-CimInstance Win32_PnPSignedDriverCIMDataFile |
            Where-Object { $_.Antecedent -and [string]::Equals([string]$_.Antecedent.DeviceID, $pnp, [StringComparison]::OrdinalIgnoreCase) } |
            ForEach-Object { [string]$_.Dependent.Name } |
            Where-Object { $_ } | Sort-Object -Unique)
        if ($names.Count -eq 0) {
            Stop-WithCategory 'DriverNotFound' "No driver files were found for $pnp. The host driver may not be installed, or the GPU was matched wrongly."
        }

        $repoRoot = Join-Path $env:SystemRoot 'System32\DriverStore\FileRepository'
        $repos = @{}
        $loose = New-Object System.Collections.ArrayList
        $skipped = New-Object System.Collections.ArrayList
        $sysDrive = $env:SystemDrive.TrimEnd('\') + '\'
        foreach ($n in $names) {
            if ($n -match '\\DriverStore\\FileRepository\\([^\\]+)\\') {
                $folder = $Matches[1]
                if (-not $repos.ContainsKey($folder.ToLowerInvariant())) {
                    $repos[$folder.ToLowerInvariant()] = [ordered]@{ name = $folder; hostPath = (Join-Path $repoRoot $folder) }
                }
            } elseif ($n.StartsWith($sysDrive, [StringComparison]::OrdinalIgnoreCase)) {
                if (Test-Path -LiteralPath $n -PathType Leaf) { [void]$loose.Add($n) } else { [void]$skipped.Add($n) }
            } else {
                [void]$skipped.Add($n)
            }
        }
        foreach ($r in $repos.Values) {
            if (-not (Test-Path -LiteralPath $r.hostPath -PathType Container)) {
                Stop-WithCategory 'DriverNotFound' "Driver package folder $($r.hostPath) is missing."
            }
        }

        # AMD can ship its real OpenGL driver (atio6axx.dll, atioglxx.dll), and OpenCL and Vulkan, in separate packages
        # (amdogl/amdocl/amdvlk.inf) that aren't the GPU's own files. The guest's OpenGL stub loads atio6axx.dll from the
        # host's amdogl folder under HostDriverStore; without that folder every OpenGL program fails with error 126.
        # Display packages are left out: an older one still in the store can hold atio6axx.dll too.
        $components = [ordered]@{}
        $openGl = New-Object System.Collections.ArrayList
        if ($pnp -match 'VEN_1002') {
            Send-Progress 70 'Finding AMD OpenGL, OpenCL and Vulkan packages'
            $hits = @(Get-ChildItem $repoRoot -Recurse -Depth 2 -File -Include atio6axx.dll, atioglxx.dll, amdocl64.dll, amdvlk64.dll -ErrorAction SilentlyContinue)
            foreach ($h in $hits) {
                $folder = $h.FullName.Substring($repoRoot.Length + 1).Split('\')[0]
                $key = $folder.ToLowerInvariant()
                if ($h.Name -ieq 'atio6axx.dll' -and -not ($openGl -contains $folder)) { [void]$openGl.Add($folder) }
                if ($repos.ContainsKey($key) -or $components.Contains($key)) { continue }
                $path = Join-Path $repoRoot $folder
                $isDisplay = [bool](Get-ChildItem -LiteralPath $path -Filter '*.inf' -File |
                    Select-String -Pattern '^\s*Class\s*=\s*Display\b' -Quiet)
                if (-not $isDisplay) { $components[$key] = [ordered]@{ name = $folder; hostPath = $path } }
            }
            # Only folders that are copied count as the guest's OpenGL driver.
            $openGl = @($openGl | Where-Object { $repos.ContainsKey($_.ToLowerInvariant()) -or $components.Contains($_.ToLowerInvariant()) })
        }

        $script:Result = [ordered]@{
            pnpId         = $pnp
            driverVersion = [string]$drv.DriverVersion
            driverDate    = if ($drv.DriverDate) { ([DateTime]$drv.DriverDate).ToString('yyyy-MM-dd') } else { $null }
            infName       = [string]$drv.InfName
            repoFolders   = [object[]]@($repos.Values)
            componentFolders = [object[]]@($components.Values)
            openGlFolders = [object[]]@($openGl)
            looseFiles    = [object[]]$loose.ToArray()
            skipped       = [object[]]$skipped.ToArray()
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
