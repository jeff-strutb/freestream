using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GpuPvmManager.Core.Drivers;

public enum LinuxFamily { Unknown, Debian, Fedora, Arch, Suse }

/// <summary>A Linux guest as /etc/os-release and uname -r describe it.</summary>
public sealed record LinuxGuestInfo(string Id, string IdLike, string PrettyName, string KernelRelease)
{
    public LinuxFamily Family
    {
        get
        {
            var ids = $"{Id} {IdLike}".ToLowerInvariant();
            if (Regex.IsMatch(ids, @"\b(debian|ubuntu)\b")) return LinuxFamily.Debian;
            if (Regex.IsMatch(ids, @"\b(fedora|rhel|centos|rocky|almalinux)\b")) return LinuxFamily.Fedora;
            if (Regex.IsMatch(ids, @"\barch\b")) return LinuxFamily.Arch;
            if (Regex.IsMatch(ids, @"\b(suse|opensuse)\b")) return LinuxFamily.Suse;
            return LinuxFamily.Unknown;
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

/// <summary>Shell commands for a Linux guest, per distribution family. Run with sudo over SSH.</summary>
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
        LinuxFamily.Fedora => "dnf install -y dkms gcc make \"kernel-devel-$(uname -r)\" mesa-dri-drivers mesa-vulkan-drivers mesa-demos",
        LinuxFamily.Arch => "pacman -Sy --noconfirm --needed dkms base-devel linux-headers mesa vulkan-mesa-layers mesa-utils",
        LinuxFamily.Suse => "zypper --non-interactive install dkms gcc make kernel-devel Mesa-dri Mesa-vulkan-device-select Mesa-demo-x",
        _ => throw new NotSupportedException("This Linux distribution isn't supported for GPU setup."),
    };

    /// <summary>Packages a dedicated AMD or Intel GPU needs (in-kernel driver, firmware, Mesa).</summary>
    public static string InstallDedicatedMesa(LinuxFamily f) => f switch
    {
        LinuxFamily.Debian => "export DEBIAN_FRONTEND=noninteractive; apt-get -o DPkg::Lock::Timeout=600 update && apt-get -o DPkg::Lock::Timeout=600 install -y linux-firmware mesa-vulkan-drivers libgl1-mesa-dri mesa-utils vainfo",
        LinuxFamily.Fedora => "dnf install -y linux-firmware mesa-dri-drivers mesa-vulkan-drivers mesa-va-drivers mesa-demos",
        LinuxFamily.Arch => "pacman -Sy --noconfirm --needed linux-firmware mesa vulkan-radeon vulkan-intel mesa-utils",
        LinuxFamily.Suse => "zypper --non-interactive install kernel-firmware-all Mesa-dri Mesa-vulkan-device-select Mesa-demo-x",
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

    /// <summary>Makes a file from Microsoft's tree build outside it. Only dxgkrnl.h changes.</summary>
    public static string PrepareSource(string file, string text)
    {
        if (!file.EndsWith("/dxgkrnl.h", StringComparison.Ordinal)) return text;
        var unix = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!unix.Contains(HyperVInclude, StringComparison.Ordinal))
            throw new InvalidOperationException("dxgkrnl.h has changed: it no longer includes linux/hyperv.h.");
        return unix.Replace(HyperVInclude, HyperVInclude + VmbusGuids.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    /// <summary>
    /// A guest's only DRM device is Hyper-V's display, with no render node, so Mesa falls back to software unless it's
    /// told to use D3D12. That must never reach a compositor: with it, gnome-shell can't lock a front buffer on
    /// Hyper-V's display and the login screen stays black. So nothing here touches the session's environment. It's
    /// set for interactive shells only, which a compositor never starts from, and `gpu-run` starts anything else.
    /// Vulkan follows the same rule, and only where the driver exists: pointing the loader at a missing file leaves a
    /// program with no Vulkan at all. Also removes what an earlier version wrote to the session environment.
    /// </summary>
    public const string EnableD3d12 =
        "set -e; rm -f /etc/environment.d/90-gpupvm-d3d12.conf /etc/profile.d/gpupvm-d3d12.sh '/etc/systemd/user/org.gnome.Shell@wayland.service.d/gpupvm.conf'; " +
        $"printf '#!/bin/sh\\nexport GALLIUM_DRIVER=d3d12\\n[ -f {DznIcd} ] && export VK_DRIVER_FILES={DznIcd}\\nexec \"$@\"\\n' > /usr/local/bin/gpu-run; chmod 755 /usr/local/bin/gpu-run; " +
        "for f in /etc/bash.bashrc /etc/bashrc; do if [ -f \"$f\" ] && ! grep -q gpupvm-d3d12 \"$f\"; then " +
        "echo '[ -n \"$PS1\" ] && export GALLIUM_DRIVER=d3d12 # gpupvm-d3d12' >> \"$f\"; fi; " +
        "if [ -f \"$f\" ] && ! grep -q gpupvm-vulkan \"$f\"; then " +
        $"echo '[ -n \"$PS1\" ] && [ -f {DznIcd} ] && export VK_DRIVER_FILES={DznIcd} # gpupvm-vulkan' >> \"$f\"; fi; done";

    /// <summary>The Vulkan driver's manifest. /opt keeps it apart from the distribution's Mesa, which stays untouched.</summary>
    public const string DznIcd = "/opt/mesa-dzn/share/vulkan/icd.d/dzn_icd.x86_64.json";

    public const string DznBuildLog = "/var/log/gpupvm-dzn.log";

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
        cleanup() { rm -f "$LISTS"/gpupvm-src*; rm -rf "$WORK"; $APT update -qq || true; }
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
