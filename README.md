# GPU-P VM Manager

An elevated WPF app (Fluent theme via WPF-UI) for a Hyper-V host. It creates GPU-P gaming VMs and maintains them, applying
rules R1–R12 automatically. The spec is the Nov 4, 2026 "GPU-P VM Manager — App Spec".

What it does beyond the original spec is in `docs/spec-changes.md`: dedicated GPUs (DDA), host GPU driver
updates handled by the app (following `AMD-Driver-on-Windows-Server-2025.md`, with the person turning Secure Boot
off and on in the firmware), Linux guests over SSH, and Remote Codec–style walkthroughs.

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
