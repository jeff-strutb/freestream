using System.Text;
using System.Text.RegularExpressions;

namespace GpuPvmManager.Core.Deploy;

/// <summary>The installer on an ISO, which decides how it can be automated.</summary>
/// <remarks>Unsupported attaches for a manual install. Refused is a distribution the app can't build the GPU drivers on.</remarks>
public enum LinuxInstaller { Unsupported, Subiquity, DebianInstaller, Refused }

/// <summary>What was found on an ISO.</summary>
/// <param name="Name">The distribution, from the ISO's own label.</param>
/// <param name="Reason">Why it can't install silently; empty when it can.</param>
/// <param name="DesktopImage">The ISO copies a prebuilt desktop image, which is far faster than installing packages.</param>
public sealed record LinuxIsoInfo(
    LinuxInstaller Installer,
    string Name,
    string Reason = "",
    bool DesktopImage = false)
{
    public bool CanInstallSilently => Installer is LinuxInstaller.Subiquity or LinuxInstaller.DebianInstaller;
}

public sealed record LinuxAccount(
    string ComputerName,
    string UserName,
    string PasswordHash,
    string TimeZone = "Etc/UTC",
    string Locale = "en_US.UTF-8",
    bool Desktop = true,
    StaticIp? Network = null);

/// <summary>What the VM needs to install by itself.</summary>
/// <param name="SeedLabel">Volume label of the seed ISO; the installers find it by this.</param>
/// <param name="SeedFiles">Files on the seed ISO.</param>
/// <param name="MenuPath">The boot menu to replace in a copy of the ISO; null leaves the ISO unmodified.</param>
/// <param name="Menu">The replacement boot menu.</param>
/// <param name="NeedsNetwork">Packages come from the internet during the install.</param>
public sealed record LinuxInstallPlan(
    string SeedLabel,
    IReadOnlyDictionary<string, byte[]> SeedFiles,
    string? MenuPath,
    string? Menu,
    bool NeedsNetwork);

/// <summary>Recognizes the installer on a Linux ISO from files it can't exist without.</summary>
public static class LinuxIsoDetector
{
    private const string NoGpuDrivers = "The app can only build the GPU drivers on Ubuntu and Debian, so it doesn't support this distribution.";

    public static LinuxIsoInfo Detect(IsoImage iso)
    {
        var label = iso.ReadText(".disk/info")?.Split('\n')[0].Trim();
        var name = string.IsNullOrEmpty(label) ? iso.VolumeId : label;

        if (iso.Exists("casper/vmlinuz") && iso.Exists("casper/install-sources.yaml"))
            return new LinuxIsoInfo(LinuxInstaller.Subiquity, name,
                DesktopImage: iso.ReadText("casper/install-sources.yaml")!.Contains("variant: desktop", StringComparison.Ordinal));
        if (iso.Exists("install.amd/vmlinuz") && iso.Exists("boot/grub/grub.cfg"))
            return new LinuxIsoInfo(LinuxInstaller.DebianInstaller, name);
        // Fedora and the RHEL family, Fedora's live ISOs, openSUSE and Arch.
        if (iso.Exists("images/pxeboot/vmlinuz") || iso.Exists("LiveOS/squashfs.img") || iso.Exists("boot/x86_64/loader/linux") || iso.Exists("arch/boot/x86_64/vmlinuz-linux"))
            return new LinuxIsoInfo(LinuxInstaller.Refused, name, NoGpuDrivers);
        return new LinuxIsoInfo(LinuxInstaller.Unsupported, name,
            "Its installer has no way to run unattended, so it will be attached for you to install by hand.");
    }
}

/// <summary>
/// Builds each installer's answer file. Evidence, from each installer's documentation and the real ISOs:
/// Subiquity asks "Continue with autoinstall?" unless "autoinstall" is on the kernel command line, and reads a
/// CIDATA volume. debian-installer loads /preseed.cfg from its initrd with no option, so GRUB adds a second initrd
/// from the seed. Each one powers the VM off when it finishes, which is how the app knows it's done.
/// </summary>
public static partial class LinuxAutoinstall
{
    private const string ReportScript = """
        #!/bin/sh
        # Tells GPU-P VM Manager this machine's address. Hyper-V can't: Data Exchange is off. The app removes this.
        i=0
        while [ $i -lt 120 ]; do
            a=$(ip -4 -o route get 1.1.1.1 2>/dev/null | sed -n 's/.* src \([0-9.]*\).*/\1/p')
            [ -n "$a" ] && echo "GPUPVM-IP $a" > /dev/ttyS0
            i=$((i + 1))
            sleep 5
        done

        """;

    private const string ReportUnit = """
        [Unit]
        Description=Report this machine's address to GPU-P VM Manager
        After=network-online.target
        [Service]
        ExecStart=/usr/local/sbin/gpupvm-ip
        [Install]
        WantedBy=multi-user.target

        """;

    /// <summary>Removes the address report once the app has what it needs.</summary>
    public const string RemoveAddressReport =
        "rm -f /etc/systemd/system/multi-user.target.wants/gpupvm-ip.service /etc/systemd/system/gpupvm-ip.service /usr/local/sbin/gpupvm-ip";

    /// <summary>
    /// A shell command that installs the address report under <paramref name="root"/> (/target from an installer, empty
    /// in a chroot). Base64 and a plain symlink, so it survives every installer's quoting and needs no running systemd.
    /// </summary>
    public static string InstallAddressReport(string root, string decode = "base64 -d")
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s.Replace("\r\n", "\n")));
        return $"mkdir -p {root}/usr/local/sbin {root}/etc/systemd/system/multi-user.target.wants; "
               + $"echo {B64(ReportScript)} | {decode} > {root}/usr/local/sbin/gpupvm-ip; "
               + $"chmod 755 {root}/usr/local/sbin/gpupvm-ip; "
               + $"echo {B64(ReportUnit)} | {decode} > {root}/etc/systemd/system/gpupvm-ip.service; "
               + $"ln -sf /etc/systemd/system/gpupvm-ip.service {root}/etc/systemd/system/multi-user.target.wants/gpupvm-ip.service";
    }

    public const string DebianSeedLabel = "GPUPVMSEED";
    private const string DebianSeedFile = "preseed.img";

    /// <summary>The installer's own environment is minimal, so this uses the installed system's base64.</summary>
    private const string DebianDecode = "chroot /target base64 -d";

    /// <summary>
    /// Before the base system goes in. The installer's keyboard step doesn't run in this mode, so /etc/default/keyboard is
    /// never made, and console-setup's base-installer hook stops at copying it, before it marks the keyboard questions as seen
    /// in the target. keyboard-configuration, pulled in with the desktop, then asks for a layout at critical priority. With this
    /// file the hook finishes. apt-cdrom tries every drive and fails on the seed, which has served its purpose by now, so every
    /// drive but the installer's goes away.
    /// </summary>
    private const string DebianEarlyCommand =
        "mkdir -p /etc/default; k=/etc/default/keyboard; echo XKBMODEL=pc105 > $k; echo XKBLAYOUT=us >> $k; echo XKBVARIANT= >> $k; " +
        "echo XKBOPTIONS= >> $k; echo BACKSPACE=guess >> $k; " +
        "c=$(grep ' /cdrom ' /proc/mounts | cut -d' ' -f1); " +
        "if [ -n \"$c\" ]; then for s in /sys/block/sr*; do [ \"/dev/${s##*/}\" = \"$c\" ] || echo 1 > \"$s/device/delete\"; done; fi";

    public static LinuxInstallPlan Build(LinuxIsoInfo iso, LinuxAccount a, string currentMenu = "") => iso.Installer switch
    {
        LinuxInstaller.Subiquity => Subiquity(iso, a, currentMenu),
        LinuxInstaller.DebianInstaller => Debian(a, currentMenu),
        _ => throw new InvalidOperationException(iso.Reason),
    };

    /// <summary>
    /// About how large the virtual disk ends up, for the progress estimate. Estimates until they're calibrated
    /// against real installs; the app logs each install's final size.
    /// </summary>
    public static ulong ExpectedDiskBytes(LinuxInstaller installer, bool desktop) => (installer, desktop) switch
    {
        (LinuxInstaller.Subiquity, true) => 10UL << 30,
        (LinuxInstaller.Subiquity, false) => 6UL << 30,
        (LinuxInstaller.DebianInstaller, true) => 8UL << 30,
        _ => 4UL << 30,
    };

    /// <summary>A POSIX locale from a culture name; anything unusual falls back to en_US.</summary>
    public static string LocaleFor(string culture) =>
        CultureName().IsMatch(culture) ? culture.Replace('-', '_') + ".UTF-8" : "en_US.UTF-8";

    /// <summary>The boot menu file each installer's GRUB reads under UEFI; null when it stays unmodified.</summary>
    public static string? MenuPath(LinuxInstaller installer) => installer switch
    {
        LinuxInstaller.Subiquity or LinuxInstaller.DebianInstaller => "boot/grub/grub.cfg",
        _ => null,
    };

    /// <summary>The kernel, initrd and options of the text-mode install entry in a GRUB menu.</summary>
    public static (string Kernel, string Options, string Initrd) FindInstallEntry(string menu)
    {
        foreach (Match m in MenuEntry().Matches(menu))
        {
            if (!m.Groups["title"].Value.Contains("install", StringComparison.OrdinalIgnoreCase)) continue;
            var body = m.Groups["body"].Value;
            var linux = LinuxLine().Match(body);
            var initrd = InitrdLine().Match(body);
            if (!linux.Success || !initrd.Success || initrd.Groups["path"].Value.Contains("gtk", StringComparison.Ordinal)) continue;
            return (linux.Groups["path"].Value, linux.Groups["options"].Value.Trim(), initrd.Groups["path"].Value);
        }
        throw new InvalidOperationException("This ISO's boot menu has no install entry.");
    }

    private static LinuxInstallPlan Subiquity(LinuxIsoInfo iso, LinuxAccount a, string menu)
    {
        var addDesktop = a.Desktop && !iso.DesktopImage;
        var (kernel, _, initrd) = FindInstallEntry(menu);
        var user = new StringBuilder("#cloud-config\nautoinstall:\n  version: 1\n")
            // The installer's own events, out through COM1 to the app. Failing here costs only the detail.
            .Append("  early-commands:\n")
            .Append("    - sh -c 'setsid sh -c \"journalctl -f -o cat | grep --line-buffered subiquity > /dev/ttyS0\" >/dev/null 2>&1 &'\n")
            .Append($"  locale: {a.Locale}\n")
            .Append("  keyboard:\n    layout: us\n")
            .Append($"  timezone: {a.TimeZone}\n")
            .Append("  identity:\n")
            .Append($"    hostname: {Host(a)}\n")
            .Append($"    realname: {a.UserName}\n")
            .Append($"    username: {a.UserName}\n")
            .Append($"    password: '{a.PasswordHash}'\n")
            .Append("  ssh:\n    install-server: true\n    allow-pw: true\n")
            .Append("  storage:\n    layout:\n      name: lvm\n      match:\n        size: largest\n");
        if (a.Network is { } ip)
            user.Append("  network:\n    version: 2\n    ethernets:\n      primary:\n        match:\n          name: e*\n")
                .Append("        dhcp4: false\n")
                .Append($"        addresses: [{ip.Cidr}]\n")
                .Append($"        routes:\n          - to: default\n            via: {ip.Gateway}\n")
                .Append($"        nameservers:\n          addresses: [{string.Join(", ", ip.Dns)}]\n");
        if (addDesktop) user.Append("  packages:\n    - ubuntu-desktop-minimal\n");
        user.Append("  late-commands:\n").Append($"    - sh -c '{InstallAddressReport("/target")}'\n");
        user.Append("  shutdown: poweroff\n");
        var meta = $"instance-id: {Guid.NewGuid():N}\nlocal-hostname: {Host(a)}\n";
        var files = new Dictionary<string, byte[]> { ["user-data"] = Utf8(user.ToString()), ["meta-data"] = Utf8(meta) };
        // fsck.mode=skip: the media check reports a changed menu on some releases. md5sum.txt is updated as well.
        var newMenu = $"set timeout=0\nmenuentry \"Install\" {{\n linux {kernel} autoinstall fsck.mode=skip ---\n initrd {initrd}\n}}\n";
        return new LinuxInstallPlan("CIDATA", files, MenuPath(LinuxInstaller.Subiquity), newMenu, addDesktop);
    }

    private static LinuxInstallPlan Debian(LinuxAccount a, string menu)
    {
        var (kernel, _, initrd) = FindInstallEntry(menu);
        var tasks = a.Desktop ? "standard, ssh-server, desktop, gnome-desktop" : "standard, ssh-server";
        var preseed = $$"""
            d-i debian-installer/locale string {{a.Locale.Split('.')[0]}}
            d-i keyboard-configuration/xkb-keymap select us
            d-i netcfg/choose_interface select auto
            {{DebianNetwork(a.Network)}}d-i netcfg/get_hostname string {{Host(a)}}
            d-i netcfg/hostname string {{Host(a)}}
            d-i netcfg/get_domain string local
            d-i mirror/country string manual
            d-i mirror/http/hostname string deb.debian.org
            d-i mirror/http/directory string /debian
            d-i mirror/http/proxy string
            d-i passwd/root-login boolean false
            d-i passwd/user-fullname string {{a.UserName}}
            d-i passwd/username string {{a.UserName}}
            d-i passwd/user-password-crypted password {{a.PasswordHash}}
            d-i clock-setup/utc boolean true
            d-i time/zone string {{a.TimeZone}}
            d-i clock-setup/ntp boolean true
            d-i partman/early_command string {{DebianEarlyCommand}}
            d-i partman-auto/method string regular
            d-i partman-auto/choose_recipe select atomic
            d-i partman-partitioning/choose_label string gpt
            d-i partman-partitioning/default_label string gpt
            d-i partman-partitioning/confirm_write_new_label boolean true
            d-i partman/choose_partition select finish
            d-i partman/confirm boolean true
            d-i partman/confirm_nooverwrite boolean true
            d-i apt-setup/cdrom/set-first boolean false
            d-i apt-setup/cdrom/set-next boolean false
            d-i apt-setup/cdrom/set-failed boolean false
            d-i apt-setup/cdrom/failed note
            d-i apt-setup/disable-cdrom-entries boolean true
            d-i apt-setup/use_mirror boolean true
            d-i apt-setup/services-select multiselect security, updates
            tasksel tasksel/first multiselect {{tasks}}
            d-i pkgsel/include string openssh-server sudo
            d-i pkgsel/upgrade select full-upgrade
            popularity-contest popularity-contest/participate boolean false
            d-i grub-installer/only_debian boolean true
            d-i grub-installer/bootdev string default
            d-i grub-installer/force-efi-extra-removable boolean true
            d-i preseed/late_command string {{InstallAddressReport("/target", DebianDecode)}}
            d-i finish-install/reboot_in_progress note
            d-i debian-installer/exit/poweroff boolean true

            """;
        var cpio = Cpio.Build(new Dictionary<string, byte[]> { ["preseed.cfg"] = Utf8(preseed.Replace("\r\n", "\n")) });
        var newMenu = "set timeout=0\nmenuentry 'Install' {\n"
                      + $" search --no-floppy --label --set=gpupvm {DebianSeedLabel}\n"
                      + $" linux {kernel} auto=true priority=critical --- quiet\n"
                      + $" initrd {initrd} ($gpupvm)/{DebianSeedFile}\n}}\n";
        return new LinuxInstallPlan(DebianSeedLabel, new Dictionary<string, byte[]> { [DebianSeedFile] = cpio },
            MenuPath(LinuxInstaller.DebianInstaller), newMenu, NeedsNetwork: true);
    }

    private static string DebianNetwork(StaticIp? ip) => ip is null ? "" : $"""
        d-i netcfg/disable_autoconfig boolean true
        d-i netcfg/dhcp_failed note
        d-i netcfg/dhcp_options select Configure network manually
        d-i netcfg/get_ipaddress string {ip.Address}
        d-i netcfg/get_netmask string {ip.Netmask}
        d-i netcfg/get_gateway string {ip.Gateway}
        d-i netcfg/get_nameservers string {string.Join(' ', ip.Dns)}
        d-i netcfg/confirm_static boolean true

        """.Replace("\r\n", "\n");

    private static string Host(LinuxAccount a) => UnattendBuilder.SanitizeComputerName(a.ComputerName).ToLowerInvariant();
    private static byte[] Utf8(string s) => new UTF8Encoding(false).GetBytes(s);

    [GeneratedRegex(@"menuentry\b[^\n""']*(?:""|')(?<title>[^""']*)(?:""|')[^{\n]*\{(?<body>.*?)^\s*\}", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex MenuEntry();
    [GeneratedRegex(@"^[a-z]{2}-[A-Z]{2}$")]
    private static partial Regex CultureName();
    [GeneratedRegex(@"^\s*linux(?:efi)?\s+(?<path>\S+)(?<options>[^\n]*)", RegexOptions.Multiline)]
    private static partial Regex LinuxLine();
    [GeneratedRegex(@"^\s*initrd(?:efi)?\s+(?<path>\S+)", RegexOptions.Multiline)]
    private static partial Regex InitrdLine();
}

/// <summary>Account rules shared by both operating systems.</summary>
public static partial class GuestAccount
{
    private static readonly string[] ReservedLinux = ["root", "daemon", "bin", "sys", "sync", "nobody", "admin", "sudo", "wheel", "adm", "users"];

    public static string? ValidateWindowsName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 20 || name.IndexOfAny(['\\', '/', '"', '[', ']', ':', '|', '<', '>', '+', '=', ';', ',', '?', '*', '@']) >= 0)
            return "Enter a valid username: up to 20 characters, without \\ / \" [ ] : | < > + = ; , ? * @.";
        return string.Equals(name, "Administrator", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Guest", StringComparison.OrdinalIgnoreCase)
            ? $"{name} is a built-in Windows account. Choose another username."
            : null;
    }

    public static string? ValidateLinuxName(string name)
    {
        if (!LinuxName().IsMatch(name))
            return "Enter a valid username: lowercase letters, digits, - and _, starting with a letter, up to 32 characters.";
        return ReservedLinux.Contains(name) ? $"{name} is reserved by Linux. Choose another username." : null;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9_-]{0,31}$")]
    private static partial Regex LinuxName();
}
