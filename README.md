# GPU-P VM Manager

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
desktop (login screen included) on D3D12, Vulkan through Mesa's Dozen driver, and — on AMD — a shim
(`src/GpuPvmManager.Core/Drivers/amdxc64-guid-shim.c`) that fixes two bugs in AMD's Linux driver so D3D12 video works:
the video device and command queues come up, and H.264 and AV1 encode. See **Known gaps** below for what is and isn't verified.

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

## Known gaps

Open items that future work should be aware of. Fuller detail, with what has and hasn't been run, is in
`docs/spec-changes.md`.

- **NVIDIA GPU-P video is untested and unshimmed.** The AMD video shim is installed only when the guest's driver store
  contains `amdxc64.so` (`LinuxGuestPlan.InstallAmdGuidShim`), so an NVIDIA GPU-P Linux guest gets no shim. Whether
  NVIDIA's partitioned Linux driver exposes D3D12 video correctly, or hits a similar fault, has not been tested — no
  NVIDIA guest was available. The root cause on AMD (a `GUID` whose first field is 8 bytes on Linux rather than 4, plus
  `libamdenc64.so` not declaring its libstdc++ dependency) is specific to AMD's driver build; if NVIDIA turns out to need
  a fix it would be a separate shim, keyed on a different library and possibly a different layout, not this one. The
  NVIDIA code in `LinuxGuestService` is for *dedicated* GPUs (its `.run` installer), a different path from GPU-P.
- **The AMD video shim is proven by hand, not yet through the app's own run.** Driver sync (New VM GPU setup, and a
  manual re-sync or Fix) builds and installs the shim, and the same install command was run by hand on an AMD 7900 XTX
  guest where D3D12 video came up and a 1080p H.264 frame encoded. FreeStream's own New VM path installing it has not
  been executed end to end.
- **H.264 and AV1 encode work; HEVC does not.** Through the shim, H.264 encodes a real frame, and AV1 encodes real key
  frames and inter frames on the GPU (an inter frame of a shifted picture came out at 0.5% of the same picture as a key
  frame, so prediction from the reference works). HEVC Main is reported unsupported by AMD's own encoder config query,
  so its encoder can't be created — a driver limit on this GPU-P/WSL stack, not the shim. Not verified: a full decodable
  AV1 or H.264 stream (the D3D12 encoder writes only the compressed frame data; the caller writes the OBU / SPS-PPS
  headers), rate-control modes other than CQP, and chains of more than one reference. Decode capability is reported and
  the decoder object creates, but no frame has been decoded.
- **AV1 callers (Remote Codec) must meet five requirements, or AV1 fails or crashes on this driver.** These were found
  on a 7900 XTX guest by matching FFmpeg's D3D12VA AV1 encoder and reading the runtime's own error strings:
  1. Encoder heap dimensions must meet the driver's AV1 resolution multiples, width ×64 and height ×16 (reported by
     its output-resolution caps): `CreateVideoEncoderHeap` rejects 1920×1080 with E_INVALIDARG and accepts 1920×1088,
     so pad 1080p to 1088.
  2. Supply the AV1 tile partition (`FrameSubregionsLayoutData.pTilesPartition_AV1`) even in full-frame mode — one tile,
     sized in 64×64 superblocks. AMD's driver reads it unconditionally and segfaults on a null pointer.
  3. On a key frame, mark all 8 DPB entries invalid (`ReconstructedPictureResourceIndex = 0xFF`); the runtime refuses a
     key frame that appears to use references.
  4. Reconstructed pictures must be created with `VIDEO_ENCODE_REFERENCE_ONLY | DENY_SHADER_RESOURCE`; the runtime
     requires reference-only, and reference-only requires deny-shader-resource.
  5. Use the transform mode the driver reports per frame type: LARGEST for key frames, SELECT for inter frames.
  Level 5.2 (FFmpeg's default) was used; lower levels weren't re-tested at 1088. FreeStream itself doesn't drive
  encoding, so these belong to the caller; Remote Codec's own codec negotiation lives in a separate repo and hasn't been
  checked against them. The earlier H.264 P-frame failure was most likely requirement 4 (a plain reconstructed picture),
  but it hasn't been re-run.
- **VA-API: H.264, HEVC and AV1 encode and decode work.** Measured raw frame against raw
  frame by index (30 1080p frames, nothing set): `h264_vaapi` averages 52.4 dB PSNR against the source (libx264 at QP 25:
  51.0), and `hevc_vaapi` 49.3 dB (libx265 at QP 25: 49.0), the latter once the Mesa patch works around a bug in WSL's
  D3D12 runtime that miscounts HEVC reference lists. VA-API decode is bit-identical to software decode on every frame
  (libx264, `h264_vaapi`, libx265, `hevc_vaapi` and `av1_vaapi` streams, 30 frames each) once the GPU-P shim rewrites
  the decode profile GUID in AMD's 24-byte form where the driver looks it up; before that the driver never recognised
  the codec and returned all-zero frames. `hevc_vaapi` streams also conform now: Mesa used to hand the driver a picture
  the VA frontend was about to evict, so every slice kept 2 earlier pictures while the SPS allowed 1, and decoders ran
  past their reference maps. Not covered: a non-conformant HEVC stream from another encoder can still overrun Mesa's
  decoder, which has no bounds check there; and Debian 13's Mesa 25.0.7 patch carries the same video fixes (they apply
  cleanly to Debian's source) but hasn't been built or run on a Debian guest. `av1_vaapi` averages
  58.2 dB (57.9–60.8 per frame, decoded by dav1d with no warnings) once the Mesa patch fixes three things: it codes the
  surface's allocated 1088 lines (AMD takes AV1 sizes only in multiples of 64 × 16) and writes 1080 as the render size;
  it hands the driver the lowest equivalent `primary_ref_frame`, because AMD's driver files the reference under that
  index but predicts only from index 0, so FFmpeg's `primary_ref_frame` 1 left every second frame without a reference;
  and it writes `ref_frame_idx` and `primary_ref_frame` into the frame header from the values the frame was encoded
  with, because AMD reports zeros for the first and nothing for the second. Not covered: widths that are not a multiple
  of 64 (1366, 1440, 1680) are still refused, because Mesa pads surface width only to 2; and FFmpeg's own sequence header in the Matroska `av1C` still says 1080 lines
  while the stream's in-band header says 1088 (dav1d follows the in-band one). Details in `docs/spec-changes.md`. Most programs reach video hardware on Linux through
  VA-API, not D3D12, so the desktop's patched Mesa build also builds Mesa's VA-API driver, and at boot (when `/dev/dxg`
  exists) the guest loads `vgem` for a render node and links libva's `vgem_drv_video.so` to that driver, as WSL does. On
  a 7900 XTX guest, with the setup script run by hand (not yet through New VM), plain `vainfo` on `/dev/dri/renderD128`
  with nothing set reports Mesa's D3D12 driver on the GPU with H.264, HEVC and AV1 encode and decode, and the login
  screen still comes up after a reboot (GNOME is told by a udev rule to ignore `vgem`). `vainfo` listing a profile does
  not mean it works: see the encode and decode results above. Decode was checked only on the streams these
  encodes produced. Long encodes no longer crash. Mesa 26.0.8's D3D12 encoder left one fence open per frame, and the
  eventfd it holds with it, so every VA-API encoder (FFmpeg, Remote Codec) segfaulted after about 1000 frames, when the
  process reached 1024 open files. The patch releases the fence as Mesa 26.2.4 does, and fails the frame instead of
  crashing if a fence can't be made. Measured on the 7900 XTX guest: `h264_vaapi`, `hevc_vaapi` and `av1_vaapi` each
  encoded 12,000 1080p frames with the eventfd count flat at 38–41, and their output is byte-identical to the unfixed
  driver's. Remote Codec's own encoder wrote 3000 frames where it used to crash at 989. The setup script rebuilds Mesa
  when the patch changes. Installed that way, the fixed driver passed the same 12,000-frame and 3000-frame runs.
  One earlier 12,000-frame H.264 run stopped at frame 2945 with an encode error (not a crash); it is
  unexplained and didn't recur in 70,000 frames. Debian 13's Mesa 25.0.7 encoder has no such leak. Details in
  `docs/spec-changes.md`.
- **GL and VA-API share NV12 pictures on the render node.** Before, no buffer from GBM or VA could be handed between
  APIs or processes on a GPU-P guest: on the vgem render node the KMS patch swapped the D3D12 shared heap for a KMS dumb
  buffer, which a render node can't create, so exports returned nothing and imports had nothing to open. Now, on a
  render node only, shared resources keep their D3D12 shared heap and export a D3D12 shared handle as the dmabuf fd,
  with each plane's real pitch and offset. EGL imports a plane of it on its own, and VA imports it as one NV12
  object. The compositor's card-node path is unchanged. GBM has no NV12 on any driver, so VA allocates the picture
  and exports it; EGL draws into its planes and VA encodes the same surface. That is how Remote Codec's packed 4:4:4
  works on these guests. On the 7900 XTX guest (.25), with the build loaded through `LD_LIBRARY_PATH`, GL drew a
  pattern that VA read back exactly. Remote Codec's 4:4:4 sessions encoded H.264 and HEVC at 1080p and 1440p, and
  the decoded views matched its CPU reference at 48-54 dB. Two related fixes: a refused import of the wrong height
  now returns an error instead of crashing, and exported fds report `DRM_FORMAT_MOD_INVALID` instead of all-ones,
  which EGL refused. An importer still has to take the row count from the chroma offset divided by the pitch, since
  d3d12 rounds NV12 rows up to 16. Not yet run: the build installed system-wide (`/opt/mesa-gpupvm`) and a live
  Remote Codec host session on it, or a Wayland client in a desktop session. Details in
  `docs/d3d12-dmabuf-import-root-cause.md`.
- **AMD's OpenGL copy into Windows guests is covered by unit tests only.** AMD can ship its OpenGL driver
  (`atio6axx.dll`) in a separate `amdogl` package; driver sync now copies that and AMD's other component packages
  (OpenCL, Vulkan) into Windows guests, refuses an AMD driver with no OpenGL driver in it, and shows existing guests
  synced without it as "No OpenGL driver" with a Fix. No run on a guest is recorded here.
- **A shim build failure currently fails driver sync.** The shim is compiled in the guest inside the same `set -e`
  command as the driver copy, so if `gcc` is missing or the shim does not compile, the whole driver-sync step fails
  (unlike the Vulkan and desktop builds, which are allowed to fail with only a reported problem). Making it non-fatal is
  a deliberate behaviour change left for a decision.

## Licence

Copyright (C) 2026 Jeffrey Wilbur. Licensed under the GNU Affero General Public License, version 3: see `LICENSE` for
the full text and `NOTICE` for the terms a copy or network deployment must keep.
