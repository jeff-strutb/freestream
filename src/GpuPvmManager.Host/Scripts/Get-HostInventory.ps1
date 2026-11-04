#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Host CPU, memory, switches, partitionable GPUs (with PnP name, driver, VRAM) and R1 policy values.
.DESCRIPTION
  Args: { "includeDrivers": true }
  includeDrivers=false skips the slower driver/VRAM queries (used by the 10 s Host page refresh).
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
    [Console]::Out.WriteLine((ConvertTo-Json -InputObject $o -Depth 12 -Compress))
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
        Send-Progress 5 'Reading host'
        $os = Get-CimInstance Win32_OperatingSystem
        $cs = Get-CimInstance Win32_ComputerSystem
        $vmHost = Get-VMHost

        $policyKey = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\HyperV'
        $secure = $null; $supported = $null
        if (Test-Path -LiteralPath $policyKey) {
            $p = Get-ItemProperty -LiteralPath $policyKey
            if ($null -ne $p.RequireSecureDeviceAssignment) { $secure = [int]$p.RequireSecureDeviceAssignment }
            if ($null -ne $p.RequireSupportedDeviceAssignment) { $supported = [int]$p.RequireSupportedDeviceAssignment }
        }

        function Convert-InstancePathToPnpId([string]$Path) {
            $s = $Path.Trim()
            if ($s.StartsWith('\\?\')) { $s = $s.Substring(4) }
            $cut = $s.IndexOf('#{')
            if ($cut -ge 0) { $s = $s.Substring(0, $cut) }
            $s = $s.Replace('#', '\')
            if ($s.EndsWith('\GPUPARAV', [StringComparison]::OrdinalIgnoreCase)) { $s = $s.Substring(0, $s.Length - 9) }
            $s.ToUpperInvariant()
        }

        function Get-VramBytes([string]$PnpId) {
            $classKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}'
            $driverProp = Get-PnpDeviceProperty -InstanceId $PnpId -KeyName DEVPKEY_Device_Driver -ErrorAction SilentlyContinue
            $hwIds = @((Get-PnpDeviceProperty -InstanceId $PnpId -KeyName DEVPKEY_Device_HardwareIds -ErrorAction SilentlyContinue).Data)
            $candidates = @()
            if ($driverProp -and $driverProp.Data) {
                # DEVPKEY_Device_Driver is "{class guid}\NNNN": the device's own class subkey.
                $candidates += Join-Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Class' $driverProp.Data
            }
            $candidates += @(Get-ChildItem -LiteralPath $classKey -ErrorAction SilentlyContinue |
                Where-Object { $_.PSChildName -match '^\d{4}$' } | ForEach-Object { $_.PSPath })
            foreach ($key in $candidates) {
                $props = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
                if (-not $props) { continue }
                $mid = [string]$props.MatchingDeviceId
                if (-not $mid) { continue }
                $hit = $false
                foreach ($h in $hwIds) { if ([string]::Equals([string]$h, $mid, [StringComparison]::OrdinalIgnoreCase)) { $hit = $true; break } }
                if (-not $hit) { continue }
                $q = $props.'HardwareInformation.qwMemorySize'
                if ($null -ne $q) {
                    if ($q -is [byte[]]) { return [BitConverter]::ToUInt64($q, 0) }
                    return [UInt64][Int64]$q
                }
                $d = $props.'HardwareInformation.MemorySize'
                if ($null -ne $d) {
                    if ($d -is [byte[]]) { return [UInt64][BitConverter]::ToUInt32($d, 0) }
                    return [UInt64][UInt32]$d
                }
            }
            return [UInt64]0
        }

        $signed = @()
        if ($A.includeDrivers) {
            Send-Progress 20 'Reading GPU drivers'
            $signed = @(Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass='DISPLAY'")
        }

        Send-Progress 40 'Reading partitionable GPUs'
        $gpus = New-Object System.Collections.ArrayList
        foreach ($g in @(Get-VMHostPartitionableGpu)) {
            $path = [string]$g.Name
            $pnp = Convert-InstancePathToPnpId $path
            $dev = Get-PnpDevice -InstanceId $pnp -ErrorAction SilentlyContinue
            $friendly = if ($dev) { [string]$dev.FriendlyName } else { $pnp }
            $drvVersion = ''; $drvDate = $null; $inf = ''; $pkg = ''; $vram = [UInt64]0
            if ($A.includeDrivers) {
                $drv = $signed | Where-Object { [string]::Equals([string]$_.DeviceID, $pnp, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
                if ($drv) {
                    $drvVersion = [string]$drv.DriverVersion
                    if ($drv.DriverDate) { $drvDate = ([DateTime]$drv.DriverDate).ToString('yyyy-MM-dd') }
                    $inf = [string]$drv.InfName
                    if ($inf) {
                        $wd = Get-WindowsDriver -Online -Driver $inf -ErrorAction SilentlyContinue | Select-Object -First 1
                        if ($wd -and $wd.OriginalFileName) { $pkg = Split-Path -Leaf (Split-Path -Parent ([string]$wd.OriginalFileName)) }
                    }
                }
                $vram = Get-VramBytes $pnp
            }
            [void]$gpus.Add([ordered]@{
                instancePath         = $path
                pnpId                = $pnp
                friendlyName         = $friendly
                vramBytes            = U64 $vram
                driverVersion        = $drvVersion
                driverDate           = $drvDate
                infName              = $inf
                driverPackageFolder  = $pkg
                validPartitionCounts = [object[]]@($g.ValidPartitionCounts | ForEach-Object { [int]$_ })
                partitionCount       = [int]$g.PartitionCount
                limits               = [ordered]@{
                    minVram = U64 $g.MinPartitionVRAM;       maxVram = U64 $g.MaxPartitionVRAM;       optimalVram = U64 $g.OptimalPartitionVRAM
                    minEncode = U64 $g.MinPartitionEncode;   maxEncode = U64 $g.MaxPartitionEncode;   optimalEncode = U64 $g.OptimalPartitionEncode
                    minDecode = U64 $g.MinPartitionDecode;   maxDecode = U64 $g.MaxPartitionDecode;   optimalDecode = U64 $g.OptimalPartitionDecode
                    minCompute = U64 $g.MinPartitionCompute; maxCompute = U64 $g.MaxPartitionCompute; optimalCompute = U64 $g.OptimalPartitionCompute
                }
            })
        }

        Send-Progress 80 'Reading virtual switches'
        $switches = @(Get-VMSwitch | ForEach-Object {
            [ordered]@{ id = [string]$_.Id; name = [string]$_.Name; switchType = [string]$_.SwitchType }
        })

        $display = @(Get-PnpDevice -Class Display -PresentOnly -ErrorAction SilentlyContinue).Count

        Send-Progress 88 'Reading display adapters and dedicated GPUs'
        function Get-ClassValue([string]$InstanceId, [string]$Name) {
            $drv = (Get-PnpDeviceProperty -InstanceId $InstanceId -KeyName DEVPKEY_Device_Driver -ErrorAction SilentlyContinue).Data
            if (-not $drv) { return $null }
            $p = Get-ItemProperty -LiteralPath (Join-Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Class' $drv) -ErrorAction SilentlyContinue
            if ($p) { return $p.$Name }
            $null
        }
        $assignedTo = @{}
        foreach ($v in @(Get-VM)) {
            foreach ($d in @(Get-VMAssignableDevice -VM $v -ErrorAction SilentlyContinue)) {
                $assignedTo[([string]$d.LocationPath).ToUpperInvariant()] = $v
            }
        }
        $partitionablePnp = @($gpus | ForEach-Object { $_.pnpId })
        $adapters = New-Object System.Collections.ArrayList
        foreach ($dev in @(Get-PnpDevice -Class Display -PresentOnly -ErrorAction SilentlyContinue)) {
            $iid = ([string]$dev.InstanceId).ToUpperInvariant()
            $loc = @((Get-PnpDeviceProperty -InstanceId $dev.InstanceId -KeyName DEVPKEY_Device_LocationPaths -ErrorAction SilentlyContinue).Data) | Select-Object -First 1
            $ver = (Get-PnpDeviceProperty -InstanceId $dev.InstanceId -KeyName DEVPKEY_Device_DriverVersion -ErrorAction SilentlyContinue).Data
            $vm = if ($loc) { $assignedTo[([string]$loc).ToUpperInvariant()] } else { $null }
            [void]$adapters.Add([ordered]@{
                pnpId                 = $iid
                locationPath          = [string]$loc
                friendlyName          = [string]$dev.FriendlyName
                driverVersion         = [string]$ver
                status                = [string]$dev.Status
                isPartitionable       = ($partitionablePnp -contains $iid)
                isDismounted          = $false
                assignedVmId          = if ($vm) { [string]$vm.Id } else { $null }
                assignedVmName        = if ($vm) { [string]$vm.Name } else { $null }
                vendorSoftwareVersion = [string](Get-ClassValue $dev.InstanceId 'RadeonSoftwareVersion')
                vramBytes             = if ($A.includeDrivers) { U64 (Get-VramBytes $iid) } else { '0' }
            })
        }
        # Dismounted for DDA: no longer display devices on the host.
        foreach ($a in @(Get-VMHostAssignableDevice -ErrorAction SilentlyContinue)) {
            $loc = [string]$a.LocationPath
            $vm = $assignedTo[$loc.ToUpperInvariant()]
            [void]$adapters.Add([ordered]@{
                pnpId                 = (([string]$a.InstanceID) -replace '^PCIP\\', 'PCI\').ToUpperInvariant()
                locationPath          = $loc
                friendlyName          = [string]$a.Name
                driverVersion         = ''
                status                = 'Dismounted'
                isPartitionable       = $false
                isDismounted          = $true
                assignedVmId          = if ($vm) { [string]$vm.Id } else { $null }
                assignedVmName        = if ($vm) { [string]$vm.Name } else { $null }
                vendorSoftwareVersion = ''
                vramBytes             = '0'
            })
        }
        # Devices dedicated to a VM that is running don't appear in Get-VMHostAssignableDevice on every build.
        foreach ($kv in $assignedTo.GetEnumerator()) {
            if (@($adapters | Where-Object { ([string]$_.locationPath).ToUpperInvariant() -eq $kv.Key }).Count -gt 0) { continue }
            $d = @(Get-VMAssignableDevice -VM $kv.Value | Where-Object { ([string]$_.LocationPath).ToUpperInvariant() -eq $kv.Key }) | Select-Object -First 1
            [void]$adapters.Add([ordered]@{
                pnpId = (([string]$d.InstanceID) -replace '^PCIP\\', 'PCI\').ToUpperInvariant(); locationPath = [string]$d.LocationPath
                friendlyName = [string]$d.Name; driverVersion = ''; status = 'Dedicated'; isPartitionable = $false; isDismounted = $true
                assignedVmId = [string]$kv.Value.Id; assignedVmName = [string]$kv.Value.Name; vendorSoftwareVersion = ''; vramBytes = '0'
            })
        }

        $secureBoot = $null
        try { $secureBoot = [bool](Confirm-SecureBootUEFI -ErrorAction Stop) } catch { $secureBoot = $null }
        # Effective in this boot (bcdedit's value takes effect only after a restart).
        $startOptions = [string](Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control' -ErrorAction SilentlyContinue).SystemStartOptions
        $testSigning = $startOptions -match 'TESTSIGNING'

        $script:Result = [ordered]@{
            computerName                     = [string]$env:COMPUTERNAME
            osCaption                        = [string]$os.Caption
            build                            = [int]$os.BuildNumber
            isServerSku                      = ([int]$os.ProductType -ne 1)
            isDomainJoined                   = [bool]$cs.PartOfDomain
            logicalProcessors                = [int]$vmHost.LogicalProcessorCount
            totalMemoryBytes                 = U64 ([UInt64]$os.TotalVisibleMemorySize * 1024)
            freeMemoryBytes                  = U64 ([UInt64]$os.FreePhysicalMemory * 1024)
            displayAdapterCount              = [int]$display
            defaultVmPath                    = [string]$vmHost.VirtualMachinePath
            defaultVhdPath                   = [string]$vmHost.VirtualHardDiskPath
            requireSecureDeviceAssignment    = $secure
            requireSupportedDeviceAssignment = $supported
            gpus                             = [object[]]$gpus.ToArray()
            adapters                         = [object[]]$adapters.ToArray()
            secureBoot                       = $secureBoot
            testSigning                      = [bool]$testSigning
            switches                         = [object[]]$switches
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
