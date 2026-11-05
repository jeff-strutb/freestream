using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GpuPvmManager.Core.Deploy;

/// <summary>The installer on an ISO, which decides how it can be automated.</summary>
public enum LinuxInstaller { Unsupported, Subiquity, DebianInstaller, Anaconda, AutoYast }

/// <summary>What was found on an ISO.</summary>
/// <param name="Name">The distribution, from the ISO's own label.</param>
/// <param name="Reason">Why it can't install silently; empty when it can.</param>
/// <param name="RepoOnMedia">The ISO carries its packages (Anaconda).</param>
/// <param name="FedoraRelease">The Fedora release of a network install ISO, for its mirror list.</param>
/// <param name="DesktopImage">The ISO copies a prebuilt desktop image, which is far faster than installing packages.</param>
public sealed record LinuxIsoInfo(
    LinuxInstaller Installer,
    string Name,
    string Reason = "",
    bool RepoOnMedia = false,
    string? FedoraRelease = null,
    bool DesktopImage = false)
{
    public bool CanInstallSilently => Installer != LinuxInstaller.Unsupported;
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
    public static LinuxIsoInfo Detect(IsoImage iso)
    {
        var label = iso.ReadText(".disk/info")?.Split('\n')[0].Trim();
        var name = string.IsNullOrEmpty(label) ? iso.VolumeId : label;

        if (iso.Exists("casper/vmlinuz") && iso.Exists("casper/install-sources.yaml"))
            return new LinuxIsoInfo(LinuxInstaller.Subiquity, name,
                DesktopImage: iso.ReadText("casper/install-sources.yaml")!.Contains("variant: desktop", StringComparison.Ordinal));
        if (iso.Exists("install.amd/vmlinuz") && iso.Exists("boot/grub/grub.cfg"))
            return new LinuxIsoInfo(LinuxInstaller.DebianInstaller, name);
        if (iso.Exists("images/pxeboot/vmlinuz") && iso.Exists("images/install.img"))
        {
            var onMedia = iso.Exists("repodata") || iso.Exists("BaseOS/repodata") || iso.Exists("Packages");
            var discInfo = iso.ReadText(".discinfo")?.Split('\n');
            var fedora = iso.VolumeId.StartsWith("Fedora", StringComparison.OrdinalIgnoreCase);
            if (!onMedia && !fedora)
                return new LinuxIsoInfo(LinuxInstaller.Unsupported, name, "This network install ISO doesn't say where its packages are. Use its full DVD ISO.");
            return new LinuxIsoInfo(LinuxInstaller.Anaconda, name, "", onMedia, fedora && !onMedia ? discInfo?.ElementAtOrDefault(1)?.Trim() : null);
        }
        if (iso.Exists("boot/x86_64/loader/linux") && iso.Exists("boot/x86_64/loader/initrd") && !iso.Exists("LiveOS/squashfs.img"))
            return new LinuxIsoInfo(LinuxInstaller.AutoYast, name, RepoOnMedia: iso.Exists("repodata"));

        if (iso.Exists("LiveOS/squashfs.img"))
            return new LinuxIsoInfo(LinuxInstaller.Unsupported, name, "This is a live desktop ISO with no automated installer, so it will be attached for you to install by hand.");
        return new LinuxIsoInfo(LinuxInstaller.Unsupported, name,
            "Its installer has no way to run unattended, so it will be attached for you to install by hand.");
    }
}

/// <summary>
/// Builds each installer's answer file. Evidence, from each installer's documentation and the real ISOs:
/// Subiquity asks "Continue with autoinstall?" unless "autoinstall" is on the kernel command line, and reads a
/// CIDATA volume. debian-installer loads /preseed.cfg from its initrd with no option, so GRUB adds a second initrd
/// from the seed. Anaconda's initrd fetches /ks.cfg from any volume labelled OEMDRV with no option. AutoYaST takes
/// autoyast=label://. Each one powers the VM off when it finishes, which is how the app knows it's done.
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
    public static string InstallAddressReport(string root)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s.Replace("\r\n", "\n")));
        return $"mkdir -p {root}/usr/local/sbin {root}/etc/systemd/system/multi-user.target.wants; "
               + $"echo {B64(ReportScript)} | base64 -d > {root}/usr/local/sbin/gpupvm-ip; "
               + $"chmod 755 {root}/usr/local/sbin/gpupvm-ip; "
               + $"echo {B64(ReportUnit)} | base64 -d > {root}/etc/systemd/system/gpupvm-ip.service; "
               + $"ln -sf /etc/systemd/system/gpupvm-ip.service {root}/etc/systemd/system/multi-user.target.wants/gpupvm-ip.service";
    }

    public const string DebianSeedLabel = "GPUPVMSEED";
    private const string DebianSeedFile = "preseed.img";

    public static LinuxInstallPlan Build(LinuxIsoInfo iso, LinuxAccount a, string currentMenu = "") => iso.Installer switch
    {
        LinuxInstaller.Subiquity => Subiquity(iso, a, currentMenu),
        LinuxInstaller.DebianInstaller => Debian(a, currentMenu),
        LinuxInstaller.Anaconda => Anaconda(iso, a),
        LinuxInstaller.AutoYast => AutoYast(iso, a, currentMenu),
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
        (LinuxInstaller.Anaconda, true) => 10UL << 30,
        (LinuxInstaller.AutoYast, true) => 9UL << 30,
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
        LinuxInstaller.AutoYast => "EFI/BOOT/grub.cfg",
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
        var tasks = a.Desktop ? "standard, ssh-server, gnome-desktop" : "standard, ssh-server";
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
            d-i partman-auto/method string regular
            d-i partman-auto/choose_recipe select atomic
            d-i partman-partitioning/choose_label string gpt
            d-i partman-partitioning/default_label string gpt
            d-i partman-partitioning/confirm_write_new_label boolean true
            d-i partman/choose_partition select finish
            d-i partman/confirm boolean true
            d-i partman/confirm_nooverwrite boolean true
            d-i apt-setup/cdrom/set-first boolean false
            d-i apt-setup/disable-cdrom-entries boolean true
            d-i tasksel/first multiselect {{tasks}}
            d-i pkgsel/include string openssh-server sudo
            d-i pkgsel/upgrade select none
            popularity-contest popularity-contest/participate boolean false
            d-i grub-installer/only_debian boolean true
            d-i grub-installer/bootdev string default
            d-i grub-installer/force-efi-extra-removable boolean true
            d-i preseed/late_command string {{InstallAddressReport("/target")}}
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

    private static LinuxInstallPlan Anaconda(LinuxIsoInfo iso, LinuxAccount a)
    {
        var source = iso.RepoOnMedia
            ? "cdrom"
            : $"url --mirrorlist=\"https://mirrors.fedoraproject.org/mirrorlist?repo=fedora-{iso.FedoraRelease}&arch=x86_64\"";
        var fedora = iso.Name.StartsWith("Fedora", StringComparison.OrdinalIgnoreCase);
        var environment = !a.Desktop
            ? "@core"
            : fedora ? "@^workstation-product-environment" : "@^graphical-server-environment";
        var ks = $"""
            text --non-interactive
            lang {a.Locale}
            keyboard us
            timezone {a.TimeZone} --utc
            {KickstartNetwork(a)}
            rootpw --lock
            user --name={a.UserName} --groups=wheel --iscrypted --password={a.PasswordHash}
            firewall --enabled --ssh
            services --enabled=sshd
            {source}
            bootloader
            zerombr
            clearpart --all --initlabel
            autopart
            poweroff

            %packages --ignoremissing
            {environment}
            openssh-server
            %end

            %post
            {InstallAddressReport("")}
            %end

            """;
        return new LinuxInstallPlan("OEMDRV", new Dictionary<string, byte[]> { ["ks.cfg"] = Utf8(ks.Replace("\r\n", "\n")) },
            null, null, !iso.RepoOnMedia);
    }

    private static LinuxInstallPlan AutoYast(LinuxIsoInfo iso, LinuxAccount a, string menu)
    {
        var (kernel, _, initrd) = FindInstallEntry(menu);
        XNamespace y = "http://www.suse.com/1.0/yast2ns";
        XNamespace c = "http://www.suse.com/1.0/configns";
        XAttribute Type(string t) => new(c + "type", t);
        XElement Bool(string name, bool v) => new(y + name, Type("boolean"), v ? "true" : "false");
        XElement User(string name) => new(y + "user",
            new XElement(y + "username", name),
            new XElement(y + "user_password", a.PasswordHash),
            Bool("encrypted", true));

        var patterns = new XElement(y + "patterns", Type("list"), new XElement(y + "pattern", "base"));
        if (a.Desktop) patterns.Add(new XElement(y + "pattern", "gnome"));
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement(y + "profile",
                new XAttribute(XNamespace.Xmlns + "config", c),
                new XElement(y + "general", new XElement(y + "mode",
                    Bool("confirm", false),
                    Bool("second_stage", false),
                    Bool("final_halt", true))),
                new XElement(y + "language", new XElement(y + "language", a.Locale.Split('.')[0])),
                new XElement(y + "timezone", new XElement(y + "hwclock", "UTC"), new XElement(y + "timezone", a.TimeZone)),
                new XElement(y + "keyboard", new XElement(y + "keymap", "english-us")),
                new XElement(y + "networking",
                    new XElement(y + "dns", new XElement(y + "hostname", Host(a))),
                    Bool("keep_install_network", true)),
                new XElement(y + "partitioning", Type("list"), new XElement(y + "drive",
                    Bool("initialize", true),
                    new XElement(y + "use", "all"))),
                new XElement(y + "software",
                    patterns,
                    new XElement(y + "packages", Type("list"), new XElement(y + "package", "openssh"), new XElement(y + "package", "sudo"))),
                new XElement(y + "services-manager", new XElement(y + "services",
                    new XElement(y + "enable", Type("list"), new XElement(y + "service", "sshd")))),
                new XElement(y + "firewall",
                    Bool("enable_firewall", true),
                    new XElement(y + "default_zone", "public"),
                    new XElement(y + "zones", Type("list"), new XElement(y + "zone",
                        new XElement(y + "name", "public"),
                        new XElement(y + "services", Type("list"), new XElement(y + "service", "ssh"))))),
                new XElement(y + "scripts", new XElement(y + "chroot-scripts", Type("list"), new XElement(y + "script",
                    new XElement(y + "chrooted", new XAttribute(c + "type", "boolean"), "true"),
                    new XElement(y + "filename", "gpupvm-ip"),
                    new XElement(y + "source", InstallAddressReport(""))))),
                new XElement(y + "users", Type("list"), User("root"), User(a.UserName))));
        var xml = new StringBuilder();
        using (var w = new Utf8Writer(xml)) doc.Save(w);
        var newMenu = "search --no-floppy --file /boot/x86_64/efi --set\nset timeout=0\nmenuentry 'Installation' {\n"
                      + $" linux {kernel} splash=silent autoyast=label://OEMDRV/autoinst.xml {(a.Network is { } ip ? $"ifcfg=eth0={ip.Cidr},{ip.Gateway},{ip.Dns[0]}" : "netsetup=dhcp")}\n initrd {initrd}\n}}\n";
        return new LinuxInstallPlan("OEMDRV", new Dictionary<string, byte[]> { ["autoinst.xml"] = Utf8(xml.ToString()) },
            MenuPath(LinuxInstaller.AutoYast), newMenu, NeedsNetwork: !iso.RepoOnMedia);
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

    private static string KickstartNetwork(LinuxAccount a) => a.Network is { } ip
        ? $"network --device=link --bootproto=static --ip={ip.Address} --netmask={ip.Netmask} --gateway={ip.Gateway} --nameserver={string.Join(',', ip.Dns)} --activate --hostname={Host(a)}"
        : $"network --bootproto=dhcp --activate --hostname={Host(a)}";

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

    private sealed class Utf8Writer(StringBuilder sb) : StringWriter(sb)
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }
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
