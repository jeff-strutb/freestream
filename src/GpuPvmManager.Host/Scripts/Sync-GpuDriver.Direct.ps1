#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  PowerShell Direct driver copy (fallback for a running VM or a BitLocker-locked guest), and in-guest
  GPU verification.
.DESCRIPTION
  Args:
   mode "sync":   { vmId, credentialBlob, repoFolders: [{name, hostPath}], looseFiles: [path], manifestJson,
                    previousManifestJson?, cancelFile? }
   mode "verify": { vmId, credentialBlob, friendlyName }
   mode "ready":  { vmId, credentialBlob }  Returns the guest's Windows Setup image state.
  credentialBlob = DPAPI (CurrentUser) protected JSON { userName, password }, decrypted here only.
  Repo folders are copied with Copy-Item -ToSession (new versions have new folder names, so nothing is
  locked). Loose files are staged to C:\ProgramData\GpuPvmManager\staging and then replaced; locked files
  are replaced at the next restart with MoveFileEx(MOVEFILE_DELAY_UNTIL_REBOOT).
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
        if ([string]$vm.State -ne 'Running') { Stop-WithCategory 'InvalidArgument' "$($vm.Name) must be running to use PowerShell Direct." }

        $c = (Unprotect-Blob ([string]$A.credentialBlob)) | ConvertFrom-Json
        $sec = ConvertTo-SecureString ([string]$c.password) -AsPlainText -Force
        $cred = New-Object System.Management.Automation.PSCredential([string]$c.userName, $sec)
        $c = $null

        $session = $null
        try {
            Send-Progress 5 'Connecting to the guest'
            $session = New-PSSession -VMId $vm.Id -Credential $cred

            if ([string]$A.mode -eq 'ready') {
                $state = Invoke-Command -Session $session -ScriptBlock {
                    (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Setup\State' -ErrorAction SilentlyContinue).ImageState
                }
                $script:Result = [ordered]@{ imageState = [string]$state }
                return
            }

            if ([string]$A.mode -eq 'verify') {
                $devices = Invoke-Command -Session $session -ScriptBlock {
                    @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue | ForEach-Object {
                        $ver = (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName DEVPKEY_Device_DriverVersion -ErrorAction SilentlyContinue).Data
                        $code = (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName DEVPKEY_Device_ProblemCode -ErrorAction SilentlyContinue).Data
                        [pscustomobject]@{
                            friendlyName  = [string]$_.FriendlyName
                            instanceId    = [string]$_.InstanceId
                            status        = [string]$_.Status
                            problemCode   = if ($null -ne $code) { [int]$code } else { 0 }
                            driverVersion = [string]$ver
                        }
                    })
                }
                # A partitioned GPU runs Microsoft's Virtual Render Driver, so the device's own driver version is Windows's. What
                # came from the host is in the manifest, and dxdiag says whether Direct3D can use it.
                $guest = Invoke-Command -Session $session -ArgumentList ([string]$A.friendlyName) -ScriptBlock {
                    param($name)
                    $version = ''
                    $manifest = 'C:\Windows\System32\HostDriverStore\GpuPvmManager.json'
                    if (Test-Path -LiteralPath $manifest) {
                        try { $version = [string]([IO.File]::ReadAllText($manifest).TrimStart([char]0xFEFF) | ConvertFrom-Json).driverVersion } catch { }
                    }
                    $d3d = 'unknown'
                    $report = Join-Path $env:TEMP 'gpupvm-dxdiag.txt'
                    try {
                        Remove-Item -LiteralPath $report -Force -ErrorAction SilentlyContinue
                        $p = Start-Process -FilePath "$env:SystemRoot\System32\dxdiag.exe" -ArgumentList "/t `"$report`"" -PassThru -ErrorAction Stop
                        if (-not $p.WaitForExit(90000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
                        elseif (Test-Path -LiteralPath $report) {
                            $sections = @([IO.File]::ReadAllText($report) -split 'Card name:')
                            if ($sections.Count -gt 1) {
                                $d3d = 'none'
                                foreach ($s in ($sections | Select-Object -Skip 1)) {
                                    if ($s.TrimStart().StartsWith($name, [StringComparison]::OrdinalIgnoreCase) -and $s -match 'Feature Levels:\s*1[12]_') { $d3d = 'hardware' }
                                }
                            }
                        }
                    } catch { }
                    finally { Remove-Item -LiteralPath $report -Force -ErrorAction SilentlyContinue }
                    [pscustomobject]@{ guestDriverVersion = $version; d3d = $d3d }
                }
                $script:Result = [ordered]@{
                    devices = [object[]]@($devices | ForEach-Object {
                        [ordered]@{ friendlyName = $_.friendlyName; instanceId = $_.instanceId; status = $_.status; problemCode = $_.problemCode; driverVersion = $_.driverVersion }
                    })
                    guestDriverVersion = [string]$guest.guestDriverVersion
                    d3d = [string]$guest.d3d
                }
                return
            }

            if ([string]$A.mode -ne 'sync') { Stop-WithCategory 'InvalidArgument' "Unknown mode '$($A.mode)'." }

            $repoTarget = 'C:\Windows\System32\HostDriverStore\FileRepository'
            $manifestPath = 'C:\Windows\System32\HostDriverStore\GpuPvmManager.json'
            $staging = 'C:\ProgramData\GpuPvmManager\staging'

            $existing = Invoke-Command -Session $session -ArgumentList $repoTarget, $staging, $manifestPath -ScriptBlock {
                param($repoTarget, $staging, $manifestPath)
                New-Item -ItemType Directory -Path $repoTarget -Force | Out-Null
                New-Item -ItemType Directory -Path $staging -Force | Out-Null
                [pscustomobject]@{
                    repos    = @(Get-ChildItem -LiteralPath $repoTarget -Directory -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
                    manifest = if (Test-Path -LiteralPath $manifestPath) { [IO.File]::ReadAllText($manifestPath) } else { $null }
                }
            }
            $prevJson = if ($existing.manifest) { [string]$existing.manifest } elseif ($A.previousManifestJson) { [string]$A.previousManifestJson } else { $null }
            $prev = if ($prevJson) { $prevJson.TrimStart([char]0xFEFF) | ConvertFrom-Json } else { $null }

            $repoNames = @($A.repoFolders | ForEach-Object { [string]$_.name })
            $looseList = @($A.looseFiles | ForEach-Object { [string]$_ })
            $total = [Math]::Max(1, $repoNames.Count + $looseList.Count)
            $done = 0

            foreach ($r in @($A.repoFolders)) {
                Test-Cancel
                $done++
                $name = [string]$r.name
                if (@($existing.repos) -contains $name -and $prev -and @($prev.repoFolders) -contains $name) {
                    continue   # this exact package is already in the guest from an earlier sync
                }
                Send-Progress ([int](10 + 60 * $done / $total)) "Copying $name"
                # File by file, skipping *.log: AMD's kernel driver keeps atikmdag_dce_*.log open in its store folder.
                $src = ([string]$r.hostPath).TrimEnd('\')
                $dstRoot = "$repoTarget\$name"
                $files = @(Get-ChildItem -LiteralPath $src -Recurse -File -Force | Where-Object { $_.Extension -ne '.log' })
                $dirs = @(@($dstRoot) + @($files | ForEach-Object { $dstRoot + $_.DirectoryName.Substring($src.Length) }) | Sort-Object -Unique)
                Invoke-Command -Session $session -ArgumentList (,$dirs) -ScriptBlock {
                    param($d)
                    foreach ($x in $d) { New-Item -ItemType Directory -Path $x -Force | Out-Null }
                }
                foreach ($sf in $files) {
                    Copy-Item -ToSession $session -LiteralPath $sf.FullName -Destination ($dstRoot + $sf.FullName.Substring($src.Length)) -Force
                }
            }

            # Expected size of every repo file, checked in the guest after the copy.
            $expected = New-Object System.Collections.ArrayList
            foreach ($r in @($A.repoFolders)) {
                $src = ([string]$r.hostPath).TrimEnd('\')
                foreach ($sf in @(Get-ChildItem -LiteralPath $src -Recurse -File -Force | Where-Object { $_.Extension -ne '.log' })) {
                    [void]$expected.Add([pscustomobject]@{ path = (Join-Path $repoTarget ([string]$r.name)) + $sf.FullName.Substring($src.Length); length = [long]$sf.Length })
                }
            }

            $pairs = New-Object System.Collections.ArrayList
            $i = 0
            foreach ($f in $looseList) {
                Test-Cancel
                $done++
                $i++
                Send-Progress ([int](10 + 60 * $done / $total)) "Staging $(Split-Path -Leaf $f)"
                $staged = "$staging\{0:D4}_{1}" -f $i, (Split-Path -Leaf $f)
                Copy-Item -ToSession $session -LiteralPath $f -Destination $staged -Force
                $sf = Get-Item -LiteralPath $f -Force
                [void]$pairs.Add([pscustomobject]@{ staged = $staged; target = $f; length = [long]$sf.Length; lastWriteUtc = $sf.LastWriteTimeUtc.Ticks })
            }

            $removeRepos = @()
            $removeLoose = @()
            if ($prev) {
                $removeRepos = @(@($prev.repoFolders) | Where-Object { $_ -and $_ -notmatch '[\\/:]' -and ($repoNames -notcontains $_) })
                $removeLoose = @(@($prev.looseFiles) | Where-Object { $_ -match '^[A-Za-z]:\\Windows\\' -and ($looseList -notcontains $_) })
            }

            Send-Progress 75 'Replacing driver files in the guest'
            $outcome = Invoke-Command -Session $session -ArgumentList @($pairs.ToArray()), $removeRepos, $removeLoose, $repoTarget, $manifestPath, ([string]$A.manifestJson), @($expected.ToArray()) -ScriptBlock {
                param($pairs, $removeRepos, $removeLoose, $repoTarget, $manifestPath, $manifestJson, $expected)
                $ErrorActionPreference = 'Stop'
                Add-Type -Namespace GpuPvm -Name Native -MemberDefinition @'
[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
public static extern bool MoveFileEx(string existing, string replacement, int flags);
'@ -ErrorAction SilentlyContinue
                $MOVEFILE_REPLACE_EXISTING = 0x1
                $MOVEFILE_DELAY_UNTIL_REBOOT = 0x4
                $pending = 0
                $mismatch = @()
                foreach ($p in $pairs) {
                    $dir = Split-Path -Parent $p.target
                    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
                    try {
                        Copy-Item -LiteralPath $p.staged -Destination $p.target -Force
                        Remove-Item -LiteralPath $p.staged -Force
                        $t = Get-Item -LiteralPath $p.target -Force
                        $t.LastWriteTimeUtc = New-Object DateTime([long]$p.lastWriteUtc, [DateTimeKind]::Utc)
                        if ($t.Length -ne $p.length) { $mismatch += $p.target }
                    } catch {
                        if (-not [GpuPvm.Native]::MoveFileEx($p.staged, $p.target, $MOVEFILE_REPLACE_EXISTING -bor $MOVEFILE_DELAY_UNTIL_REBOOT)) {
                            throw "MoveFileEx failed for $($p.target): error $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
                        }
                        $pending++
                    }
                }
                foreach ($r in $removeRepos) {
                    $t = Join-Path $repoTarget $r
                    if (Test-Path -LiteralPath $t) {
                        try { Remove-Item -LiteralPath $t -Recurse -Force }
                        catch {
                            Get-ChildItem -LiteralPath $t -Recurse -File -Force | ForEach-Object {
                                if (-not (Test-Path -LiteralPath $_.FullName)) { return }
                                try { Remove-Item -LiteralPath $_.FullName -Force } catch { [void][GpuPvm.Native]::MoveFileEx($_.FullName, $null, $MOVEFILE_DELAY_UNTIL_REBOOT); $pending++ }
                            }
                        }
                    }
                }
                foreach ($f in $removeLoose) {
                    if (Test-Path -LiteralPath $f) {
                        try { Remove-Item -LiteralPath $f -Force } catch { [void][GpuPvm.Native]::MoveFileEx($f, $null, $MOVEFILE_DELAY_UNTIL_REBOOT); $pending++ }
                    }
                }
                foreach ($e in $expected) {
                    $t = Get-Item -LiteralPath $e.path -Force -ErrorAction SilentlyContinue
                    if (-not $t -or $t.Length -ne $e.length) { $mismatch += $e.path }
                }
                if ($mismatch.Count -eq 0) {
                    [IO.File]::WriteAllText($manifestPath, $manifestJson, (New-Object System.Text.UTF8Encoding($false)))
                }
                [pscustomobject]@{ pendingReboot = $pending; mismatches = @($mismatch) }
            }
            if (@($outcome.mismatches).Count -gt 0) {
                throw ("{0} file(s) don't match the host by size, for example {1}" -f @($outcome.mismatches).Count, @($outcome.mismatches)[0])
            }

            $script:Result = [ordered]@{
                copiedRepoFolders = $repoNames.Count
                copiedLooseFiles  = $looseList.Count
                pendingReboot     = [int]$outcome.pendingReboot
                restartRequired   = $true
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
