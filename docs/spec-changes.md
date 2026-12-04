# Changes to the Nov 4, 2026 spec

Changes Jeff approved after the original "GPU-P VM Manager — App Spec". They supersede the spec where they differ.

## UI framework: WPF + Fluent instead of WinUI 3 (2026-11-04)

The WinUI 3 XAML compiler only runs on Windows (it reads types through the Windows COM metadata dispenser;
.NET throws PlatformNotSupportedException for that on macOS). To build on the Mac, the app layer is WPF with the
WPF-UI Fluent library: Mica window, NavigationView, card-based settings pages, InfoBar, ContentDialog, NumberBox,
theme following the system. Core, Host and the scripts are unchanged. The MSI (WiX) is still built on Windows.

## R13: integration services (2026-11-04)

| # | Rule | Detail |
|---|---|---|
| R13 | Integration services | Turn off Time Synchronization, Data Exchange (Key-Value Pair Exchange), Backup (VSS) and Guest Service Interface. Shutdown and Heartbeat stay on: Shutdown is how Apply shuts the VM down gracefully before a change, and Heartbeat is how the PowerShell Direct fallback knows the guest has booted. Services are matched by GUID, so a non-English host works. |

- Create virtual machine, run step 6 becomes: turn off the R13 services (it no longer turns on Guest Service
  Interface; the PowerShell Direct driver copy uses a remoting session and doesn't need it).
- Compliance check: any R13 service that is on is a "Needs attention" row, fixed by Fix settings along with R5/R6.
- Checkpoints stay disabled (R5, CheckpointType = Disabled), already enforced the same way.

## UI: RemoteCodec's design language (2026-11-04)

The app looks and behaves like Remote Codec's Windows app (`apps/winviewer/win`, its Fluent toolkit and
`first_run.cpp`):

- WinUI 3 colour tokens over Mica, Segoe UI Variable, type ramp Caption 12, Body 14, Body Strong 14 semibold,
  Subtitle 20 semibold, Title 28 semibold.
- Info cards: a tinted icon, a bold title and one line of reason. Cards sit side by side in rows of equal height.
- Walkthrough windows (700 × 620, 28 px padding): centred title and explanation, a row of info cards, one call to
  action; a finished step shows a green check and a success line instead of its button. Footer: Not Now (first
  page) or Back on the left, page dots in the centre, Continue / Done (accent) on the right.
- Buttons use Title Case ("Install Driver Update…"); an ellipsis means more input or an elevation follows. Accent
  for the primary action, Danger for destructive ones. Dialogs open inside the window over a dimmed backdrop.
- This replaces the original spec's "sentence case on buttons".

Walkthroughs: first-run host setup (Hyper-V, vmms, device-assignment policy, GPU drivers, ticked off as each is
ready), host driver update (below), dedicating a GPU to a VM, and Linux guest GPU setup.

## Dedicated GPUs: Discrete Device Assignment (2026-11-04)

Each host GPU is in one of three modes: **Host only**, **Partitioned** (GPU-P, any number of VMs plus the host) or
**Dedicated** to one VM (DDA, the guest sees the real card and runs the vendor driver; the host loses it).

- Dedicated mode needs Windows Server (Hyper-V DDA is Server-only); on client SKUs it isn't offered.
- Attach: refuse if any VM has a partition adapter on that GPU; warn if it is the host's only display adapter;
  VM Off (R3); Disable-PnpDevice on the host; Dismount-VMHostAssignableDevice -LocationPath -Force; Set-VM
  AutomaticStopAction TurnOff, GuestControlledCacheTypes on, LowMemoryMappedIoSpace 3 GB, HighMemoryMappedIoSpace
  per R6; Add-VMAssignableDevice -LocationPath. The R1 policy applies to DDA too.
- Detach: VM Off; Remove-VMAssignableDevice; Mount-VMHostAssignableDevice; Enable-PnpDevice.
- Guest driver: downloaded vendor package (below). Windows guest: extracted on the host, copied over PowerShell
  Direct and installed with `pnputil /add-driver /subdirs /install` (signed package, no patching on a client
  guest). Linux guest: the distro's in-kernel driver plus Mesa and linux-firmware via its package manager over SSH;
  NVIDIA: the vendor's Linux .run installer.

## Host GPU driver updates, handled by the app (2026-11-04)

Replaces R12's "detect but never install". Follows `AMD-Driver-on-Windows-Server-2025.md` (the proven procedure).

1. Find the latest driver (Driver sources), download it with progress and resume, extract it with 7-Zip.
2. Server SKU and an INF decorated `NTamd64.10.0.1..`: patch `NTamd64.10.0.1..` → `NTamd64.10.0...` in the display,
   HDMI audio and any amdogl/amdocl/amdvlk INFs, keeping encoding and a `.bak` copy. Client SKU: no patching.
3. Shut down GPU VMs (after confirmation), suspend BitLocker, `bcdedit /set testsigning on`, register a resume task,
   restart into firmware. **The person turns Secure Boot off** (Windows can't change it).
4. After the restart the app resumes, confirms test signing is in effect, force-installs the display and audio
   drivers with `UpdateDriverForPlugAndPlayDevices` (force flag, exact hardware ID), installs amdogl/amdocl/amdvlk
   with pnputil when `atio6axx.dll` isn't in the display package, and checks the card reports OK.
5. `bcdedit /set testsigning off`, restart into firmware. **The person turns Secure Boot back on.**
6. After the restart: confirm Secure Boot on and the card OK, resume BitLocker, set
   `ExcludeWUDriversInQualityUpdate = 1`, install Server-Media-Foundation if missing, then sync every partitioned
   VM (Windows and Linux). Each step is journaled; the walkthrough shows where it stands after every restart.

Client SKUs (no patching needed) skip steps 3 and 5: the signed package installs directly.

Driver copies skip `*.log`: AMD's kernel driver keeps `atikmdag_dce_*.log` open in its driver-store folder.

## AMD's OpenGL package in Windows guests (2026-12-03)

AMD can ship its OpenGL driver (`atio6axx.dll`) in a separate `amdogl` package instead of the display package. Driver
sync copied only the GPU's own package, so the guest's OpenGL stub couldn't load `atio6axx.dll` and every OpenGL program
failed with "LoadLibrary failed with error 126".

- On AMD, `Get-GpuDriverFiles` also lists the non-display driver-store folders holding `atio6axx`, `atioglxx`,
  `amdocl64` or `amdvlk64`, and Windows driver copies (offline and PowerShell Direct) include them.
- A copy is refused when the AMD driver has no OpenGL driver in it; the message sends the person to Update Driver on the
  Host page, which installs `amdogl` (step 4 above).
- The guest manifest records `openGlFolders`. A Windows guest on AMD whose manifest has none, including every manifest
  written before this change, is "Drivers: No OpenGL driver" with a Fix. A newer host driver still reports as
  "Host driver updated" first.
- Linux guests keep only the GPU's own package: the component packages are Windows DLLs.

Unit tests cover the status rules; no guest run is recorded.

## Script results through a file (2026-12-02, 2026-12-03)

Driver sync hung on "Listing driver files" before an offline copy. The runner now passes `resultFile` in each script's
args and reads the `{ ok, data, error }` envelope from it after the process exits, with a 5 s bound on draining the
pipes; scripts run by hand still write to stdout. The actual hang was in `Sync-GpuDriver.Offline.ps1`'s manifest read:
`Get-Content -Raw` in Windows PowerShell 5.1 attaches PSPath/PSDrive/PSProvider to the string, and
`ConvertTo-Json -Depth 12` walked the provider object graph without finishing (measured on the host: mount, read and
dismount took 0.4 s; the conversion never returned). The manifest is now read with `[IO.File]::ReadAllText`.

## Driver sources (researched 2026-11-04)

| Vendor | Latest version | Download | Package |
|---|---|---|---|
| AMD | The product's driver page lists `whql-amd-software-adrenalin-edition-<ver>-win11-b.exe`; the highest version wins | drivers.amd.com needs `Referer: https://www.amd.com/` (otherwise a redirect to "Download incomplete") | 7-Zip archive appended to the exe |
| NVIDIA | `lookupValueSearch.aspx` (series → product by the exact Windows device name), then `AjaxDriverService.php?func=DriverManualLookup` → `DownloadURL` | Direct | 7-Zip archive appended to the exe |
| Intel | intel.com returns 403 to scripted requests (bot protection, not worked around) | The person downloads the package; the app takes it from there | — |
| Linux GPU-P | microsoft/WSL latest release (`wsl.<ver>.x64.msi`: `lib/libd3d12.so`, `libd3d12core.so`, `libdxcore.so`); microsoft/WSL2-Linux-Kernel `drivers/hv/dxgkrnl` | GitHub, anonymous | MSI (administrative extract), source files |

## Linux guests (2026-11-04)

Replaces the non-goal "Linux guests".

- Secure Boot template `MicrosoftUEFICertificateAuthority`. The
  guest OS (Windows or Linux) is chosen when creating a VM and can be changed on the VM's page.
- Guest access is SSH with the native credential prompt (optionally remembered in Credential Manager). R13 turns
  off Data Exchange, which is how Hyper-V learns a guest's address, so the app asks for the Linux guest's address
  once and remembers it.
- Partitioned GPU in a Linux guest: build and install dxgkrnl as a DKMS module from Microsoft's kernel source
  (the branch closest to the guest's kernel), copy the WSL D3D12/DXCore libraries to `/usr/lib/wsl/lib` and the
  host driver store to `/usr/lib/wsl/drivers`, install Mesa (d3d12 / dozen) from the distro.
- SSH is guest work, not Hyper-V work: it runs in the Host library (SSH.NET), not through PowerShellRunner.

## Open questions added (2026-11-04)

- [ ] GPU-P in a Linux guest on consumer AMD (dxgkrnl from Microsoft's tree against the guest's distro kernel).
- [ ] DDA on RDNA2/RDNA3 consumer cards: does the card come back after the VM shuts down (the known reset issue)?
- [ ] The INF patch path for NVIDIA consumer drivers on Server (proven for AMD only).

## Silent installs and Linux downloads (2026-11-04)

Replaces "manual install only" above. Both operating systems install with no prompts from a username and password
chosen in New virtual machine. Windows gets an offline local administrator (answer file; no Microsoft account).
Linux gets a sudo account, stored only as a SHA-512 crypt hash, on a seed ISO deleted after the install.

The app downloads Ubuntu LTS and Debian from each publisher's release feed and verifies the published SHA-256. A user's own ISO is identified from its
contents. Hyper-V can't pass kernel options, so:

| Installer | Answer file on the seed ISO | Boot menu | Evidence |
|---|---|---|---|
| Ubuntu (Subiquity) | `user-data`, label CIDATA | Patched copy: adds `autoinstall`, or it prompts before wiping | Canonical docs; real 24.04.5 and 26.04.1 ISOs |
| Debian (d-i) | `preseed.img` (cpio with `/preseed.cfg`), GRUB loads it as a second initrd | Patched copy | Debian guide (initrd preseed); real 13.7 ISO |

The seed is a DVD, so an installer can't choose it as the target disk. The patch pads the new menu to the old
file's exact length, so no ISO structure changes; the original ISO is never touched. Each installer powers the VM
off when it finishes, which is the app's signal. It then removes both DVD drives, boots from the disk, and fails if
the disk is under 1 GB.

Supported guests are Windows 11, stock Ubuntu Desktop and stock Debian (Jeff, 2026-11-06). New VM and Add ISO... refuse every
other ISO and say why: older Windows, Windows Server, Ubuntu Server, flavours, derivatives and other distributions. This
replaces the Fedora, RHEL-family, openSUSE and Arch support above and in earlier notes, and the manual install of unrecognized
ISOs. Stock means the disc's `.disk/info` starts with `Ubuntu <digit>` or `Debian GNU/Linux <digit>`. Windows 11 means the
image file's XML says major version 10, build 22000 or later, installation type Client; a Windows image it can't confirm is
refused. A supported ISO can still be installed by hand.

SteamOS was investigated and dropped. Valve's only image is a Steam Deck recovery image; its installer hard-codes
`/dev/nvme0n1`, and its `linux-neptune` kernel (3.8.14) has no Hyper-V support (`CONFIG_HYPERV` off), so it can't
see a Gen 2 disk or a partitioned or dedicated GPU, both of which arrive over VMBus.

New VM can set a static IPv4 address (address, subnet, gateway, DNS) instead of DHCP on a connected switch. It's
applied by the automatic install only. Windows: SetupComplete.cmd, which finds the adapter itself. Ubuntu: netplan in
`autoinstall.network`. Debian: `netcfg` preseed keys. A Linux guest's address is recorded, so SSH setup doesn't ask for it.

Progress during a Linux install comes from the installer itself where it can: Ubuntu's autoinstall sends its events to
COM1 (`early-commands`), the host reads the VM's named pipe, and the app shows the step. Debian doesn't report yet, so it
shows disk bytes written and CPU from Hyper-V. A VM being set up shows Installing, and its
settings stay closed until the run ends.

Available OS's lists saved ISOs and what can be downloaded. Downloads stay in `%ProgramData%\GpuPvmManager\isos`, verified
against the published SHA-256, so an OS downloads once; New VM can delete one after the install instead. Add ISO... remembers
the user's own file where it is, which is how Windows gets in: Microsoft has no permanent public Windows 11 link. Full ISOs
are preferred because copying from disc is far faster than the package manager: Ubuntu Desktop and Debian DVD-1.

New VM has a Secure Boot switch, off by default for Windows and Linux. This replaces always turning it on at creation.
Add ISO... checks each ISO: it installs silently, or it's refused with the reason.
The switch is disabled for an ISO with an unsigned loader, so it stays off.

An automatic Linux install now continues into GPU setup with the account it made, so nothing is left to do by hand. The
guest reports its address over COM1 from a boot service the app installs and then removes (Hyper-V can't: Data Exchange
is off). A setup failure doesn't undo the VM: it says why, and Fix on the VM's page runs the same setup.

A Linux guest's diagnostics are gathered by the app (2026-11-05): automatically when GPU setup fails or reports a problem,
and from Gather Diagnostics... on the VM's page. They go to a file in the app's log folder, which Export Diagnostics
includes. Nothing in the guest changes.

Open, needs a host:
GPU-P in Ubuntu 26.04 works on a 7900 XTX through dxgkrnl 6.18, WSL's libraries and AMD's amdxc64.so: Mesa reports
`D3D12 (AMD Radeon RX 7900 XTX)` and `Accelerated: yes` in a desktop session, on X and Wayland. It has to be told to,
because a guest's only DRM device is Hyper-V's display. Setting GALLIUM_DRIVER session-wide breaks the login screen:
gnome-shell can't lock a front buffer on that display. Setup sets it in interactive shells and installs `gpu-run`.

- [ ] The whole desktop on the GPU, including the login screen (Jeff, 2026-11-05: the shell too, a normal login, nothing to
  start by hand). Stock Mesa can't: D3D12 reports no dmabuf export, so GBM gives a compositor dumb buffers with nothing to
  render into, and an empty GALLIUM_DRIVER means llvmpipe (`sw_helper.h`). `Drivers/mesa-26.0.8-d3d12-kms.patch` fixes both:
  D3D12 renders a normal texture on the KMS path and copies each frame to a dumb buffer, and tries the GPU first. Built by
  hand into /opt/mesa-gpupvm on a clean Ubuntu 26.04.1 guest and selected with an ld.so.conf.d entry: the login screen
  appears, login works, and it survives a reboot, with gnome-shell holding /dev/dxg, D3D12 loaded, no libLLVM and no
  GALLIUM_DRIVER. GTK4 turns down lavapipe (`Not using Vulkan: device is CPU`) and Dozen (`no dmabuf support`) and draws with
  GL on D3D12, so its libLLVM is only the Vulkan driver being probed. At 1920x1080, glmark2 scored 276 and vkmark 342, every
  scene near the same rate, which suggests frame copies set that ceiling (about 3 ms a frame); heavy GPU work is untested.
  Setup now builds this as its own step, with a boot service that goes back to stock Mesa when /dev/dxg is missing. New VM
  ran it end to end on a clean Ubuntu 26.04.1 Desktop guest with a static IP (2026-11-05, read in the guest): gnome-shell on
  D3D12 with no libLLVM, boot service ran and succeeded, about 74 s for the step by the guest's clock. Not done: the boot
  service's fallback with a GPU actually removed, an Ubuntu Mesa update (the /opt copy keeps working but stops getting fixes
  until rebuilt).
- [x] The GPU desktop on Debian 13.7 through New VM (2026-11-05, read in the guest): dxgkrnl 6.6.y built on kernel 6.12 with
  three changes (`eventfd_signal`, `vmalloc.h`, the write lock), the Mesa 25.0.7 port built, gnome-shell under Mutter 48 on
  D3D12 with no libLLVM, hyperv_drm in use, vkcube on the 7900 XTX with nothing set. That run needed two answers by hand.
- [x] Debian's install with no prompts, through New VM to a GPU desktop with no intervention (2026-11-05, reported from the
  run; the guest wasn't read afterwards). `apt-cdrom` tries every drive and failed on the seed (`Found 0 package indexes`), and
  keyboard-configuration asked for a layout at critical priority: the installer's keyboard step never made
  /etc/default/keyboard, so console-setup's base-installer hook stopped at copying it (`can't stat`), before it marks the
  questions as seen. The preseed now makes that file and removes the seed drive before the base system goes in, and marks the
  apt-cdrom error as answered. A Mesa with no patch
  stops at the desktop step, the desktop stays on the CPU, and setup says so.
- [ ] Dozen registered system-wide in /etc/vulkan/icd.d, so desktop-launched Vulkan programs get the GPU with no `gpu-run`.
  By hand on that guest, across a reboot: Dozen lists first, ahead of lavapipe, vkcube picks the 7900 XTX with nothing set,
  and gnome-shell has no Vulkan driver loaded. New VM now does this on a clean guest (2026-11-05, read in the guest: the
  link is there, Dozen lists first, boot service succeeded). vkcube hasn't been run on an app-built guest, and real games
  and Proton are untested.
- [ ] Vulkan is limited. Setup builds Mesa's Dozen driver (dzn) from the distribution's source into /opt/mesa-dzn, because
  Ubuntu doesn't ship it. On a 7900 XTX it offers Vulkan 1.2, not conformant, with no tessellation, transform feedback or
  robustness2. vkcube runs on Wayland and vkmark's clear scene on X and Wayland. vkmark's full default set ran once on
  Wayland through `gpu-run` with `--winsys wayland` at 800x600: score 1756, every scene between 1594 and 1834 FPS. Those
  light scenes barely change the score, so this isn't a measure of heavy GPU work, and the full set hasn't run on X. Like
  D3D12 it's reached through interactive shells and `gpu-run`. Full Vulkan needs a dedicated GPU.
- [x] Vulkan setup through New VM on a clean Ubuntu 26.04.1 guest on a 7900 XTX (2026-11-05, read in the guest): Vulkan
  1.2.335 on Dozen, OpenGL on D3D12, address report removed, no temporary source lists left. The Vulkan step took about
  55 s by the guest's clock, including its dependencies; the guest's clock hasn't been checked against the host's.
- [x] The smaller Vulkan dependency list on that guest. Setup installs the packages from a successful build's meson log
  instead of `build-dep mesa` (173 packages, at least 1.3 GB, over 1 GB of it LLVM, Clang and Rust): 47 packages, 73 MB,
  none of the listed ones skipped. valgrind and libsensors were absent and the build still worked.
- [ ] The dependency list on Debian and other Ubuntu releases. If their Mesa needs something else, configure names it.
- [ ] Vulkan's `meson setup` segfaulted (exit 139) on a clean Ubuntu 26.04.1 guest through New VM (2026-11-06, StrutB-Dev1,
  kernel 7.0.0-43, Mesa 26.0.8-1ubuntu0.3), seconds into configure. The same meson built the patched desktop Mesa minutes
  later with different options. The app's commands on this path are unchanged since the runs that worked. Cause not known:
  the crash report is in the guest and hasn't been read. Guest diagnostics now include the kernel's segfault line, the crash
  report's summary, the meson and Python versions, and meson's log. Compiled (2026-11-08), not run. Another clean guest on the same kernel then built Vulkan with no crash, and that same guest, once settled,
  ran the identical configure 100 times with no crash (2026-11-06, read in the guest: meson 1.10.1-1ubuntu2, Python
  3.14.4-1ubuntu0.2). So it doesn't happen every time on that kernel. It may depend on a fresh install's conditions, which
  haven't been reproduced.
- [ ] Debian end to end: its silent install, dxgkrnl and the Vulkan build. If it can't build them, it comes out too.
- [ ] Guest diagnostics, both the automatic and the on-demand path. Compiled, not run.
- [ ] D3D12 video in a Linux guest on AMD. With 32.0.32015.2008 on a 7900 XTX, Ubuntu 26.04 and WSL's runtime (2026-11-06,
  traced in the guest), ID3D12VideoDevice returned E_NOINTERFACE and every video queue E_INVALIDARG, because of two faults
  in AMD's Linux driver. Its GUID has an 8-byte first field (24 bytes, 8-byte aligned), so the decode profiles it reports
  read as unknown GUIDs, `libd3d12core.so` throws 0x887A0020 and discards all video, encode included; the requests it is
  sent the other way fail with E_INVALIDARG and remove the device, and its 24-byte lists overrun the runtime's 16-byte
  buffers, which fits the probe's heap-corruption crashes. Its `libamdenc64.so` uses the C++ runtime without listing it,
  so in a program that hasn't loaded libstdc++ it doesn't load and the driver reports no encode. `Drivers/amdxc64-guid-shim.c`
  sits in front of the driver: it converts the GUID-carrying requests (decode profiles, profile format count, formats,
  support, conversion, histogram, heap size, protected resources, and the adapter's protected session types) and makes
  libstdc++ global, and stops converting if the driver reports standard GUIDs. With it preloaded into one test process:
  ID3D12VideoDevice 1 to 3, the decode, process and encode queues, H.264, HEVC and AV1 encode support, decode support,
  a decoder and its heap, and one 1080p H.264 IDR frame encoded on the GPU (11164 bytes, no errors, an IDR slice), with
  the device not removed. Driver sync builds the shim in the guest and puts it in place of each amdxc64.so, keeping the
  driver as amdxc64.real.so. Compiled 2026-11-08. The app's own sync path still hasn't run, but the same install command
  was run by hand on 192.168.1.25 (2026-11-08): amdxc64.so is the 21 KB shim, amdxc64.real.so the 177 MB driver, and with
  the shim loaded that way rather than preloaded (no LD_PRELOAD), the probe and a 1080p H.264 IDR encode (11989 bytes, no
  errors) both passed. Still not done, and none of it the shim (EncodeFrame and the command list don't call it): HEVC Main
  encode is reported IsSupported=0 by the driver's config query, so its CreateVideoEncoder fails — an AMD limit on this
  setup, and the earlier "HEVC encode: YES" was only the coarse VIDEO_ENCODER_CODEC check. AV1 encode works
  (2026-11-08, installed shim, 7900 XTX guest, matched against FFmpeg's D3D12VA AV1 encoder and the runtime's own error
  strings, caught at libd3d12core's debug-message call): 1088-tall key frames encode deterministically (2489 bytes for a
  gradient, 41 for flat grey), and an inter frame of an 8-pixel-shifted picture predicted from a reference key frame
  came out at 1060 bytes against 234638 for the same picture as a key frame, with no encode errors and the device kept.
  The earlier conclusion that AV1 is a driver limit was wrong; the test was missing five things the driver and runtime
  require: 64-aligned heap dimensions (CreateVideoEncoderHeap refuses 1920×1080 and takes 1920×1088); the AV1 tile
  partition supplied even in full-frame mode (AMD's driver reads RowCount×ColCount from it unconditionally and segfaults on
  null); all 8 DPB entries marked 0xFF on a key frame; reconstructed pictures created VIDEO_ENCODE_REFERENCE_ONLY |
  DENY_SHADER_RESOURCE (the runtime requires the first, and the first requires the second — the earlier "reference-only
  textures are refused" was this missing flag); and the driver's per-frame-type transform mode (LARGEST for key, SELECT
  for inter). Level 5.2 was used. These belong to the caller, since FreeStream doesn't drive encoding. Not verified: a
  full decodable stream (the caller writes the OBU headers), rate control beyond CQP, multi-frame reference chains, and
  the H.264 P-frame path, whose earlier Close failure was most likely the reference-only requirement but hasn't been
  re-run. The driver's encode statistics read zero, and the adapter's protected session type comes back empty, which the
  runtime turns down for a default.
- [ ] VA-API on the GPU in partitioned Linux guests, so programs that use video through VA-API (FFmpeg, GStreamer,
  browsers) need no D3D12 knowledge (Jeff, 2026-11-08: "we can't rely on apps knowing about d3d12"). Run 2026-11-08 on
  192.168.1.25 (Ubuntu 26.04, kernel 7.0, mutter 50.1, 7900 XTX) with the desktop build script generated from the
  compiled code, run by hand with sudo (not through the app's New VM path): Mesa rebuilt with VA on, and plain
  `vainfo --display drm --device /dev/dri/renderD128`, nothing set, opened `vgem_drv_video.so` and reported "Mesa Gallium
  driver 26.0.8 for D3D12 (AMD Radeon RX 7900 XTX)" with encode (EncSlice) for H.264 Constrained Baseline/Main/High, HEVC
  Main/Main10 and AV1 Profile 0, decode for those and VP9 0/2, and video processing. The desktop still renders on D3D12.
  The first run's udev rule (`DRIVERS=="vgem"`) never matched, because on kernel 7.0 vgem's parent is a faux device
  with no driver: the running gnome-shell hotplugged vgem's card and render nodes as secondary GPUs, both failed, it
  logged "g_close(fd:0) failed with EBADF" and from then on failed every frame ("Failed to query buffer age",
  "Failed to lock front buffer on /dev/dri/card1"). mutter 50's source checks the tag at startup and on hotplug for
  both node types, so the rule now matches `KERNELS=="vgem"`. After setup with it and a reboot, both nodes carry the tag,
  gnome-shell logged "Ignoring DRM device '/dev/dri/card0'" and chose card1, the greeter is up, no front-buffer errors,
  and `vainfo` gives the same list. Encode through FFmpeg 8.0.1 (Ubuntu's), nothing set, `-vaapi_device
  /dev/dri/renderD128`, 30 frames of 1920×1080 testsrc2 (2026-11-08): H.264 works — `h264_vaapi` wrote a High-profile
  stream (1618049 bytes) that ffprobe counts as 30 frames and that decodes with no errors both in software and through
  VA-API. HEVC encode first wrote 2 frames and then failed; the cause is a bug in WSL's libd3d12core.so, found in its
  disassembly (the check at 0x3c1185 calling 0x3c3340): to count the unique entries of L0 and L1 it builds a
  `std::vector` of L0+L1 zeros and appends the lists to it instead of reserving, so DPB index 0 always counts as
  referenced, and a frame whose lists leave index 0 out is refused ("Number of unique elements in L0 + L1 lists (2) has
  to be exactly the same as the number of DPB entries marked as IsRefUsedByCurrentPic (1)"). Mesa's own data, dumped
  under gdb, was correct (frame 3: L0=[1], one entry used). The Mesa 26.0.8 patch now puts the referenced descriptors
  first in `get_current_frame_picture_control_data` and renumbers the lists, and the setup script rebuilds Mesa when its
  patch changes (a SHA-256 kept beside the build). Rebuilt on the guest by hand: `hevc_vaapi` wrote 30 Main frames
  (1234150 bytes) that ffprobe counts as 30 and that decode in software with no errors. So the earlier D3D12 conclusion
  that AMD doesn't support HEVC encode was wrong. Not fixed: VA-API decode of that HEVC stream removes the device ("The
  decoder heap must have a D3D12_VIDEO_DECODE_CONFIGURATION that matches the decoder, but the reference frame at index
  0 does not match", then the same for the current heap) and Mesa crashes in d3d12_video_buffer_destroy; why the heap's
  configuration differs from the decoder's hasn't been found. AV1 encode
  fails on its first frame: the driver reports AV1 output resolution limits of width ×64 and height ×16 (so the README's
  earlier "64-aligned" was wrong for height), FFmpeg's `av1_vaapi` pads its surfaces to 1920×1088 but sends 1080 as the
  frame size in its headers and picture parameters, and Mesa uses that as the encode resolution without checking the
  driver's multiples, so the driver refuses it. Encoding 1088 lines while the frame header says 1080 would decode wrong
  at the bottom edge, so the fix (code the aligned size and signal 1080 as the render size) hasn't been designed yet.
  AV1 VA-API encode fixed (2026-11-09, Mesa 26.0.8 patch rebuilt on the 7900 XTX guest, 30 frames of 1080p testsrc2,
  raw against raw by frame index): 57.89–60.78 dB, mean 58.2, every inter frame about 65 KB, dav1d decodes with no
  warnings. Three causes, each found from evidence:
  1. Size. Mesa set the encode size from the VA surface's own size (1920×1080, `srcTexture->width/height` in
     `d3d12_video_encoder_reconfigure_session`) although Mesa allocates the texture with its height rounded up to 16
     (1088, read under gdb). The patch codes the texture's allocated size for AV1 and asks the tiles caps at that size;
     Mesa already writes the picture's 1080 as the render size.
  2. Prediction. A standalone D3D12 AV1 encode probe (no Mesa) reproduced the failure: an inter frame referencing an
     inter frame came out larger than the key frame (1,579,915 bytes against 306,612). Tracing into AMD's driver showed
     why: amdxc64 builds the per-frame instruction for libamdenc64's `ECAV1LLERecordEncodeInstruction` with the reference
     picture filed under the index `PrimaryRefFrame` names, and the single-reference encoder predicts only from index 0
     (LAST). FFmpeg sends `primary_ref_frame` 1 on every second frame (all seven `ref_frame_idx` entries equal), leaving
     index 0 empty. Measured: the same picture referenced with primary 0 gave 156,955 / 26,467 / 13,012 bytes for
     frames 1–3; with FFmpeg's values 156,955 / 1,579,915 / 633,390. The patch hands the driver the lowest index whose
     `ref_frame_idx` names the same slot as the app's primary, which loads the same state in any decoder.
  3. Header. Mesa wrote `ref_frame_idx` and `primary_ref_frame` from the driver's post-encode values unconditionally.
     AMD advertises `PostEncodeValuesFlags` 0x137: it includes REFERENCE_INDICES but returns zeros for every frame, and
     omits PRIMARY_REF_FRAME. The patch uses post-encode values only where the caps flag is set, and clears
     REFERENCE_INDICES for vendor 0x1002.
  Ruled out on the way, by measurement: the GPU-P shim (it converts only decode caps), the DPB array slice, the picture
  index, and frame-end CDF updates. Not covered: widths that are not a multiple of 64.
  VA-API decode fixed (2026-11-09, shim rebuilt and installed on the 7900 XTX guest): VA-API decode now matches software
  decode exactly on all 30 frames of libx264, h264_vaapi, libx265 and av1_vaapi streams (PSNR 99, identical). Cause, from
  disassembly of amdxc64.real.so: the video table's decoder entries (1, 2, 4, 5) read their arguments at the runtime's
  offsets (the heap create at +0xc42850 copies the GUIDs from bytes 4 and 20 and reads width, height, format and picture
  count at 40, 44, 48 and 64), but identify the codec by passing byte 4 to the profile lookup at +0xc43860, which
  compares three 8-byte words against AMD's 24-byte GUIDs. With the runtime's 16-byte GUID every lookup returned
  E_INVALIDARG and profile code 0xD, at decoder create (+0xc3d973), heap create (+0xc42795) and on every frame
  (+0xc3adcb), so the decoder decoded nothing. The shim now copies those arguments and rewrites bytes 4..28 as the wide
  GUID, leaving every field at its offset; that overwrites the start of the encryption GUID, which the driver never
  reads (its only code reference writes it into a caps answer, at +0xc44a21). A first attempt converted the whole block
  to the GetCaps layout; the heap then read the width as the picture count and asked the host for 2.4 GB, which the host
  refused (seen as STATUS_BUFFER_TOO_SMALL, because dxgkrnl reports a short host reply as -EOVERFLOW).
  hevc_vaapi streams fixed (2026-11-09, Mesa rebuilt on the guest): the non-conformance was ours, not FFmpeg's. FFmpeg
  passes one reference per P frame (LIBVA_TRACE: reference_frames[0] only). Mesa's VA frontend keeps a picture that has
  left reference_frames in dpb[] for one more frame, marked evict, and Mesa's D3D12 HEVC reference manager passed every
  dpb[] entry to the driver (dumped under gdb: from POC 2 on, DPB = reference, current, and the pending-eviction picture
  at POC n-2), so the driver wrote 2 negative pictures into each slice's short-term RPS against
  sps_max_dec_pic_buffering_minus1 = 1. The patch leaves pending-eviction and emptied entries out in begin_frame and
  renumbers the lists. Measured: every slice now has num_negative_pics = 1, hevc_vaapi still averages 49.30 dB, and its
  stream decodes through VA-API identically to software decode. Mesa's decoder still has no bounds check for other
  encoders' non-conformant streams.
  Debian 13 (2026-11-09): the Mesa 25.0.7 patch now carries the same video fixes (the WSL HEVC list workaround, the
  HEVC DPB fix, and the AV1 size, primary_ref_frame and header fixes); the shim and the build script are shared, so the
  decode fix and the VA-API setup already applied. The hunks were generated against Debian's own 25.0.7 files
  (sources.debian.org, 25.0.7-2+deb13u1) by inserting the same code at the same anchors and diffing, and GNU patch
  applies them to those files with no offset or fuzz. 25.0.7 differs only in names (picParams.pAV1PicData, the HEVC
  manager's memcpy copy-out); every type and field the code uses exists there. Not built and not run on a Debian guest.
  Remote Codec on the guest (2026-11-09, checked against its own report of what it calls; Remote Codec itself not run):
  it uses VA-API only, H.264 High and HEVC Main, EncSlice, CBR, packed SPS/PPS, one reference, P frames. Mesa's driver
  offers all of it (RateControl 0x416 includes CBR, EncPackedHeaders 0x1f, EncMaxRefFrames 1, HEVC PredictionDirection
  0x1 so no B frames). Its GPU input path (GBM + EGL dma-buf import into a VA DRM_PRIME_2 surface) is not available:
  Mesa's EGL on the vgem node has no EGL_EXT_image_dma_buf_import(_modifiers), and GBM buffers there are kernel dumb
  buffers, which the render node refuses (DRM_IOCTL_MODE_CREATE_DUMB: Permission denied). Remote Codec's GL stage
  then fails its extension check at startup and it captures through the CPU, uploading with vaDeriveImage, which this
  guest supports. Mesa's D3D12 H.264 encoder always writes its own SPS/PPS from the configuration the driver uses,
  so app headers can't disagree with the slices (the 8x8 transform, which AMD doesn't offer, is dropped from both).
  A standalone encoder sending Remote Codec's exact H.264 parameters without packed headers found a Mesa frontend
  gap: vlVaHandleVAEncSequenceParameterBufferTypeH264 never copied level_idc, max_num_ref_frames or
  direct_8x8_inference_flag, which were only read from a packed SPS. With none, level 0 crashed the D3D12 encoder
  (UNREACHABLE "Unsupported H264 level"), and max_num_ref_frames 0 in the SPS made VA-API decode of the stream wrong.
  Both patches now copy the three from the sequence buffer. Measured after the fix: 60 frames at 8 and 20 Mbit/s
  decode through VA-API identically to software decode (41.4 and 49.1 dB mean against the source). CBR with a
  one-frame buffer is approximate: 5.4 and 8.5 Mbit/s on this simple content, +18-21% at 8 Mbit/s on testsrc2.
  Long encodes (2026-11-16, 7900 XTX guest, FFmpeg 8.0.1): every VA-API encode crashed after about 1000 frames, and
  Remote Codec's host agent after about 20 s of 60 fps video. The crash was a segfault in libgallium at
  `d3d12_fence_finish(NULL)`, reached from `d3d12_video_encoder_fence_wait`'s sweep of the in-flight slots: once the
  process had no file descriptor left, `d3d12_create_fence_raw` returned NULL for a slot's fence, and `encode_bitstream`
  stored it without a check. The leak was found with an LD_PRELOAD recorder of `eventfd()` and `close()` that keeps the
  creating stack of every eventfd still open, run on Mesa rebuilt with `-g` (otherwise the same options and patch).
  Measured: the installed build leaves exactly 1 eventfd open per frame (600 after 600 frames), and every one still open
  at exit was made at `d3d12_video_enc.cpp:3561`, the frame's last-slice fence, called through
  `d3d12_video_encoder_encode_bitstream`, the entry point VA-API uses. That wrapper passes `encode_bitstream_impl` a
  local for the last-slice fence, impl takes a reference into it, and nothing ever released it. Mesa 26.2.4 releases it
  after the call, and the patch now does the same. Mid-run, the only other open fences are fixed rings: 16 metadata
  fences, 8 in-flight slot fences and 1 batch fence. The earlier figure of 2 eventfds per H.264 frame didn't reproduce:
  every run showed 1 per frame (H.264 at 720p and 1080p, paced and unpaced, on the installed build and the rebuilt one),
  and so did HEVC. The patch also keeps a failed fence from crashing anything. Encoder creation fails if its slot fences
  can't be made. A frame whose fences can't be made is marked failed, like the encoder's other failures, so
  `vaEndPicture` returns an error. `sync_completion` and `begin_frame` skip a slot with no fence, and `get_feedback`
  refuses a NULL feedback fence. Measured after the fix, on the rebuilt Mesa in a user directory (the patch's final
  source compiles to the same `.text` as the tested build): `h264_vaapi`, `hevc_vaapi` and `av1_vaapi` each encode 12,000 1080p frames with
  the eventfd count flat at 38–41. They ran under gdb with a breakpoint on every encoder failure path, and none was
  reached. Their 30-frame bitstreams are byte-identical to the unfixed driver's. VA-API decode of 30-frame `h264_vaapi`,
  `hevc_vaapi`, `av1_vaapi`, libx264 and libx265 streams is identical to software decode on every frame. Remote Codec's
  own VA-API encoder (a standalone test of it, 1280×720 HEVC) wrote 3000 of 3000 frames on the fixed build with eventfds
  flat at 39–41. On the installed, unfixed build it segfaulted after 989 frames with 1016 eventfds open. Unexplained:
  the first 12,000-frame H.264 run on the fixed build stopped at frame 2945 with `vaEndPicture` "operation failed" (no
  crash, 40 eventfds open). That was while another session's 120-frame Remote Codec HEVC test encode, on the installed
  driver, started and ran alongside it. It didn't happen again in 70,000 frames over 9 runs, including runs where
  `vainfo` opened the adapter 6 times, 6 second FFmpeg encoders ran, or that same Remote Codec HEVC encode ran 6 times,
  during an unpaced H.264 encode. Its cause is unknown. The unfixed driver does fail frames this way: Remote Codec's
  own encoder logged the same `vaEndPicture` "operation failed" 27 times on that guest on Nov 12 and 16, all before
  the fixed driver was installed, mostly within seconds of a session opening. Whether that is the same cause as frame
  2945 is unknown. After the install, Remote Codec's encoder-capacity probe hit it once, on HEVC 3840×2160, while
  another Remote Codec process was encoding. The probe's own workload (random 16×16 blocks, about 50 Mbit/s, two
  frames in flight) didn't reproduce it in 5 runs alone or in 10 runs with a second process encoding. The new patch applied to pristine Ubuntu source gives exactly the tested tree, and the patch's
  `d3d12_video_enc.cpp` hunks apply with no offset or fuzz. On the same guest, the current setup script, run by hand
  with the new patch staged, rebuilt Mesa because the patch's SHA-256 no longer matched the installed build's. These
  results are measured on that install, loaded as apps load it (through the `vgem` link, with nothing set).
  `h264_vaapi` and `hevc_vaapi` each encoded 12,000 1080p frames with eventfds flat at 39–41. Remote Codec's
  encoder wrote 3000 of 3000 frames, with eventfds at 40–41. The 30-frame bitstreams are byte-identical to the tested
  build's. VA-API decode matched software decode on 30 of 30 frames for all five encoders. `vainfo` and OpenGL still
  report D3D12 on the 7900 XTX. Debian 13: Mesa 25.0.7's encoder keeps each frame's fence
  inside its metadata ring and closes the eventfd of each wait straight away, so it has no per-frame leak and this fix
  doesn't apply.
  Correction (2026-11-08): the earlier "decodes through VA-API" results only meant FFmpeg exited 0. Measured raw against
  raw by frame index (raw testsrc2 source, encode, decode to raw yuv420p, PSNR per frame; comparing against a lavfi source
  misleads, because Matroska's 1 ms timestamps make the PSNR filter pair every third frame with the wrong source frame):
  `h264_vaapi` 52.33–53.90 dB, mean 52.44 (libx264 -qp 25 -bf 0: mean 51.03); `hevc_vaapi` 49.12–50.37, mean 49.30
  (libx265 qp=25: 49.03). So VA-API encode is correct. VA-API decode is not: for h264_vaapi, libx264 and libx265 streams
  it returns every frame as all zero bytes (5.07 dB against software decode on every frame), with no runtime message and
  "0 decode errors"; an upload/download round trip through VA surfaces is byte-identical, so the surfaces and readback
  work and the decoded picture never reaches the output surface. Cause not yet found. The HEVC decode crash above is a
  second, separate fault: hevc_vaapi's stream declares sps_max_dec_pic_buffering_minus1 = 1 while every slice from the
  third keeps num_negative_pics = 2 (HEVC 7.4.8 limits it to sps_max_dec_pic_buffering_minus1), so Mesa's decoder runs out
  of reference-map slots and, with its assert compiled out, store_future_reference writes index 127 past the map, which
  a hardware watchpoint caught overwriting the runtime decoder's profile GUID (5b11d51b → 5b110002) — hence the "heap
  configuration doesn't match" messages. A conformant libx265 stream (DPB 5, B frames) decodes without that crash.
  The blank decode, traced under gdb on an H.264 (libx264) stream: AMD's driver answers DECODE_SUPPORT for every profile
  and size with SupportFlags=1, ConfigurationFlags=4 (REFERENCE_ONLY_ALLOCATIONS_REQUIRED) and DecodeTier=2, and Mesa
  receives exactly that (read back from its CheckFeatureSupport struct); Mesa therefore decodes into reference-only
  textures with output conversion on (its reference texture is set, which only that branch does), straight into the VA
  surface's texture (no copy: d3d12_resource_copy_region was never called); the driver's DECODE_CONVERSION_SUPPORT for
  NV12 1920×1088 → NV12 1920×1088, same colour space, says supported with that exact output size; the runtime raises no
  message. Yet the output texture stays all zeros. What isn't known: whether the driver decodes into the reference-only
  texture and its output conversion writes nothing, or the decode doesn't run on this stack at all. Reference-only
  textures can't be read back, so telling these apart needs a standalone D3D12 decode test, not yet written.
  Not verified: hot-loading vgem under a running session with the fixed rule (only the boot path ran with it); the greeter
  seen on screen (from logs only); Debian 13. What was found first (read-only): the only DRM device is Hyper-V's
  card1, which has no render node; `vainfo` fails (`va_openDriver() returns 2`). From Mesa 26.x and libva 2.24 source: on a
  vgem render node libva asks for `vgem_drv_video.so` (it maps vgem to d3d12 only when uname says WSL); Mesa's VA driver
  sends a vgem fd to `vl_vgem_drm_screen_create`, which calls `sw_screen_create`, and stock Mesa then picks llvmpipe
  unless GALLIUM_DRIVER is set, while the desktop patch already puts D3D12 first. So the desktop build now also builds
  Mesa's VA driver (`-Dgallium-va=enabled -Dvideo-codecs=all`, plus libva-dev), and rebuilds an existing install that has
  none; the boot service, when /dev/dxg exists, loads vgem and links `vgem_drv_video.so` to the patched Mesa's
  `d3d12_drv_video.so` (and removes the link when the GPU is gone). vgem has no display, so a udev rule tags it
  `mutter-device-ignore`, and the user who runs setup is added to the render group so programs outside their desktop
  session can open the node. Debian 13's Mesa 25.0.7 takes the same flags untried. The guest diagnostics now report
  vgem, the link and `vainfo` per render node.
- [ ] Windows guests with Secure Boot off through the full deploy and GPU driver copy. New VM now starts the VM, waits over
  PowerShell Direct for `IMAGE_STATE_COMPLETE` (Microsoft's documented state for specialize and oobeSystem having finished),
  then checks the adapter, the host driver recorded in the guest's manifest, and Direct3D through dxdiag. A first start that doesn't finish within 30 minutes, or a GPU that isn't working
  after 5 more, doesn't undo the VM: it stays on and the app says why. Compiled, not run. The ISO check now reads UDF, because
  Microsoft's ISOs show only a notice in ISO 9660: a real one (Windows 11 IoT Enterprise LTSC 2024) was called Linux and manual.
  New VM takes an optional product key for editions that ask for one, such as LTSC (Jeff, 2026-11-05). It goes in the answer
  file's specialize pass, the only pass Microsoft allows, and isn't journaled. Its form is checked; an invalid key stops Setup.
- [ ] Windows 11 IoT Enterprise LTSC 2024 through New VM on a 7900 XTX (2026-11-06, read in the guest). The ISO was accepted,
  Windows finished its first start and the app logged in. The adapter runs `vrd.inf` (service VirtualRender, provider Microsoft,
  version 10.0.26100.1150, which is Windows's, as Microsoft documents for GPU paravirtualization), so comparing it with the host's
  32.0.32015.2008 could never pass; the manifest holds the host's. dxdiag shows the GPU with HARDWARE_TYPE_GPU, feature level
  12_2 and H.264, HEVC and AV1 encode. That run's check was wrong, so the corrected check is compiled, not run, including dxdiag
  over PowerShell Direct. A dxdiag it can't read counts as unchecked, not failed, and the "none" result hasn't been seen on a
  real guest. Not yet known from this run: Task Manager's GPU graph, static IP, and whether the install asked for anything.
- [ ] The ISO refusals against real ISOs. A real Windows 11 LTSC ISO is accepted; no refusal has been tried on one. The Ubuntu Desktop label comes from the
  format on Ubuntu's discs, not from reading a real 26.04 disc; if it differs, stock Ubuntu Desktop is refused.
- [x] Ubuntu Desktop ISO with a static IP, through New VM (Jeff's own use, reported 2026-11-05).
- [ ] Ubuntu's journal stream over COM1 with Secure Boot on. If nothing arrives, the app falls back to the disk figure.
- [ ] Static IP on Debian and Windows.
- [ ] Patched GRUB menus under Secure Boot with the Microsoft UEFI CA template.
