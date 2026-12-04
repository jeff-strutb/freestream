# GPU-P VM Manager

![The Virtual machines page listing four sample virtual machines, three of them sharing an AMD Radeon RX 7900 XTX by GPU partitioning, one flagged because the host driver was updated](docs/screenshot.png)

*The app started with `--demo`: sample virtual machines on a sample host.*

## Project Overview

FreeStream turns one powerful Windows PC into several gaming computers. It creates virtual machines with Hyper-V,
the virtualization built into Windows, and gives each one a share of the PC's graphics card (GPU partitioning, or
GPU-P), so each can run games. It sets them up with no prompts, checks that they stay set up correctly, and keeps
their graphics drivers in step with the host's.

- Supports both Windows Server and regular Windows as host
- New VM with no prompts: Windows 11, Ubuntu or Debian install unattended from an ISO, get their share of the GPU, and
  come up ready to use. Static IPs are optional.
- Each VM gets a share of the GPU (25%, 50% and so on), and the app tracks how much of the card is committed.
- Every VM is checked against the settings GPU partitioning needs. Anything wrong is flagged with a one-click Fix.
- Supports installing the GPU's driver on Windows Server for cards that try to prevent it (AMD....)
- Host driver updates are handled: it finds and installs the new AMD or NVIDIA driver, including on Windows Server, then
  copies it into every VM that needs it.
- On AMD, Windows guests get AMD's separate OpenGL driver too, so OpenGL games start.
- Dedicated GPUs (DDA) on Windows Server, when a VM should have a whole card to itself.
- Crash safety: an interrupted change is journaled and can be resumed or rolled back.

## Details

An elevated WPF app (Fluent theme via WPF-UI) for a Hyper-V host. It creates GPU-P gaming VMs and maintains them, applying
rules R1–R12 automatically. The spec is the Nov 4, 2026 "GPU-P VM Manager — App Spec".

**Maintainer:** Jeffrey Wilbur, Strut B, LLC\
**Licence:** AGPL-3.0 (see `LICENSE` and `NOTICE`)

What it does beyond the original spec is in `docs/spec-changes.md`: dedicated GPUs (DDA), host GPU driver
updates handled by the app (following `AMD-Driver-on-Windows-Server-2025.md`, with the person turning Secure Boot
off and on in the firmware), Windows 11 and Linux guests created and set up with no prompts, and Remote Codec–style
walkthroughs. On AMD, a Windows guest's driver copy includes AMD's separate OpenGL package, so OpenGL programs start.
A partitioned (GPU-P) Linux guest is taken all the way to a working desktop over SSH: dxgkrnl built for
the guest kernel, the WSL D3D12 libraries and the host driver store copied in, a patched Mesa that renders the whole
desktop (login screen included) on D3D12, Vulkan through Mesa's Dozen driver, and GPU video through VA-API: H.264,
HEVC and AV1 encode and decode on AMD. See **Video on partitioned Linux guests** and **Known gaps** below for what is
and isn't verified.

The app downloads from amd.com, nvidia.com, github.com (Microsoft's WSL and WSL2-Linux-Kernel), 7-zip.org, and each Linux
distribution's own servers (Ubuntu, Debian, Fedora, openSUSE). New virtual machines install Windows or Linux with no prompts.
Intel's site blocks automated downloads; the app takes an Intel package the person downloads.

## Layout

```
GpuPvmManager.sln
├─ src/
│  ├─ GpuPvmManager.App/        WPF + WPF-UI shell, pages, view models, app.manifest (requireAdministrator)
│  ├─ GpuPvmManager.Core/       records, rules, validation, allocation math, event table (no Windows dependency)
│  ├─ GpuPvmManager.Host/       PowerShellRunner, services, journal, credential store
│  │  └─ Scripts/               one embedded .ps1 per operation, JSON out
│  └─ GpuPvmManager.Installer/  WiX v5 MSI
├─ tests/
│  ├─ GpuPvmManager.Core.Tests/ unit tests + fixtures
│  └─ GpuPvmManager.Host.Tests/ script-contract and journal tests; integration tests (GPUPVM_INTEGRATION=1)
├─ build.sh                     macOS/Linux: compile everything and publish the app (no MSI)
└─ build.ps1                    Windows: publish + MSI (-Test also runs the Core unit tests)
```

## Build

Requires the .NET 10 SDK. Every project builds on macOS, Linux and Windows (`EnableWindowsTargeting`), and the
self-contained Windows app publishes from any of them. Only the MSI needs Windows: WiX runs only there.

```bash
./build.sh             # macOS/Linux: build the solution, publish the single file artifacts/publish/GpuPvmManager.exe
```

```powershell
.\build.ps1            # Windows: artifacts\publish\GpuPvmManager.exe and artifacts\msi\GpuPvmManager.msi
.\build.ps1 -Test      # run the Core unit tests first
```

Or in Visual Studio: open `GpuPvmManager.sln`, platform `x64`, start `GpuPvmManager.App`.

`GpuPvmManager.exe --demo` shows sample virtual machines on a sample host, for screenshots. It needs no Hyper-V, runs no
scripts (any action that would reports that it's a demo), and keeps its settings and logs in `%TEMP%\GpuPvmManager-demo`.

## Tests

```powershell
dotnet test tests\GpuPvmManager.Core.Tests
dotnet test tests\GpuPvmManager.Host.Tests          # static script checks + journal; integration tests skip
```

Integration tests run only on a real GPU-P host from an **elevated** console:

| Variable | Effect |
|---|---|
| `GPUPVM_INTEGRATION=1` | enables prerequisite, host inventory, runner-contract and DPAPI tests |
| `GPUPVM_COMPLIANT_VM=<name>` | asserts that VM shows no compliance issues |
| `GPUPVM_TEST_VM=<name>` | an **Off scratch VM with a GPU adapter**: sets 50%, reads it back exactly, restores 100% |

The fixtures in `tests/GpuPvmManager.Core.Tests/Fixtures` are constructed from the spec, not captured;
see the README there for the capture commands.

## Running a script by hand

Every script runs on its own from an elevated Windows PowerShell 5.1 console:

```powershell
'{ "includeDrivers": true }' | Set-Content args.json
powershell.exe -NoProfile -ExecutionPolicy Bypass -File src\GpuPvmManager.Host\Scripts\Get-HostInventory.ps1 -ArgsJson args.json
```

Run by hand, the result is one JSON line `{ ok, data, error }` on stdout; progress lines `##progress|<pct>|<text>` go
to stderr. The app instead passes a `resultFile` in the args and the script writes the same envelope there, so a large
result never blocks on a pipe; it falls back to stdout for the four scripts that don't take one yet (Dismount-Image,
Deploy-WindowsImage, Remove-VmArtifacts, Remove-GpuPartition).

## Data

`%ProgramData%\GpuPvmManager` (Administrators and SYSTEM only): `settings.json`, `journal.json`,
`logs\` (Serilog, 14 days), `vms\<VMId>.json` (driver manifest mirrors), `scripts\<hash>.ps1`,
`runs\` (each script run's args, cancel and result files, deleted when it ends), `downloads\`, `isos\`,
`known-events.json` (optional override of the embedded known-event table).

## Video on partitioned Linux guests

Programs reach the GPU's video through VA-API, as on any Linux desktop, with nothing set. The desktop's patched Mesa
also builds Mesa's VA-API driver, and at boot (when `/dev/dxg` exists) the guest loads `vgem` for a render node and
links libva's `vgem_drv_video.so` to Mesa's D3D12 driver, as WSL does; a udev rule tells GNOME to ignore `vgem`.

On AMD two fixes make it work. The shim (`src/GpuPvmManager.Core/Drivers/amdxc64-guid-shim.c`), which driver sync builds
in the guest and puts in front of `amdxc64.so`, converts the GUIDs AMD's Linux driver lays out in 24 bytes instead of 16,
and loads the C++ runtime that `libamdenc64.so` needs without declaring it. The Mesa patch
(`mesa-26.0.8-d3d12-kms.patch`) works around WSL's D3D12 runtime miscounting HEVC reference lists, keeps HEVC streams
within their SPS, codes AV1 at AMD's size multiples (width ×64, height ×16) with the reference and header values AMD
needs, takes the H.264 level and reference count from VA's sequence buffer, stops a fence leaking per encoded frame
(every encoder used to crash after about 1000 frames), and shares NV12 pictures between GL and VA-API on the render
node.

Measured on a 7900 XTX guest (Ubuntu 26.04, Mesa 26.0.8), 30 1080p frames, raw against raw by frame index:

| Codec | Encode (FFmpeg) | Decode through VA-API |
|---|---|---|
| H.264 | `h264_vaapi` 52.4 dB (libx264 at QP 25: 51.0) | identical to software decode |
| HEVC | `hevc_vaapi` 49.3 dB (libx265 at QP 25: 49.0) | identical to software decode |
| AV1 | `av1_vaapi` 58.2 dB, decoded by dav1d with no warnings | identical to software decode |

Each encoder ran 12,000 frames with open file descriptors flat, and Remote Codec's encoder 3000 frames where it used to
crash at 989. With the NV12 sharing build, Remote Codec's packed 4:4:4 encoded H.264 and HEVC at 1080p and 1440p, its
decoded views at 48–54 dB against its CPU reference. Remote Codec uses VA-API only (H.264 and HEVC). Details and the
evidence for each fix are in `docs/spec-changes.md` and `docs/d3d12-dmabuf-import-root-cause.md`.

A program that drives D3D12 video directly instead of through VA-API must, for AV1 on this driver: pad the encoder heap
to width ×64 and height ×16 (1920×1088 for 1080p); supply the tile partition even in full-frame mode (AMD's driver
segfaults on a null one); mark all 8 DPB entries invalid on a key frame; create reconstructed pictures
`VIDEO_ENCODE_REFERENCE_ONLY | DENY_SHADER_RESOURCE`; and use the transform mode the driver reports per frame type.
Mesa does all of this for VA-API callers.

## Known gaps

Open items that future work should be aware of. Fuller detail, with what has and hasn't been run, is in
`docs/spec-changes.md`.

- **NVIDIA GPU-P video is untested and unshimmed.** The shim is installed only when the guest's driver store contains
  `amdxc64.so`, and no NVIDIA guest was available. The AMD fault is specific to AMD's driver build; an NVIDIA fix, if one
  is needed, would be a separate shim. The NVIDIA code in `LinuxGuestService` is for *dedicated* GPUs (its `.run`
  installer).
- **Debian 13's video fixes are untried.** Its `mesa-25.0.7-d3d12-kms.patch` carries the HEVC and AV1 fixes (they apply
  cleanly to Debian's source) but hasn't been built or run on a Debian guest. It doesn't carry NV12 sharing. Mesa
  25.0.7 has no fence leak, so that fix doesn't apply.
- **VA-API limits.** AV1 refuses widths that aren't a multiple of 64 (1366, 1440, 1680), because Mesa pads surface width
  only to 2. FFmpeg's sequence header in the Matroska `av1C` says 1080 lines while the stream's says 1088 (dav1d follows
  the stream's). A non-conformant HEVC stream from another encoder can still overrun Mesa's decoder, which has no bounds
  check there. Decode was checked only on the streams these encodes produced. An importer of a VA-exported NV12 picture
  must take the row count from the chroma offset divided by the pitch, since d3d12 rounds NV12 rows up to 16.
- **One encode error is unexplained.** A 12,000-frame H.264 run on the fixed driver stopped at frame 2945 with
  `vaEndPicture` "operation failed" (no crash). It didn't recur in 70,000 frames; Remote Codec's capacity probe hit it
  once, on HEVC 3840×2160 with another process encoding.
- **Direct D3D12 video (not VA-API) is only partly verified.** A probe encoded an H.264 IDR frame and AV1 key and inter
  frames, but not H.264 P frames (an earlier failure there was most likely a missing reference-only flag, not re-run),
  a full decodable stream (the caller writes the OBU / SPS-PPS headers), rate control other than CQP, or chains of
  more than one reference. The driver's encode statistics read zero.
- **Vulkan is limited on GPU-P.** Mesa's Dozen driver offers Vulkan 1.2, not conformant, with no tessellation, transform
  feedback or robustness2. Real games and Proton are untested. Full Vulkan needs a dedicated GPU.

## Licence

Copyright (C) 2026 Jeffrey Wilbur. Licensed under the GNU Affero General Public License, version 3: see `LICENSE` for
the full text and `NOTICE` for the terms a copy or network deployment must keep.
