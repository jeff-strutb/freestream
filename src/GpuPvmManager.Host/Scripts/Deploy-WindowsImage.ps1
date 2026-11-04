#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Create-VM run step 2 (Disk). Manual: New-VHD only. Automatic: New-VHD, partition GPT
  (EFI FAT32 260 MB, MSR 16 MB, Windows NTFS), Expand-WindowsImage, bcdboot, Panther\unattend.xml
  and SetupComplete.cmd.
.DESCRIPTION
  Args: { mode: "manual"|"auto", vhdxPath, sizeBytes, isoPath?, imageIndex?, unattendBlob?, cancelFile? }
  unattendBlob is the unattend XML protected with DPAPI (CurrentUser); the password exists only there.
  The VHDX and ISO are always dismounted in finally, including on cancel.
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
        $vhdx = [string]$A.vhdxPath
        if (Test-Path -LiteralPath $vhdx) { Stop-WithCategory 'InvalidArgument' "$vhdx already exists." }
        $parent = Split-Path -Parent $vhdx
        if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }

        Send-Progress 2 'Creating the virtual hard disk'
        New-VHD -Path $vhdx -SizeBytes ([UInt64]::Parse([string]$A.sizeBytes)) -Dynamic | Out-Null

        if ([string]$A.mode -eq 'manual') {
            $script:Result = [ordered]@{ vhdxPath = $vhdx; deployed = $false }
            return
        }

        $iso = [string]$A.isoPath
        $isoMounted = $false
        $vhdMounted = $false
        $GptBasic = '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'
        $GptEsp   = '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
        $GptMsr   = '{e3c9e316-0b5c-4db8-817d-f92df00215ae}'
        try {
            Test-Cancel
            Send-Progress 5 'Mounting the ISO'
            $img = Mount-DiskImage -ImagePath $iso -StorageType ISO -PassThru
            $isoMounted = $true
            $isoVol = $img | Get-Volume | Select-Object -First 1
            if (-not $isoVol -or -not $isoVol.DriveLetter) { throw 'The ISO mounted without a drive letter.' }
            $wim = "$($isoVol.DriveLetter):\sources\install.wim"
            if (-not (Test-Path -LiteralPath $wim)) { $wim = "$($isoVol.DriveLetter):\sources\install.esd" }
            if (-not (Test-Path -LiteralPath $wim)) { Stop-WithCategory 'NotFound' 'The ISO has no sources\install.wim or sources\install.esd.' }

            Test-Cancel
            Send-Progress 8 'Partitioning the virtual hard disk'
            $vhd = Mount-VHD -Path $vhdx -Passthru -NoDriveLetter
            $vhdMounted = $true
            $disk = Get-Disk -Number $vhd.DiskNumber
            if ($disk.IsOffline) { Set-Disk -Number $disk.Number -IsOffline $false }
            if ($disk.IsReadOnly) { Set-Disk -Number $disk.Number -IsReadOnly $false }
            Initialize-Disk -Number $disk.Number -PartitionStyle GPT

            # The ESP is created as basic data so it can take a drive letter and be formatted, then
            # retyped to ESP after bcdboot. Initialize-Disk may already have made an MSR; keep it if so.
            $efi = New-Partition -DiskNumber $disk.Number -Size 260MB -GptType $GptBasic -AssignDriveLetter
            Format-Volume -Partition $efi -FileSystem FAT32 -NewFileSystemLabel 'System' -Confirm:$false -Force | Out-Null
            $hasMsr = @(Get-Partition -DiskNumber $disk.Number | Where-Object { [string]$_.GptType -eq $GptMsr }).Count -gt 0
            if (-not $hasMsr) { New-Partition -DiskNumber $disk.Number -Size 16MB -GptType $GptMsr | Out-Null }
            $win = New-Partition -DiskNumber $disk.Number -UseMaximumSize -GptType $GptBasic -AssignDriveLetter
            Format-Volume -Partition $win -FileSystem NTFS -NewFileSystemLabel 'Windows' -Confirm:$false -Force | Out-Null

            $efi = Get-Partition -DiskNumber $disk.Number -PartitionNumber $efi.PartitionNumber
            $win = Get-Partition -DiskNumber $disk.Number -PartitionNumber $win.PartitionNumber
            if (-not $efi.DriveLetter -or -not $win.DriveLetter) { throw 'The new partitions did not get drive letters.' }
            $S = "$($efi.DriveLetter):"
            $W = "$($win.DriveLetter):"

            Test-Cancel
            Send-Progress 12 'Applying Windows (this takes several minutes)'
            Expand-WindowsImage -ImagePath $wim -Index ([int]$A.imageIndex) -ApplyPath "$W\" | Out-Null

            Test-Cancel
            Send-Progress 80 'Writing boot files'
            $bcd = & "$env:SystemRoot\System32\bcdboot.exe" "$W\Windows" /s $S /f UEFI 2>&1
            if ($LASTEXITCODE -ne 0) { throw "bcdboot failed ($LASTEXITCODE): $bcd" }

            Send-Progress 88 'Writing the answer file'
            $panther = "$W\Windows\Panther"
            New-Item -ItemType Directory -Path $panther -Force | Out-Null
            $xml = Unprotect-Blob ([string]$A.unattendBlob)
            [IO.File]::WriteAllText("$panther\unattend.xml", $xml, (New-Object System.Text.UTF8Encoding($false)))
            $xml = $null
            $scripts = "$W\Windows\Setup\Scripts"
            New-Item -ItemType Directory -Path $scripts -Force | Out-Null
            [IO.File]::WriteAllText("$scripts\SetupComplete.cmd", [string]$A.setupCompleteCmd, (New-Object System.Text.ASCIIEncoding))

            Send-Progress 94 'Finishing the EFI system partition'
            Remove-PartitionAccessPath -DiskNumber $disk.Number -PartitionNumber $efi.PartitionNumber -AccessPath "$S\"
            Set-Partition -DiskNumber $disk.Number -PartitionNumber $efi.PartitionNumber -GptType $GptEsp

            $script:Result = [ordered]@{ vhdxPath = $vhdx; deployed = $true; imageFile = (Split-Path -Leaf $wim) }
        }
        finally {
            if ($vhdMounted) { try { Dismount-VHD -Path $vhdx } catch { [Console]::Error.WriteLine("Dismount-VHD failed: $($_.Exception.Message)") } }
            if ($isoMounted) { try { Dismount-DiskImage -ImagePath $iso | Out-Null } catch { [Console]::Error.WriteLine("Dismount-DiskImage failed: $($_.Exception.Message)") } }
        }
    } | Out-Null
    Write-Envelope $true $script:Result $null
}
catch {
    Write-Envelope $false $null (ConvertTo-ErrorObject $_)
    $exitCode = 1
}
exit $exitCode
