# Fixtures

**`strutb-s3-partitionable-gpus.json` and `julianpc-events.json` are constructed, not captured.** They were written from the values and message
patterns in the spec (StrutB-S3 instance-path shapes, the R9 normalized maxima, the JulianPC
34508 / 12006 / 12030 sequence). The spec calls for the real StrutB-S3 outputs; replace each file
with a real capture and keep the file names:

| File | Capture on StrutB-S3 (elevated Windows PowerShell 5.1) |
|---|---|
| `strutb-s3-partitionable-gpus.json` | `Get-VMHostPartitionableGpu \| Select-Object Name,ValidPartitionCounts,PartitionCount,*Partition* \| ConvertTo-Json -Depth 4` |
| `julianpc-events.json` | Run `src/GpuPvmManager.Host/Scripts/Get-HyperVEvents.ps1` with `{ "vmName": "JulianPC", "sinceUtc": "<before the failed start>" }` and save the `data.events` array |

If a real capture changes an expected value, the test is what's wrong only when the spec agrees.

## Captured (real responses, 2026-11-04)

| File | Source |
|---|---|
| `amd-7900xtx-download-links.html` | The `<a>` tags pointing at drivers.amd.com on AMD's RX 7900 XTX driver page |
| `nvidia-series.xml` | `lookupValueSearch.aspx?TypeID=2&ParentID=1` |
| `nvidia-products-127.xml` | `lookupValueSearch.aspx?TypeID=3&ParentID=127` (GeForce RTX 40 Series) |
| `nvidia-driver-4090.json` | `AjaxDriverService.php?func=DriverManualLookup&psid=127&pfid=995&osID=57…` |
| `wsl-kernel-branches.json` | `api.github.com/repos/microsoft/WSL2-Linux-Kernel/branches?per_page=100` |
| `grub-ubuntu-26.04.cfg` | `boot/grub/grub.cfg` on ubuntu-26.04.1-live-server-amd64.iso |
| `grub-debian-13.cfg` | `boot/grub/grub.cfg` on debian-13.7.0-amd64-netinst.iso |
| `grub-opensuse-net.cfg` | `EFI/BOOT/grub.cfg` on openSUSE-Tumbleweed-NET-x86_64 Snapshot20261103 |
| `ubuntu-meta-release-lts.txt` | `changelogs.ubuntu.com/meta-release-lts` |
| `ubuntu-26.04-SHA256SUMS` | `releases.ubuntu.com/26.04/SHA256SUMS` |
| `debian-SHA256SUMS` | `cdimage.debian.org/debian-cd/current/amd64/iso-cd/SHA256SUMS` |
| `fedora-releases.json` | `fedoraproject.org/releases.json`, x86_64 Everything and Workstation ISOs only |
| `opensuse-net.sha256` | `openSUSE-Tumbleweed-NET-x86_64-Current.iso.sha256` |
