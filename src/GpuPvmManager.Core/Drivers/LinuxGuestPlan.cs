using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GpuPvmManager.Core.Drivers;

public enum LinuxFamily { Unknown, Debian }

/// <summary>A Linux guest as /etc/os-release and uname -r describe it.</summary>
public sealed record LinuxGuestInfo(string Id, string IdLike, string PrettyName, string KernelRelease)
{
    public LinuxFamily Family
    {
        get
        {
            var ids = $"{Id} {IdLike}".ToLowerInvariant();
            return Regex.IsMatch(ids, @"\b(debian|ubuntu)\b") ? LinuxFamily.Debian : LinuxFamily.Unknown;
        }
    }

    /// <summary>Major.minor of the running kernel, e.g. 6.8 from "6.8.0-45-generic".</summary>
    public Version? KernelVersion =>
        Regex.Match(KernelRelease, @"^(\d+)\.(\d+)") is { Success: true } m
            ? new Version(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;

    public static LinuxGuestInfo Parse(string osRelease, string uname)
    {
        var map = osRelease.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Contains('=') && !l.StartsWith('#'))
            .Select(l => (Key: l[..l.IndexOf('=')], Value: l[(l.IndexOf('=') + 1)..].Trim('"', '\'')))
            .GroupBy(x => x.Key)
            .ToDictionary(g => g.Key, g => g.Last().Value);
        string G(string k) => map.TryGetValue(k, out var v) ? v : "";
        return new LinuxGuestInfo(G("ID"), G("ID_LIKE"), G("PRETTY_NAME"), uname.Trim());
    }
}

/// <summary>Shell commands for a Linux guest. Run with sudo over SSH. Only families the app can build the GPU drivers on.</summary>
public static class LinuxGuestPlan
{
    public const string WslLibDir = "/usr/lib/wsl/lib";
    public const string WslDriversDir = "/usr/lib/wsl/drivers";
    public const string DkmsName = "dxgkrnl";

    /// <summary>
    /// The microsoft/WSL2-Linux-Kernel branch to build dxgkrnl from: the newest linux-msft-wsl-X.Y.y whose X.Y is not
    /// newer than the guest's kernel (driver code from a newer kernel uses APIs the older one lacks).
    /// </summary>
    public static string? DxgkrnlBranch(IEnumerable<string> branches, Version guestKernel) =>
        branches
            .Select(b => (Name: b, M: Regex.Match(b, @"^linux-msft-wsl-(\d+)\.(\d+)\.y$")))
            .Where(x => x.M.Success)
            .Select(x => (x.Name, V: new Version(int.Parse(x.M.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(x.M.Groups[2].Value, CultureInfo.InvariantCulture))))
            .Where(x => x.V <= guestKernel)
            .OrderByDescending(x => x.V)
            .Select(x => x.Name)
            .FirstOrDefault();

    public static IReadOnlyList<string> ParseBranchNames(string githubBranchesJson)
    {
        using var doc = JsonDocument.Parse(githubBranchesJson);
        return doc.RootElement.EnumerateArray().Select(b => b.GetProperty("name").GetString() ?? "").Where(n => n.Length > 0).ToList();
    }

    /// <summary>Packages to build a DKMS module for the running kernel and to run D3D12-backed Mesa.</summary>
    public static string InstallBuildAndMesa(LinuxFamily f) => f switch
    {
        LinuxFamily.Debian => "export DEBIAN_FRONTEND=noninteractive; apt-get -o DPkg::Lock::Timeout=600 update && apt-get -o DPkg::Lock::Timeout=600 install -y dkms build-essential \"linux-headers-$(uname -r)\" mesa-utils mesa-vulkan-drivers libgl1-mesa-dri vainfo",
        _ => throw new NotSupportedException("This Linux distribution isn't supported for GPU setup."),
    };

    /// <summary>Packages a dedicated AMD or Intel GPU needs (in-kernel driver, firmware, Mesa).</summary>
    public static string InstallDedicatedMesa(LinuxFamily f) => f switch
    {
        LinuxFamily.Debian => "export DEBIAN_FRONTEND=noninteractive; apt-get -o DPkg::Lock::Timeout=600 update && apt-get -o DPkg::Lock::Timeout=600 install -y linux-firmware mesa-vulkan-drivers libgl1-mesa-dri mesa-utils vainfo",
        _ => throw new NotSupportedException("This Linux distribution isn't supported for GPU setup."),
    };

    /// <summary>dkms.conf for the dxgkrnl source tree placed at /usr/src/dxgkrnl-&lt;version&gt;.</summary>
    public static string DkmsConf(string version) =>
        $"PACKAGE_NAME=\"{DkmsName}\"\nPACKAGE_VERSION=\"{version}\"\nBUILT_MODULE_NAME[0]=\"dxgkrnl\"\n" +
        "DEST_MODULE_LOCATION[0]=\"/kernel/drivers/hv/dxgkrnl/\"\nAUTOINSTALL=\"yes\"\n" +
        "MAKE[0]=\"make -C ${kernel_source_dir} M=${dkms_tree}/${PACKAGE_NAME}/${PACKAGE_VERSION}/build CONFIG_DXGKRNL=m KCFLAGS='-I${dkms_tree}/${PACKAGE_NAME}/${PACKAGE_VERSION}/build/include -D_MAIN_KERNEL_' modules\"\n" +
        "CLEAN=\"make -C ${kernel_source_dir} M=${dkms_tree}/${PACKAGE_NAME}/${PACKAGE_VERSION}/build clean\"\n";

    private const string HyperVInclude = "#include <linux/hyperv.h>\n";

    /// <summary>
    /// The two VMBus device GUIDs dxgkrnl matches on. Microsoft defines them in its own kernel's hyperv.h, which a
    /// distribution's doesn't have.
    /// </summary>
    private const string VmbusGuids = """
        #ifndef HV_GPUP_DXGK_GLOBAL_GUID
        #define HV_GPUP_DXGK_GLOBAL_GUID \
            .guid = GUID_INIT(0xdde9cbc0, 0x5060, 0x4436, 0x94, 0x48, \
                      0xea, 0x12, 0x54, 0xa5, 0xd1, 0x77)
        #endif
        #ifndef HV_GPUP_DXGK_VGPU_GUID
        #define HV_GPUP_DXGK_VGPU_GUID \
            .guid = GUID_INIT(0x6e382d18, 0x3336, 0x4f4b, 0xac, 0xc4, \
                      0x2b, 0x77, 0x3, 0xd4, 0xdf, 0x4a)
        #endif

        """;

    /// <summary>
    /// Makes a file from Microsoft's tree build outside it and on a kernel newer than its branch: 6.6.y on Debian 13's
    /// 6.12, where these are the only kernel changes that reach it. Microsoft made the same ones in its 6.18.y branch,
    /// which these leave as they are. Everything else 6.18.y changed is new features.
    /// </summary>
    public static string PrepareSource(string file, string text)
    {
        var unix = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var name = file[(file.LastIndexOf('/') + 1)..];
        if (name is "dxgadapter.c" or "dxgvmbus.c" or "hmgr.c" or "ioctl.c" && !unix.Contains("<linux/vmalloc.h>", StringComparison.Ordinal))
        {
            // Other headers no longer bring it in, and an undeclared vmalloc is an error on current kernels.
            var first = unix.IndexOf("#include", StringComparison.Ordinal);
            if (first >= 0) unix = unix.Insert(first, "#include <linux/vmalloc.h>\n");
        }
        if (name == "dxgmodule.c")
            // One argument since Linux 6.8.
            unix = unix.Replace("\t\teventfd_signal(event->cpu_event, 1);\n",
                "#if LINUX_VERSION_CODE >= KERNEL_VERSION(6, 8, 0)\n\t\teventfd_signal(event->cpu_event);\n#else\n\t\teventfd_signal(event->cpu_event, 1);\n#endif\n",
                StringComparison.Ordinal);
        if (name == "dxgvmbus.c")
            // io_remap_pfn_range changes the mapping's flags, which needs the lock held for writing.
            unix = unix.Replace("\tmmap_read_lock(current->mm);\n\tvma = find_vma(", "\tmmap_write_lock(current->mm);\n\tvma = find_vma(", StringComparison.Ordinal)
                .Replace("\tmmap_read_unlock(current->mm);\n\n\tif (ret) {\n\t\tdxg_unmap_iospace", "\tmmap_write_unlock(current->mm);\n\n\tif (ret) {\n\t\tdxg_unmap_iospace", StringComparison.Ordinal);
        if (name != "dxgkrnl.h") return unix == text.Replace("\r\n", "\n", StringComparison.Ordinal) ? text : unix;
        if (!unix.Contains(HyperVInclude, StringComparison.Ordinal))
            throw new InvalidOperationException("dxgkrnl.h has changed: it no longer includes linux/hyperv.h.");
        return unix.Replace(HyperVInclude, HyperVInclude + VmbusGuids.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    /// <summary>
    /// With stock Mesa, GALLIUM_DRIVER must never reach a compositor: gnome-shell can't lock a front buffer on Hyper-V's
    /// display and the login screen stays black, and it has no fallback if D3D12 fails. The patched Mesa needs no variable
    /// at all. So nothing here touches the session's environment. It's set for interactive shells only, for where the
    /// patched Mesa isn't in use, which a compositor never starts from, and `gpu-run` starts anything else.
    /// Vulkan follows the same rule, and only where the driver exists: pointing the loader at a missing file leaves a
    /// program with no Vulkan at all. Also removes what an earlier version wrote to the session environment.
    /// </summary>
    public const string EnableD3d12 =
        "set -e; rm -f /etc/environment.d/90-gpupvm-d3d12.conf /etc/profile.d/gpupvm-d3d12.sh '/etc/systemd/user/org.gnome.Shell@wayland.service.d/gpupvm.conf'; " +
        $"printf '#!/bin/sh\\nexport GALLIUM_DRIVER=d3d12\\n[ -f {DznIcd} ] && export VK_DRIVER_FILES={DznIcd}\\nexec \"$@\"\\n' > /usr/local/bin/gpu-run; chmod 755 /usr/local/bin/gpu-run; " +
        // Registered system-wide so programs started from the desktop see the GPU first. The compositor and GTK draw with
        // OpenGL, so this doesn't touch them: GTK turns Dozen down for having no dmabuf support.
        $"if [ -f {DznIcd} ]; then mkdir -p /etc/vulkan/icd.d; ln -sf {DznIcd} /etc/vulkan/icd.d/dzn_icd.x86_64.json; fi; " +
        "for f in /etc/bash.bashrc /etc/bashrc; do if [ -f \"$f\" ] && ! grep -q gpupvm-d3d12 \"$f\"; then " +
        "echo '[ -n \"$PS1\" ] && export GALLIUM_DRIVER=d3d12 # gpupvm-d3d12' >> \"$f\"; fi; " +
        "if [ -f \"$f\" ] && ! grep -q gpupvm-vulkan \"$f\"; then " +
        $"echo '[ -n \"$PS1\" ] && [ -f {DznIcd} ] && export VK_DRIVER_FILES={DznIcd} # gpupvm-vulkan' >> \"$f\"; fi; done";

    /// <summary>The Vulkan driver's manifest. /opt keeps it apart from the distribution's Mesa, which stays untouched.</summary>
    public const string DznIcd = "/opt/mesa-dzn/share/vulkan/icd.d/dzn_icd.x86_64.json";

    public const string DznBuildLog = "/var/log/gpupvm-dzn.log";

    /// <summary>Meson's own log from the Vulkan build, kept because the build folder is removed: it shows how far configure got.</summary>
    public const string DznMesonLog = "/var/log/gpupvm-dzn-meson.log";

    /// <summary>
    /// Mesa's Vulkan-on-D3D12 driver, Dozen, built from the distribution's own Mesa source because neither Ubuntu nor
    /// Debian packages it. Only Debian-family guests so far; proven on Ubuntu 26.04 with Mesa 26.0.8. Temporary source
    /// lists keep the guest's own apt files untouched. The stage lines are read by <see cref="DznBuildStep"/>.
    /// </summary>
    public static string? BuildVulkan(LinuxFamily f) => f == LinuxFamily.Debian ? DznBuildScript.Replace("\r\n", "\n", StringComparison.Ordinal) : null;

    /// <summary>
    /// What Dozen's configure used in a successful build of Mesa 26.0.8 on Ubuntu 26.04 (its meson log), instead of
    /// `build-dep mesa`, which adds over 1 GB of LLVM, Clang and Rust that this build disables. A compiler and dpkg-dev
    /// come from the packages step. A release without one of these is left for configure to report by name.
    /// </summary>
    private const string DznBuildDependencies =
        "meson ninja-build pkgconf bison flex python3-mako python3-yaml glslang-tools spirv-tools spirv-tools-dev " +
        "directx-headers-dev libdisplay-info-dev libdrm-dev libelf-dev libexpat1-dev libzstd-dev zlib1g-dev " +
        "libwayland-dev libwayland-bin wayland-protocols " +
        "libx11-xcb-dev libxcb1-dev libxcb-dri3-dev libxcb-present-dev libxcb-randr0-dev libxcb-shm0-dev " +
        "libxcb-sync-dev libxcb-xfixes0-dev libxrandr-dev libxshmfence-dev";

    private const string DznBuildScript = $$"""
        #!/bin/bash
        set -euo pipefail
        exec > >(tee {{DznBuildLog}}) 2>&1
        if [ -f {{DznIcd}} ]; then exit 0; fi
        export DEBIAN_FRONTEND=noninteractive
        APT='apt-get -o DPkg::Lock::Timeout=600'
        WORK=/var/tmp/gpupvm/mesa
        LISTS=/etc/apt/sources.list.d
        cleanup() { cp "$WORK"/mesa-*/build/meson-logs/meson-log.txt {{DznMesonLog}} 2>/dev/null || true; rm -f "$LISTS"/gpupvm-src*; rm -rf "$WORK"; $APT update -qq || true; }
        rm -f "$LISTS"/gpupvm-src*
        trap cleanup EXIT

        echo '=== sources'
        { grep -hE '^deb +(\[[^]]*\] +)?https?:' /etc/apt/sources.list 2>/dev/null || true; } | sed 's/^deb /deb-src /' > "$LISTS/gpupvm-src.list"
        shopt -s nullglob
        for f in "$LISTS"/*.sources; do sed 's/^Types:.*/Types: deb-src/' "$f" > "$LISTS/gpupvm-src-$(basename "$f")"; done
        $APT update -qq

        echo '=== dependencies'
        PKGS=()
        for p in {{DznBuildDependencies}}; do
          if apt-cache show "$p" >/dev/null 2>&1; then PKGS+=("$p"); fi
        done
        $APT install -y -q --no-install-recommends "${PKGS[@]}"
        $APT install -y -q vulkan-tools

        echo '=== source'
        rm -rf "$WORK"; mkdir -p "$WORK"; cd "$WORK"
        $APT source -qq mesa
        cd mesa-*/

        echo '=== configure'
        meson setup build --prefix=/opt/mesa-dzn --buildtype=release \
          -Dvulkan-drivers=microsoft-experimental -Dgallium-drivers= -Dplatforms=x11,wayland \
          -Dllvm=disabled -Dglx=disabled -Degl=disabled -Dgbm=disabled -Dopengl=false -Dgles1=disabled -Dgles2=disabled \
          -Dvideo-codecs= -Dvulkan-layers= -Dmicrosoft-clc=disabled

        echo '=== compile'
        ninja -C build

        echo '=== install'
        ninja -C build install
        test -f {{DznIcd}}

        """;

    public const string MesaDesktopDir = "/opt/mesa-gpupvm";
    public const string MesaDesktopLib = MesaDesktopDir + "/lib/x86_64-linux-gnu";
    public const string MesaDesktopConf = "/etc/ld.so.conf.d/00-gpupvm-mesa.conf";
    public const string DesktopBuildLog = "/var/log/gpupvm-desktop.log";

    /// <summary>The patched Mesa's VA-API driver (Mesa installs it into libdir/dri).</summary>
    public const string MesaDesktopVa = MesaDesktopLib + "/dri/d3d12_drv_video.so";

    /// <summary>
    /// Where libva looks for the driver of a vgem render node. libva names a VA driver after the DRM driver unless it knows
    /// better, and it maps vgem to d3d12 only on WSL (it checks uname), so on a VM a vgem node asks for vgem_drv_video.so.
    /// Pointing that at the patched Mesa's VA driver gives every VA-API program the GPU with nothing set.
    /// </summary>
    public const string VaDriverLink = "/usr/lib/x86_64-linux-gnu/dri/vgem_drv_video.so";

    /// <summary>
    /// The patch that lets a compositor, and so the login screen and the whole desktop, render on D3D12. Stock Mesa can't:
    /// D3D12 reports no dmabuf export, so GBM gives a compositor dumb buffers with nothing to render into. The patch
    /// renders a normal texture and copies each finished frame to a dumb buffer, and tries the GPU before llvmpipe.
    /// One per Mesa version a supported distribution ships: Ubuntu 26.04's and Debian 13's.
    /// </summary>
    public static readonly string[] MesaDesktopPatches = ["mesa-26.0.8-d3d12-kms.patch", "mesa-25.0.7-d3d12-kms.patch"];

    public static byte[] MesaDesktopPatch(string file)
    {
        using var s = typeof(LinuxGuestPlan).Assembly.GetManifestResourceStream($"GpuPvmManager.Core.{file}")
                      ?? throw new InvalidOperationException($"{file} isn't in this build.");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    /// <summary>
    /// Builds the patched Mesa from the distribution's own source into its own folder, where a later ld.so.conf entry makes
    /// everything use it. The distribution's packages stay untouched. A boot service selects it only when /dev/dxg exists:
    /// without a GPU it could only fall back to softpipe, so a VM whose GPU was removed goes back to the stock Mesa and its
    /// login screen keeps working. Proven through New VM on Ubuntu 26.04.1 with Mesa 26.0.8; Debian 13's Mesa 25.0.7 has a
    /// port that hasn't run. A Mesa with no patch stops here and setup says so. Reads its patch from /var/tmp/gpupvm.
    /// The same build carries Mesa's VA-API driver, which the boot service hands to libva for a vgem render node, so VA-API
    /// programs reach the video engines through D3D12 with nothing set. Run by hand (not through New VM) on Ubuntu 26.04
    /// with Mesa 26.0.8 on a 7900 XTX: H.264, HEVC and AV1 encode and decode work. Debian 13's patch carries the same
    /// video fixes, applied cleanly to Debian's 25.0.7 source but not built or run.
    /// </summary>
    public static string? BuildDesktop(LinuxFamily f) => f == LinuxFamily.Debian ? DesktopBuildScript.Replace("\r\n", "\n", StringComparison.Ordinal) : null;

    private const string DesktopBuildDependencies = DznBuildDependencies +
        " libglvnd-dev libxxf86vm-dev libxcb-glx0-dev libxcb-dri2-0-dev libxext-dev libxfixes-dev libwayland-egl-backend-dev x11proto-dev" +
        " libva-dev";

    private const string DesktopBuildScript = $$"""
        #!/bin/bash
        set -euo pipefail
        exec > >(tee {{DesktopBuildLog}}) 2>&1
        export DEBIAN_FRONTEND=noninteractive
        APT='apt-get -o DPkg::Lock::Timeout=600'
        WORK=/var/tmp/gpupvm/mesa-desktop
        LISTS=/etc/apt/sources.list.d
        cleanup() { rm -f "$LISTS"/gpupvm-src*; cd /; rm -rf "$WORK"; $APT update -qq || true; }

        build() {
          rm -f "$LISTS"/gpupvm-src*
          trap cleanup EXIT

          echo '=== sources'
          { grep -hE '^deb +(\[[^]]*\] +)?https?:' /etc/apt/sources.list 2>/dev/null || true; } | sed 's/^deb /deb-src /' > "$LISTS/gpupvm-src.list"
          shopt -s nullglob
          for f in "$LISTS"/*.sources; do sed 's/^Types:.*/Types: deb-src/' "$f" > "$LISTS/gpupvm-src-$(basename "$f")"; done
          $APT update -qq

          echo '=== dependencies'
          PKGS=()
          for p in {{DesktopBuildDependencies}}; do
            if apt-cache show "$p" >/dev/null 2>&1; then PKGS+=("$p"); fi
          done
          $APT install -y -q --no-install-recommends "${PKGS[@]}"

          echo '=== source'
          rm -rf "$WORK"; mkdir -p "$WORK"; cd "$WORK"
          $APT source -qq mesa
          cd mesa-*/
          V=${PWD##*/mesa-}
          P=/var/tmp/gpupvm/mesa-$V-d3d12-kms.patch
          if [ ! -f "$P" ]; then echo "The app has no desktop patch for Mesa $V."; exit 1; fi
          patch -p1 --dry-run < "$P"
          patch -p1 < "$P"

          echo '=== configure'
          meson setup build --prefix={{MesaDesktopDir}} --libdir=lib/x86_64-linux-gnu --buildtype=release \
            -Dgallium-drivers=d3d12,softpipe -Dvulkan-drivers= -Dplatforms=x11,wayland \
            -Dllvm=disabled -Dglx=dri -Degl=enabled -Dgbm=enabled -Dopengl=true -Dgles1=disabled -Dgles2=enabled -Dglvnd=enabled \
            -Dvideo-codecs=all -Dvulkan-layers= -Dmicrosoft-clc=disabled -Dgallium-va=enabled

          echo '=== compile'
          ninja -C build

          echo '=== install'
          rm -rf {{MesaDesktopDir}}
          ninja -C build install
          test -f {{MesaDesktopLib}}/libgbm.so.1
          test -e {{MesaDesktopVa}}
          sha256sum < "$P" | cut -d' ' -f1 > {{MesaDesktopDir}}/gpupvm-patch.sha256
        }

        # Rebuilt when the patch for the installed Mesa changes (a build from before this has no record of its patch),
        # and when a build from before VA-API has no VA driver.
        MV=$(dpkg-query -W -f='${Version}' libgl1-mesa-dri 2>/dev/null | sed 's/^[0-9]*://; s/-[^-]*$//' || true)
        WANT=$(sha256sum < /var/tmp/gpupvm/mesa-$MV-d3d12-kms.patch 2>/dev/null | cut -d' ' -f1 || true)
        HAVE=$(cat {{MesaDesktopDir}}/gpupvm-patch.sha256 2>/dev/null || true)
        if [ ! -f {{MesaDesktopLib}}/libgbm.so.1 ] || [ ! -e {{MesaDesktopVa}} ] || [ "$WANT" != "$HAVE" ]; then build; fi

        # VA-API. Hyper-V's DRM device has no render node and no video, so VA-API programs find nothing. vgem gives them a
        # render node; Mesa's VA driver sees a vgem device and opens the GPU through D3D12 (the patch's driver order puts
        # D3D12 first), as WSL does. vgem has no display, so GNOME is told to leave it alone: a running gnome-shell that
        # hotplugs vgem's card and render nodes as secondary GPUs fails both, closes a wrong descriptor and stops drawing
        # (seen on Ubuntu 26.04, mutter 50.1). vgem's parent is a faux device on kernel 7.0 and a platform device before,
        # with no driver to match on, so the rule matches its name; it covers both nodes. The person signing in gets the
        # render group, so programs that aren't part of their desktop session can open the node too.
        cat > /etc/udev/rules.d/61-gpupvm-vgem.rules <<'EOF'
        SUBSYSTEM=="drm", KERNELS=="vgem", TAG+="mutter-device-ignore"
        EOF
        udevadm control --reload || true
        if [ -n "${SUDO_USER:-}" ] && getent group render >/dev/null; then usermod -aG render "$SUDO_USER"; fi

        # A kernel with both Hyper-V display drivers may bind the framebuffer one, which leaves GNOME no DRM device.
        if modinfo hyperv_fb >/dev/null 2>&1 && modinfo hyperv_drm >/dev/null 2>&1; then
          echo 'blacklist hyperv_fb' > /etc/modprobe.d/gpupvm-hyperv.conf
          update-initramfs -u
        fi

        cat > /usr/local/sbin/gpupvm-mesa-select <<'EOF'
        #!/bin/sh
        # GPU-P VM Manager: the patched Mesa only where there's a GPU for it. /dev/dxg can take a moment to appear.
        i=0
        while [ ! -e /dev/dxg ] && [ $i -lt 10 ]; do sleep 1; i=$((i + 1)); done
        if [ -e /dev/dxg ] && [ -f {{MesaDesktopLib}}/libgbm.so.1 ]; then
            echo {{MesaDesktopLib}} > {{MesaDesktopConf}}
        else
            rm -f {{MesaDesktopConf}}
        fi
        # VA-API on the GPU: a vgem render node, and libva's driver for it is the patched Mesa's.
        if [ -e /dev/dxg ] && [ -e {{MesaDesktopVa}} ]; then
            modprobe vgem || true
            ln -sfn {{MesaDesktopVa}} {{VaDriverLink}}
        elif [ -L {{VaDriverLink}} ]; then
            rm -f {{VaDriverLink}}
        fi
        ldconfig
        EOF
        chmod 755 /usr/local/sbin/gpupvm-mesa-select

        cat > /etc/systemd/system/gpupvm-mesa-select.service <<'EOF'
        [Unit]
        Description=Choose the Mesa that matches this machine's GPU
        After=systemd-modules-load.service local-fs.target
        Before=display-manager.service
        [Service]
        Type=oneshot
        ExecStart=/usr/local/sbin/gpupvm-mesa-select
        [Install]
        WantedBy=multi-user.target
        EOF
        ln -sf /etc/systemd/system/gpupvm-mesa-select.service /etc/systemd/system/multi-user.target.wants/gpupvm-mesa-select.service
        systemctl daemon-reload
        /usr/local/sbin/gpupvm-mesa-select

        """;

    /// <summary>
    /// AMD's Linux driver builds GUID with an 8-byte first field, so every D3D12 video request carrying one disagrees with
    /// Microsoft's runtime about its layout and the runtime discards all video, encode included. Its libamdenc64.so also uses
    /// the C++ runtime without listing it, so encode works only in programs that already load libstdc++. The shim in
    /// amdxc64-guid-shim.c fixes both, between the runtime and the driver. Found on a 7900 XTX with 32.0.32015.2008, Ubuntu
    /// 26.04 and WSL's runtime (2026-11-06): ID3D12VideoDevice, the video queues and H.264, HEVC and AV1 encode came up, and a
    /// 1080p H.264 IDR frame encoded with no errors.
    /// </summary>
    public const string AmdGuidShimSource = "amdxc64-guid-shim.c";

    public static byte[] AmdGuidShim() => MesaDesktopPatch(AmdGuidShimSource);

    /// <summary>
    /// Puts the shim in front of each copy of AMD's driver, reading its source from /var/tmp/gpupvm. The real driver stays
    /// beside it as amdxc64.real.so. A sync copies the host's amdxc64.so over the shim, so the marker tells a shim from a
    /// driver and a driver is moved aside again. Other vendors' drivers aren't touched. A subshell, so its early exit when
    /// there's no AMD driver ends only this step.
    /// </summary>
    public static string InstallAmdGuidShim(string staging) =>
        "( set -e; " +
        $"found=$(find {WslDriversDir} -name amdxc64.so -type f); [ -z \"$found\" ] && exit 0; " +
        $"gcc -shared -fPIC -O2 -o {staging}/amdxc64-shim.so {staging}/{AmdGuidShimSource} -ldl; " +
        "for f in $found; do d=${f%/*}; " +
        "if ! grep -aq gpupvm-guid-shim \"$f\"; then mv -f \"$f\" \"$d/amdxc64.real.so\"; fi; " +
        $"install -m 644 {staging}/amdxc64-shim.so \"$f\"; done; " +
        $"rm -f {staging}/amdxc64-shim.so {staging}/{AmdGuidShimSource} )";

    /// <summary>A line of the desktop build's output as progress; the same stages as the Vulkan build.</summary>
    public static (int Percent, string Text)? DesktopBuildStep(string line) =>
        DznBuildStep(line) is { } s ? (s.Percent, s.Text.Replace("the Vulkan driver", "the desktop's GPU driver", StringComparison.Ordinal)) : null;

    /// <summary>What a program with nothing set renders with. D3D12 means the patched Mesa is in use.</summary>
    public const string DesktopProbe = "env -u GALLIUM_DRIVER eglinfo -B -p surfaceless 2>/dev/null | grep -i 'renderer' | head -1 || true";

    /// <summary>What a line of the build's output means for progress; null for a line that doesn't change the stage.</summary>
    public static (int Percent, string Text)? DznBuildStep(string line)
    {
        var compile = Regex.Match(line, @"^\[(\d+)/(\d+)\]");
        if (compile.Success)
        {
            var done = int.Parse(compile.Groups[1].Value, CultureInfo.InvariantCulture);
            var total = int.Parse(compile.Groups[2].Value, CultureInfo.InvariantCulture);
            return total < 20 ? null : (40 + 55 * done / total, $"Compiling the Vulkan driver: {done} of {total}");
        }
        return line switch
        {
            "=== sources" => (2, "Finding Mesa's source"),
            "=== dependencies" => (5, "Installing what Mesa needs to build"),
            "=== source" => (35, "Downloading Mesa's source"),
            "=== configure" => (38, "Configuring the Vulkan driver"),
            "=== install" => (96, "Installing the Vulkan driver"),
            _ => null,
        };
    }

    /// <summary>Asks the Vulkan loader what the driver offers. Needs no display, so it works over SSH.</summary>
    public const string VulkanProbe =
        $"if [ -f {DznIcd} ]; then VK_DRIVER_FILES={DznIcd} vulkaninfo --summary 2>/dev/null | grep -E 'apiVersion|driverName|deviceName' | head -6 || true; fi";

    /// <summary>"Vulkan 1.2" when Dozen is running on a GPU; null when the probe found no such thing.</summary>
    public static string? VulkanOnGpu(string probeOutput)
    {
        var name = Regex.Match(probeOutput, @"deviceName\s*=\s*(.+)");
        var version = Regex.Match(probeOutput, @"apiVersion\s*=\s*(\d+\.\d+)");
        return name.Success && version.Success && probeOutput.Contains("Dozen", StringComparison.Ordinal)
               && !name.Groups[1].Value.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
            ? $"Vulkan {version.Groups[1].Value}"
            : null;
    }

    /// <summary>
    /// What explains a GPU problem in a guest, read as root. Reads only, and each section's failure just shows in the
    /// output. Nothing here prints a password: the app's own commands never put one on a command line.
    /// </summary>
    public const string GuestDiagnostics =
        "echo '=== system'; uname -a; grep PRETTY_NAME /etc/os-release; uptime; df -h /; free -h; " +
        "echo '=== dxgkrnl'; ls -l /dev/dxg /dev/dri 2>&1; lsmod | grep -e dxgkrnl -e hyperv_drm; dkms status 2>&1; " +
        "for f in /var/lib/dkms/dxgkrnl/*/build/make.log; do [ -f \"$f\" ] && { echo \"--- $f\"; tail -30 \"$f\"; }; done; " +
        "dmesg 2>&1 | grep -i -e dxg -e hyperv_drm | tail -60; " +
        $"echo '=== libraries'; ls {WslLibDir} 2>&1; ls {WslDriversDir} 2>&1; cat {WslDriversDir}/GpuPvmManager.json 2>&1; ldconfig -p | grep -e d3d12 -e dxcore; " +
        "echo '=== rendering'; cat /usr/local/bin/gpu-run 2>&1; " + RendererProbe + "; " + VulkanProbe + "; " +
        $"echo '=== vulkan build'; tail -40 {DznBuildLog} 2>&1; tail -40 {DznMesonLog} 2>&1; " +
        $"echo '=== desktop mesa'; cat {MesaDesktopConf} 2>&1; systemctl is-active gpupvm-mesa-select 2>&1; " + DesktopProbe + $"; tail -40 {DesktopBuildLog} 2>&1; " +
        $"echo '=== va-api'; lsmod | grep '^vgem'; ls -l {VaDriverLink} 2>&1; " +
        "for n in /dev/dri/renderD*; do [ -e \"$n\" ] && command -v vainfo >/dev/null && vainfo --display drm --device \"$n\" 2>&1 | grep -a -e 'Driver version' -e VAProfile -e failed | head -30; done; " +
        "echo '=== desktop'; systemctl is-active gdm 2>&1; loginctl list-sessions --no-legend 2>&1; journalctl -b --no-pager -n 40 -t gnome-shell 2>&1; " +
        "echo '=== packages'; grep -a -e ^Start-Date -e ^Commandline /var/log/apt/history.log 2>&1 | cut -c1-160 | tail -30; " +
        "echo '=== crashes'; ls -l /var/crash 2>&1; journalctl -k --no-pager 2>&1 | grep -i ' segfault at ' | tail -20; " +
        "for f in /var/crash/*.crash; do [ -f \"$f\" ] && { echo \"--- $f\"; grep -a -E '^(ExecutablePath|InterpreterPath|Package|Signal|SegvAnalysis|ProcCmdline):' \"$f\" | cut -c1-300; }; done; " +
        "dpkg-query -W meson python3 'python3.*-minimal' 2>&1; true";

    /// <summary>Asks Mesa what D3D12 renders with. Needs no display, so it works over SSH; a failure shows as llvmpipe.</summary>
    public const string RendererProbe = "GALLIUM_DRIVER=d3d12 eglinfo -B -p surfaceless 2>/dev/null | grep -i 'renderer' | head -4 || true";

    /// <summary>True when Mesa is on the GPU, false on the CPU, null when the probe couldn't tell.</summary>
    public static bool? RendersOnGpu(string probeOutput)
    {
        if (string.IsNullOrWhiteSpace(probeOutput)) return null;
        return !probeOutput.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
               && !probeOutput.Contains("softpipe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Source files fetched from the kernel tree: the driver and its UAPI header.</summary>
    public static readonly string[] DxgkrnlSourceFiles =
    [
        "drivers/hv/dxgkrnl/Makefile",
        "drivers/hv/dxgkrnl/dxgadapter.c", "drivers/hv/dxgkrnl/dxgkrnl.h", "drivers/hv/dxgkrnl/dxgmodule.c",
        "drivers/hv/dxgkrnl/dxgprocess.c", "drivers/hv/dxgkrnl/dxgsyncfile.c", "drivers/hv/dxgkrnl/dxgsyncfile.h",
        "drivers/hv/dxgkrnl/dxgvmbus.c", "drivers/hv/dxgkrnl/dxgvmbus.h", "drivers/hv/dxgkrnl/hmgr.c",
        "drivers/hv/dxgkrnl/hmgr.h", "drivers/hv/dxgkrnl/ioctl.c", "drivers/hv/dxgkrnl/misc.c", "drivers/hv/dxgkrnl/misc.h",
        "include/uapi/misc/d3dkmthk.h",
    ];

    public static string RawSourceUrl(string branch, string path) =>
        $"https://raw.githubusercontent.com/microsoft/WSL2-Linux-Kernel/{branch}/{path}";

    public const string BranchesUrl = "https://api.github.com/repos/microsoft/WSL2-Linux-Kernel/branches?per_page=100";
    public const string WslLatestReleaseUrl = "https://api.github.com/repos/microsoft/WSL/releases/latest";

    /// <summary>The x64 WSL MSI from the latest microsoft/WSL release JSON.</summary>
    public static (string Version, string Url)? WslMsi(string releaseJson)
    {
        using var doc = JsonDocument.Parse(releaseJson);
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            if (Regex.IsMatch(name, @"^wsl\.[\d.]+\.x64\.msi$", RegexOptions.IgnoreCase))
                return (tag, a.GetProperty("browser_download_url").GetString() ?? "");
        }
        return null;
    }

    public static readonly string[] WslLibraries = ["libd3d12.so", "libd3d12core.so", "libdxcore.so"];
}
