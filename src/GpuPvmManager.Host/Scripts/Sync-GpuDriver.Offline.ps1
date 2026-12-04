#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Offline driver copy into the VM's VHDX (the default path). VM must be Off.
.DESCRIPTION
  Args:
   mode "sync":         { vmId, repoFolders: [{name, hostPath}], looseFiles: [path], manifestJson,
                          previousManifestJson?, cancelFile? }
   mode "remove":       { vmId, previousManifestJson? }   removes only files the app copied
   mode "readManifest": { vmId }                           returns the guest manifest; changes nothing
  Disk = controller 0 location 0. Windows volume = the partition containing Windows\System32\config\SYSTEM.
  A volume that can't be read (BitLocker-locked) fails with category GuestUnreadable so the app can
  offer the PowerShell Direct path. Dismount-VHD always runs in finally, including on cancel.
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
        Assert-VmOff $vm
        $mode = [string]$A.mode

        $drive = Get-VMHardDiskDrive -VM $vm | Where-Object { $_.ControllerNumber -eq 0 -and $_.ControllerLocation -eq 0 } | Select-Object -First 1
        if (-not $drive -or -not $drive.Path) { Stop-WithCategory 'NotFound' "$($vm.Name) has no virtual hard disk at controller 0, location 0." }
        $vhdPath = [string]$drive.Path

        $mounted = $false
        try {
            Send-Progress 5 'Mounting the virtual hard disk'
            # Read-write even for readManifest: the VM is Off, and a drive letter must be assigned to read the volume.
            $vhd = Mount-VHD -Path $vhdPath -Passthru -NoDriveLetter
            $mounted = $true
            $disk = Get-Disk -Number $vhd.DiskNumber
            if ($disk.IsOffline) { Set-Disk -Number $disk.Number -IsOffline $false }
            if ($disk.IsReadOnly) { Set-Disk -Number $disk.Number -IsReadOnly $false }

            Send-Progress 10 'Finding the Windows volume'
            $guest = $null
            $unreadable = $false
            foreach ($part in @(Get-Partition -DiskNumber $disk.Number)) {
                if ([string]$part.GptType -ne '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}' -and [string]$part.Type -ne 'Basic' -and [string]$part.Type -ne 'IFS') { continue }
                if (-not $part.DriveLetter) {
                    try { Add-PartitionAccessPath -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber -AssignDriveLetter } catch { continue }
                    $part = Get-Partition -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber
                }
                if (-not $part.DriveLetter) { continue }
                $root = "$($part.DriveLetter):"
                if (Test-Path -LiteralPath "$root\Windows\System32\config\SYSTEM") { $guest = $root; break }
                $vol = Get-Volume -Partition $part -ErrorAction SilentlyContinue
                if ($vol -and [string]::IsNullOrEmpty([string]$vol.FileSystem) -and $part.Size -gt 10GB) { $unreadable = $true }
                if (Get-Command Get-BitLockerVolume -ErrorAction SilentlyContinue) {
                    $bl = Get-BitLockerVolume -MountPoint $root -ErrorAction SilentlyContinue
                    if ($bl -and [string]$bl.LockStatus -eq 'Locked') { $unreadable = $true }
                }
            }
            if (-not $guest) {
                if ($unreadable) { Stop-WithCategory 'GuestUnreadable' "The Windows volume in $($vm.Name) can't be read (BitLocker may have locked it)." }
                if ($mode -eq 'readManifest') { $script:Result = [ordered]@{ windowsFound = $false; manifestJson = $null; guestRepoFolders = [object[]]@() }; return }
                Stop-WithCategory 'GuestUnreadable' "No Windows installation was found in $vhdPath."
            }

            $hostDriverStore = "$guest\Windows\System32\HostDriverStore"
            $repoTarget = "$hostDriverStore\FileRepository"
            $manifestPath = "$hostDriverStore\GpuPvmManager.json"

            function Get-GuestPath([string]$HostPath) {
                # C:\Windows\System32\x.dll -> <guest>:\Windows\System32\x.dll
                $guest + $HostPath.Substring(2)
            }
            function Read-Manifest {
                if (Test-Path -LiteralPath $manifestPath) { return (Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8) }
                if ($A.previousManifestJson) { return [string]$A.previousManifestJson }
                return $null
            }
            function Remove-Listed($Prev, $KeepRepos, $KeepLoose) {
                $removed = 0
                foreach ($r in @($Prev.repoFolders)) {
                    if (-not $r -or $r -match '[\\/:]' -or $r -eq '.' -or $r -eq '..') { continue }
                    if ($KeepRepos -contains $r) { continue }
                    $t = Join-Path $repoTarget $r
                    if (Test-Path -LiteralPath $t) { Remove-Item -LiteralPath $t -Recurse -Force; $removed++ }
                }
                foreach ($f in @($Prev.looseFiles)) {
                    if (-not $f -or $f -notmatch '^[A-Za-z]:\\Windows\\') { continue }
                    if ($KeepLoose -contains $f) { continue }
                    $t = Get-GuestPath $f
                    if (Test-Path -LiteralPath $t) { Remove-Item -LiteralPath $t -Force; $removed++ }
                }
                $removed
            }
            function Copy-WithTakeOwn([string]$Src, [string]$Dst) {
                $dir = Split-Path -Parent $Dst
                if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
                try {
                    Copy-Item -LiteralPath $Src -Destination $Dst -Force
                } catch {
                    $denied = ($_.Exception -is [System.UnauthorizedAccessException]) -or ([string]$_.CategoryInfo.Category -eq 'PermissionDenied')
                    if (-not $denied) { throw }
                    # Existing guest file owned by TrustedInstaller: take ownership offline, then copy.
                    & "$env:SystemRoot\System32\takeown.exe" /f $Dst /a 2>&1 | Out-Null
                    & "$env:SystemRoot\System32\icacls.exe" $Dst /grant '*S-1-5-32-544:F' 2>&1 | Out-Null
                    Copy-Item -LiteralPath $Src -Destination $Dst -Force
                }
            }

            switch ($mode) {
                'readManifest' {
                    $json = $null
                    # ReadAllText, not Get-Content: Windows PowerShell attaches PSPath, PSDrive and PSProvider to the string Get-Content
                    # returns, and ConvertTo-Json -Depth 12 then walks the provider object graph without finishing (the hang on this read).
                    if (Test-Path -LiteralPath $manifestPath) { $json = [IO.File]::ReadAllText($manifestPath, (New-Object System.Text.UTF8Encoding($false))) }
                    # Package folders already in the guest (a VM synced by the original scripts has these but no manifest).
                    $present = @(Get-ChildItem -LiteralPath $repoTarget -Directory -ErrorAction SilentlyContinue | ForEach-Object { [string]$_.Name })
                    $script:Result = [ordered]@{ windowsFound = $true; manifestJson = $json; guestRepoFolders = [object[]]$present }
                }
                'remove' {
                    $prevJson = Read-Manifest
                    $removed = 0
                    if ($prevJson) { $removed = Remove-Listed ($prevJson | ConvertFrom-Json) @() @() }
                    if (Test-Path -LiteralPath $manifestPath) { Remove-Item -LiteralPath $manifestPath -Force }
                    $script:Result = [ordered]@{ removed = $removed }
                }
                'sync' {
                    $repoNames = @($A.repoFolders | ForEach-Object { [string]$_.name })
                    $looseList = @($A.looseFiles | ForEach-Object { [string]$_ })
                    New-Item -ItemType Directory -Path $repoTarget -Force | Out-Null

                    $total = [Math]::Max(1, $repoNames.Count + $looseList.Count)
                    $done = 0
                    foreach ($r in @($A.repoFolders)) {
                        Test-Cancel
                        $done++
                        Send-Progress ([int](15 + 60 * $done / $total)) "Copying $($r.name)"
                        $dst = Join-Path $repoTarget ([string]$r.name)
                        $rc = & "$env:SystemRoot\System32\robocopy.exe" ([string]$r.hostPath) $dst /E /COPY:DAT /DCOPY:T /XF *.log /R:1 /W:1 /NP /NFL /NDL /NJH /NJS 2>&1
                        if ($LASTEXITCODE -ge 8) { throw "robocopy failed copying $($r.name) (exit $LASTEXITCODE): $rc" }
                    }
                    foreach ($f in $looseList) {
                        Test-Cancel
                        $done++
                        Send-Progress ([int](15 + 60 * $done / $total)) "Copying $(Split-Path -Leaf $f)"
                        Copy-WithTakeOwn $f (Get-GuestPath $f)
                    }

                    Test-Cancel
                    Send-Progress 78 'Removing files from the previous driver'
                    $prevJson = Read-Manifest
                    $removed = 0
                    if ($prevJson) { $removed = Remove-Listed ($prevJson | ConvertFrom-Json) $repoNames $looseList }

                    Send-Progress 85 'Verifying copied files'
                    $mismatches = New-Object System.Collections.ArrayList
                    foreach ($r in @($A.repoFolders)) {
                        $src = [string]$r.hostPath
                        $dst = Join-Path $repoTarget ([string]$r.name)
                        # AMD's kernel driver keeps atikmdag_dce_*.log open in its store folder; logs aren't copied or checked.
                        foreach ($sf in @(Get-ChildItem -LiteralPath $src -Recurse -File -Force | Where-Object { $_.Extension -ne '.log' })) {
                            $rel = $sf.FullName.Substring($src.TrimEnd('\').Length)
                            $df = Get-Item -LiteralPath ($dst + $rel) -Force -ErrorAction SilentlyContinue
                            if (-not $df -or $df.Length -ne $sf.Length -or $df.LastWriteTimeUtc -ne $sf.LastWriteTimeUtc) { [void]$mismatches.Add($sf.FullName) }
                        }
                    }
                    foreach ($f in $looseList) {
                        $sf = Get-Item -LiteralPath $f -Force
                        $df = Get-Item -LiteralPath (Get-GuestPath $f) -Force -ErrorAction SilentlyContinue
                        if (-not $df -or $df.Length -ne $sf.Length -or $df.LastWriteTimeUtc -ne $sf.LastWriteTimeUtc) { [void]$mismatches.Add($f) }
                    }
                    if ($mismatches.Count -gt 0) {
                        throw ("{0} copied file(s) don't match the host by size and last-write time, for example {1}" -f $mismatches.Count, $mismatches[0])
                    }

                    Send-Progress 95 'Writing the manifest'
                    [IO.File]::WriteAllText($manifestPath, [string]$A.manifestJson, (New-Object System.Text.UTF8Encoding($false)))
                    $script:Result = [ordered]@{ copiedRepoFolders = $repoNames.Count; copiedLooseFiles = $looseList.Count; removed = $removed; verified = $true }
                }
                default { Stop-WithCategory 'InvalidArgument' "Unknown mode '$mode'." }
            }
        }
        finally {
            if ($mounted) {
                try { Dismount-VHD -Path $vhdPath } catch { [Console]::Error.WriteLine("Dismount-VHD failed: $($_.Exception.Message)") }
            }
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
