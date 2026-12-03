#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Host GPU driver install, following AMD-Driver-on-Windows-Server-2025.md (the proven procedure).
.DESCRIPTION
  Args by action:
   extract:          { packagePath, destination, sevenZipMsi?, pnpId }   7-Zip extract; finds the display, HDMI audio
                     and component INFs for this GPU; reports the workstation-only restriction and atio6axx.dll
   patch:            { infs: [path] }   NTamd64.10.0.1.. -> NTamd64.10.0... keeping encoding and a .bak copy
   suspendBitLocker: {}   before any firmware change (changing Secure Boot with BitLocker on asks for the recovery key)
   enterTestMode:    {}   suspends BitLocker and runs bcdedit /set testsigning on
   leaveTestMode:    {}   bcdedit /set testsigning off
   status:           {}   Secure Boot, test signing configured and in effect, BitLocker
   install:          { displayInf, audioInf?, componentInfs: [path], pnpId }   forced install (UpdateDriverForPlugAndPlay
                     Devices, force flag, exact hardware ID); components with pnputil; checks the GPU reports OK
   finish:           {}   resumes BitLocker, keeps Windows Update off drivers, Server-Media-Foundation on Server
   registerResume:   { exePath, arguments }   runs the app elevated at the next sign-in
   unregisterResume: {}
   restart:          { firmware: bool, delaySeconds? }   shutdown /r [/fw]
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
        $taskName = 'GpuPvmManager-Resume'
        function Get-InfText([string]$Path) {
            $bytes = [IO.File]::ReadAllBytes($Path)
            $enc = if ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) { [Text.Encoding]::Unicode } else { [Text.Encoding]::Default }
            [pscustomobject]@{ Text = $enc.GetString($bytes).TrimStart([char]0xFEFF); Encoding = $enc }
        }
        function Get-TestSigningConfigured {
            $out = & "$env:SystemRoot\System32\bcdedit.exe" /enum '{current}' 2>&1 | Out-String
            [bool]($out -match '(?im)^\s*testsigning\s+Yes')
        }
        function Get-TestSigningEffective {
            [bool]([string](Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control').SystemStartOptions -match 'TESTSIGNING')
        }
        function Get-SecureBoot { try { [bool](Confirm-SecureBootUEFI -ErrorAction Stop) } catch { $null } }
        function Get-BitLockerOn {
            if (-not (Get-Command Get-BitLockerVolume -ErrorAction SilentlyContinue)) { return $false }
            $v = Get-BitLockerVolume -MountPoint $env:SystemDrive -ErrorAction SilentlyContinue
            [bool]($v -and [string]$v.ProtectionStatus -eq 'On')
        }

        switch ([string]$A.action) {
            'extract' {
                $seven = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
                if (-not (Test-Path -LiteralPath $seven)) {
                    if (-not $A.sevenZipMsi) { Stop-WithCategory 'Prerequisite' '7-Zip is needed to extract the driver package.' }
                    Send-Progress 5 'Installing 7-Zip'
                    $p = Start-Process msiexec.exe -ArgumentList "/i `"$($A.sevenZipMsi)`" /qn" -Wait -PassThru
                    if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) { throw "7-Zip install failed ($($p.ExitCode))." }
                }
                $dest = [string]$A.destination
                if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
                New-Item -ItemType Directory -Path $dest -Force | Out-Null
                Send-Progress 15 'Extracting the driver package'
                $out = & $seven x ([string]$A.packagePath) "-o$dest" -y 2>&1
                if ($LASTEXITCODE -ne 0) { throw "7-Zip couldn't extract the package ($LASTEXITCODE): $($out | Select-Object -Last 3)" }

                Send-Progress 80 'Finding the driver files'
                $pnp = [string]$A.pnpId
                $ven = if ($pnp -match 'VEN_([0-9A-F]{4})') { $Matches[1] } else { '' }
                $dev = if ($pnp -match 'DEV_([0-9A-F]{4})') { $Matches[1] } else { '' }
                $display = $null; $audio = $null; $components = @()
                foreach ($inf in @(Get-ChildItem -LiteralPath $dest -Recurse -Filter '*.inf' -File)) {
                    $t = (Get-InfText $inf.FullName).Text
                    $isDisplay = $t -match '(?im)^\s*Class\s*=\s*Display'
                    if (-not $display -and $isDisplay -and $t -match "VEN_$ven&DEV_$dev") { $display = $inf.FullName; continue }
                    if (-not $audio -and $t -match '(?im)^\s*Class\s*=\s*MEDIA' -and $t -match "HDAUDIO\\FUNC_01&VEN_$ven") { $audio = $inf.FullName; continue }
                    if ($inf.Name -match '^(amdogl|amdocl|amdvlk)') { $components += $inf.FullName }
                }
                if (-not $display) { Stop-WithCategory 'DriverNotFound' "The package has no display driver for VEN_$ven&DEV_$dev." }
                $all = @($display) + @($audio | Where-Object { $_ }) + $components
                $restricted = @($all | Where-Object { (Get-InfText $_).Text -match 'NTamd64\.10\.0\.1\.' })
                $hasOgl = [bool](Get-ChildItem -LiteralPath (Split-Path -Parent $display) -Recurse -Filter 'atio6axx.dll' -File -ErrorAction SilentlyContinue | Select-Object -First 1)
                $ver = ''
                if ((Get-InfText $display).Text -match '(?im)^\s*DriverVer\s*=\s*[^,]+,\s*([0-9.]+)') { $ver = $Matches[1] }
                $script:Result = [ordered]@{
                    displayInf = $display; audioInf = $audio; componentInfs = [object[]]$components
                    restrictedInfs = [object[]]$restricted; displayHasOpenGl = $hasOgl; driverVersion = $ver
                }
            }
            'patch' {
                $patched = @()
                foreach ($path in @($A.infs)) {
                    $f = Get-InfText $path
                    if ($f.Text -notmatch 'NTamd64\.10\.0\.1\.') { continue }
                    foreach ($b in ([regex]::Matches($f.Text, 'NTamd64\.10\.0\.1\.\.(\d+)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)) {
                        if ($f.Text -match "NTamd64\.10\.0\.\.\.$b") { throw "Generic decoration for build $b already exists in $path" }
                    }
                    Copy-Item -LiteralPath $path "$path.bak" -Force
                    [IO.File]::WriteAllText($path, ($f.Text -replace 'NTamd64\.10\.0\.1\.\.', 'NTamd64.10.0...'), $f.Encoding)
                    $patched += $path
                }
                $script:Result = [ordered]@{ patched = [object[]]$patched }
            }
            'suspendBitLocker' {
                $was = Get-BitLockerOn
                if ($was) { Suspend-BitLocker -MountPoint $env:SystemDrive -RebootCount 0 | Out-Null }
                $script:Result = [ordered]@{ suspended = $was }
            }
            'enterTestMode' {
                if (Get-SecureBoot) { Stop-WithCategory 'Prerequisite' 'Secure Boot is on. Turn it off in the firmware first.' }
                if (Get-BitLockerOn) { Suspend-BitLocker -MountPoint $env:SystemDrive -RebootCount 0 | Out-Null }
                $out = & "$env:SystemRoot\System32\bcdedit.exe" /set testsigning on 2>&1
                if ($LASTEXITCODE -ne 0) { throw "bcdedit couldn't turn on test signing: $out" }
                $script:Result = [ordered]@{ testSigningConfigured = (Get-TestSigningConfigured) }
            }
            'leaveTestMode' {
                $out = & "$env:SystemRoot\System32\bcdedit.exe" /set testsigning off 2>&1
                if ($LASTEXITCODE -ne 0) { throw "bcdedit couldn't turn off test signing: $out" }
                $script:Result = [ordered]@{ testSigningConfigured = (Get-TestSigningConfigured) }
            }
            'status' {
                $script:Result = [ordered]@{
                    secureBoot = (Get-SecureBoot); testSigningConfigured = (Get-TestSigningConfigured)
                    testSigningEffective = (Get-TestSigningEffective); bitLockerOn = (Get-BitLockerOn)
                }
            }
            'install' {
                if (-not ('GpuPvm.NewDev' -as [type])) {
                    Add-Type -Namespace GpuPvm -Name NewDev -MemberDefinition @'
[DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr hwndParent, string HardwareId, string FullInfPath, uint InstallFlags, out bool bRebootRequired);
'@
                }
                $pnp = [string]$A.pnpId
                $ven = if ($pnp -match 'VEN_([0-9A-F]{4})') { $Matches[1] } else { '' }
                $results = New-Object System.Collections.ArrayList
                $targets = @(@{ Id = $pnp; Inf = [string]$A.displayInf })
                if ($A.audioInf) {
                    $aud = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object { ([string]$_.InstanceId) -like "HDAUDIO\FUNC_01&VEN_$ven*" } | Select-Object -First 1
                    if ($aud) { $targets += @{ Id = [string]$aud.InstanceId; Inf = [string]$A.audioInf } }
                }
                $i = 0
                foreach ($t in $targets) {
                    $i++
                    Send-Progress ([int](10 + 50 * $i / $targets.Count)) "Installing $(Split-Path -Leaf $t.Inf)"
                    $hwid = @((Get-PnpDeviceProperty -InstanceId $t.Id -KeyName DEVPKEY_Device_HardwareIds).Data)[0]
                    $reboot = $false
                    $ok = [GpuPvm.NewDev]::UpdateDriverForPlugAndPlayDevices([IntPtr]::Zero, $hwid, $t.Inf, 1, [ref]$reboot)
                    $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
                    if (-not $ok) { throw "Installing $(Split-Path -Leaf $t.Inf) on $hwid failed (Win32 error $err). See C:\Windows\INF\setupapi.dev.log." }
                    [void]$results.Add([ordered]@{ hardwareId = $hwid; inf = $t.Inf; rebootRequired = $reboot })
                }
                foreach ($c in @($A.componentInfs)) {
                    if (-not $c) { continue }
                    Send-Progress 75 "Installing $(Split-Path -Leaf $c)"
                    $out = & "$env:SystemRoot\System32\pnputil.exe" /add-driver $c /install 2>&1
                    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010 -and $LASTEXITCODE -ne 259) { throw "pnputil failed for $(Split-Path -Leaf $c) ($LASTEXITCODE): $($out | Select-Object -Last 2)" }
                }
                Send-Progress 90 'Checking the GPU'
                $gpu = Get-PnpDevice -InstanceId $pnp
                $ver = (Get-PnpDeviceProperty -InstanceId $pnp -KeyName DEVPKEY_Device_DriverVersion).Data
                $script:Result = [ordered]@{
                    status = [string]$gpu.Status; friendlyName = [string]$gpu.FriendlyName; driverVersion = [string]$ver
                    installs = [object[]]$results.ToArray()
                }
            }
            'finish' {
                if (Get-Command Get-BitLockerVolume -ErrorAction SilentlyContinue) {
                    $v = Get-BitLockerVolume -MountPoint $env:SystemDrive -ErrorAction SilentlyContinue
                    if ($v -and [string]$v.ProtectionStatus -eq 'Off' -and [string]$v.VolumeStatus -ne 'FullyDecrypted') { Resume-BitLocker -MountPoint $env:SystemDrive | Out-Null }
                }
                $k = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
                New-Item -Path $k -Force | Out-Null
                Set-ItemProperty -LiteralPath $k -Name ExcludeWUDriversInQualityUpdate -Value 1 -Type DWord
                $mf = $false
                $os = Get-CimInstance Win32_OperatingSystem
                if ([int]$os.ProductType -ne 1 -and (Get-Command Get-WindowsFeature -ErrorAction SilentlyContinue)) {
                    $f = Get-WindowsFeature -Name Server-Media-Foundation
                    if ($f -and -not $f.Installed) { Install-WindowsFeature -Name Server-Media-Foundation | Out-Null; $mf = $true }
                }
                $script:Result = [ordered]@{ secureBoot = (Get-SecureBoot); testSigningEffective = (Get-TestSigningEffective); mediaFoundationInstalled = $mf }
            }
            'registerResume' {
                $action = New-ScheduledTaskAction -Execute ([string]$A.exePath) -Argument ([string]$A.arguments)
                $trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
                $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
                Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Force | Out-Null
                $script:Result = [ordered]@{ registered = $true }
            }
            'unregisterResume' {
                Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
                $script:Result = [ordered]@{ registered = $false }
            }
            'restart' {
                $delay = if ($A.delaySeconds) { [int]$A.delaySeconds } else { 5 }
                $args2 = @('/r', '/t', [string]$delay)
                if ($A.firmware) { $args2 = @('/r', '/fw', '/t', [string]$delay) }
                $out = & "$env:SystemRoot\System32\shutdown.exe" @args2 2>&1
                if ($LASTEXITCODE -ne 0) { throw "Restarting failed ($LASTEXITCODE): $out" }
                $script:Result = [ordered]@{ restarting = $true }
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
