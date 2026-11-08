# GPU-P VM Manager

An elevated WPF app (Fluent theme via WPF-UI) for a Hyper-V host. It creates GPU-P gaming VMs and maintains them, applying
rules R1–R12 automatically. The spec is the Nov 4, 2026 "GPU-P VM Manager — App Spec".

What it does beyond the original spec is in `docs/spec-changes.md`: dedicated GPUs (DDA), host GPU driver
updates handled by the app (following `AMD-Driver-on-Windows-Server-2025.md`, with the person turning Secure Boot
off and on in the firmware), Windows 11 and Linux guests created and set up with no prompts, and Remote Codec–style
walkthroughs. A partitioned (GPU-P) Linux guest is taken all the way to a working desktop over SSH: dxgkrnl built for
the guest kernel, the WSL D3D12 libraries and the host driver store copied in, a patched Mesa that renders the whole
desktop (login screen included) on D3D12, Vulkan through Mesa's Dozen driver, and — on AMD — a shim
(`src/GpuPvmManager.Core/Drivers/amdxc64-guid-shim.c`) that fixes two bugs in AMD's Linux driver so D3D12 video works:
the video device and command queues come up and H.264 encodes. See **Known gaps** below for what is and isn't verified.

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

Output is one JSON line `{ ok, data, error }` on stdout; progress lines `##progress|<pct>|<text>` on stderr.

## Data

`%ProgramData%\GpuPvmManager` (Administrators and SYSTEM only): `settings.json`, `journal.json`,
`logs\` (Serilog, 14 days), `vms\<VMId>.json` (driver manifest mirrors), `scripts\<hash>.ps1`,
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
- **H.264 is the only encode codec that works here; HEVC and AV1 do not.** Through the shim, H.264 encodes a real frame
  end to end. HEVC Main is reported unsupported by AMD's own encoder config query, so its encoder can't be created. AV1
  is advertised (coarse codec check and config query say supported) and `CreateVideoEncoder` succeeds, but
  `CreateVideoEncoderHeap` fails with E_INVALIDARG at AV1 levels 4.0 and 4.2 — a heap descriptor identical in shape to
  the H.264 one that works — so no AV1 frame can be encoded. The API that would report a driver-blessed level
  (`VIDEO_ENCODER_SUPPORT1`, feature 47) returns E_INVALIDARG for both H.264 and AV1 on this runtime, so it isn't
  available to resolve this. Both HEVC and AV1 are driver/runtime limits on this GPU-P/WSL stack, not the shim (encoder
  and heap creation don't go through its converted path). **Remote Codec should use H.264 on these guests.** Decode
  capability is reported and the decoder object creates, but no frame has been decoded. Remote Codec's own codec
  negotiation lives in a separate repo and has not been checked against this.
- **The shim does not suppress the broken codecs, so a client can still try AV1 and fail.** FreeStream has no code that
  "enables" a codec: the shim (`amdxc64-guid-shim.c`) only translates the driver's GUID layout and passes every other
  capability query through untouched, so whatever AMD's driver advertises — including AV1 encode — reaches the runtime
  and any client. A client that auto-selects by advertised capability (rather than by what actually encodes) could pick
  AV1, create the encoder, and only fail at `CreateVideoEncoderHeap`. HEVC is safer because the driver's own config query
  already reports it unsupported. Making FreeStream actively prevent AV1 would mean turning the shim into a codec filter
  that masks AV1 encode out of the capability reports — a change not yet made: it is an architectural step (the shim stops
  being a faithful translator) and needs a guest to identify the exact capability field and confirm it does not also
  suppress H.264, so it should be implemented and verified on hardware, not blind. For now the guidance stands: clients
  (Remote Codec) must select H.264 themselves.
- **A shim build failure currently fails driver sync.** The shim is compiled in the guest inside the same `set -e`
  command as the driver copy, so if `gcc` is missing or the shim does not compile, the whole driver-sync step fails
  (unlike the Vulkan and desktop builds, which are allowed to fail with only a reported problem). Making it non-fatal is
  a deliberate behaviour change left for a decision.
