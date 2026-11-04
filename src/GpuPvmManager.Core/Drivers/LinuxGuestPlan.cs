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
        LinuxFamily.Debian => "export DEBIAN_FRONTEND=noninteractive; apt-get update && apt-get install -y dkms build-essential \"linux-headers-$(uname -r)\" mesa-utils mesa-vulkan-drivers libgl1-mesa-dri vainfo",
        LinuxFamily.Fedora => "dnf install -y dkms gcc make \"kernel-devel-$(uname -r)\" mesa-dri-drivers mesa-vulkan-drivers mesa-demos",
        LinuxFamily.Arch => "pacman -Sy --noconfirm --needed dkms base-devel linux-headers mesa vulkan-mesa-layers mesa-utils",
        LinuxFamily.Suse => "zypper --non-interactive install dkms gcc make kernel-devel Mesa-dri Mesa-vulkan-device-select Mesa-demo-x",
        _ => throw new NotSupportedException("This Linux distribution isn't supported for GPU setup."),
    };

    /// <summary>Packages a dedicated AMD or Intel GPU needs (in-kernel driver, firmware, Mesa).</summary>
    public static string InstallDedicatedMesa(LinuxFamily f) => f switch
    {
        LinuxFamily.Debian => "export DEBIAN_FRONTEND=noninteractive; apt-get update && apt-get install -y linux-firmware mesa-vulkan-drivers libgl1-mesa-dri mesa-utils vainfo",
        LinuxFamily.Fedora => "dnf install -y linux-firmware mesa-dri-drivers mesa-vulkan-drivers mesa-va-drivers mesa-demos",
        LinuxFamily.Arch => "pacman -Sy --noconfirm --needed linux-firmware mesa vulkan-radeon vulkan-intel mesa-utils",
        LinuxFamily.Suse => "zypper --non-interactive install kernel-firmware-all Mesa-dri Mesa-vulkan-device-select Mesa-demo-x",
        _ => throw new NotSupportedException("This Linux distribution isn't supported for GPU setup."),
    };

    /// <summary>dkms.conf for the dxgkrnl source tree placed at /usr/src/dxgkrnl-&lt;version&gt;.</summary>
    public static string DkmsConf(string version) =>
        $"PACKAGE_NAME=\"{DkmsName}\"\nPACKAGE_VERSION=\"{version}\"\nBUILT_MODULE_NAME[0]=\"dxgkrnl\"\n" +
        "DEST_MODULE_LOCATION[0]=\"/kernel/drivers/hv/dxgkrnl/\"\nAUTOINSTALL=\"yes\"\n" +
        "MAKE[0]=\"make -C ${kernel_source_dir} M=${dkms_tree}/${PACKAGE_NAME}/${PACKAGE_VERSION}/build CONFIG_DXGKRNL=m EXTRA_CFLAGS='-I${dkms_tree}/${PACKAGE_NAME}/${PACKAGE_VERSION}/build/include -D_MAIN_KERNEL_' modules\"\n" +
        "CLEAN=\"make -C ${kernel_source_dir} M=${dkms_tree}/${PACKAGE_NAME}/${PACKAGE_VERSION}/build clean\"\n";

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
