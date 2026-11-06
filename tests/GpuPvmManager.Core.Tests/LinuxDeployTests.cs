using System.Security.Cryptography;
using System.Text;
using GpuPvmManager.Core.Deploy;

namespace GpuPvmManager.Core.Tests;

/// <summary>Boot menus and release feeds are real captures from the 2026-11-04 releases; hashes come from OpenSSL.</summary>
public class LinuxDeployTests
{
    private static string Fixture(string name) => File.ReadAllText(TestData.FixturePath(name));
    private static readonly LinuxAccount Account = new("Test-VM_1", "jeff", "$6$abcdefgh$hash", "America/New_York", "en_US.UTF-8", Desktop: true);
    private static string Text(LinuxInstallPlan plan, string file) => Encoding.UTF8.GetString(plan.SeedFiles[file]);

    // openssl passwd -6 -salt <salt> <password>
    [Theory]
    [InlineData("Hello world!", "saltstring", "$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1")]
    [InlineData("x", "./", "$6$./$3jrfwNWEnLt8C9zEfHlvTQ/epLCdSGyE3g1OAJSALpMthN7QSVklveFhA6bioFjYYqvWMIK.dvG/VPsM4gE.H1")]
    [InlineData("päss wörd with a long long long long long long long long long long long long long long passphrase", "0123456789abcdef",
        "$6$0123456789abcdef$PVOyr22SyWrbUZTujMSTlzSo98UtM32AiF9cIZIjY8OKMLSmBIXAJD7Uo.CldVChKbG15VmwVaZrjYauZQym2.")]
    public void Sha512_crypt_matches_openssl(string password, string salt, string expected) =>
        Assert.Equal(expected, Sha512Crypt.Hash(password, salt));

    [Fact]
    public void Each_hash_gets_its_own_salt() =>
        Assert.NotEqual(Sha512Crypt.Hash("secret"), Sha512Crypt.Hash("secret"));

    [Fact]
    public void Seed_iso_round_trips_through_joliet_with_its_label()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["user-data"] = Encoding.UTF8.GetBytes("#cloud-config\n"),
            ["meta-data"] = new byte[5000],
        };
        using var s = new MemoryStream(SeedIso.Build("CIDATA", files));
        var iso = IsoImage.Open(s);
        Assert.Equal("CIDATA", iso.VolumeId);
        Assert.Equal(files["user-data"], iso.ReadAllBytes("user-data"));
        Assert.Equal(files["meta-data"], iso.ReadAllBytes("META-DATA"));
        Assert.Null(iso.Find("missing"));
    }

    [Theory]
    [InlineData("preseed.img", "PRESEED.IMG")]
    [InlineData("user-data", "USER_DAT.")]
    [InlineData("autoinst.xml", "AUTOINST.XML")]
    public void Seed_iso_short_names_are_valid_iso9660(string name, string expected) =>
        Assert.Equal(expected, SeedIso.ShortName(name));

    [Fact]
    public void Patching_changes_only_the_menu_and_its_checksum()
    {
        const string menu = "set timeout=30\nmenuentry \"Try or Install\" {\n linux /casper/vmlinuz ---\n initrd /casper/initrd\n}\n";
        var before = Encoding.ASCII.GetBytes(menu);
        var md5 = Convert.ToHexStringLower(MD5.HashData(before));
        var sums = $"00000000000000000000000000000000  ./other\n{md5}  ./grub.cfg\n";
        var image = SeedIso.Build("TEST", new Dictionary<string, byte[]> { ["grub.cfg"] = before, ["md5sum.txt"] = Encoding.ASCII.GetBytes(sums) });
        var length = image.Length;

        using var s = new MemoryStream();
        s.Write(image);
        IsoBootPatcher.Patch(s, "grub.cfg", "set timeout=0\n");

        Assert.Equal(length, s.Length);
        var iso = IsoImage.Open(s);
        var after = iso.ReadAllBytes("grub.cfg")!;
        Assert.Equal(before.Length, after.Length);
        Assert.StartsWith("set timeout=0\n\n", Encoding.ASCII.GetString(after));
        var newMd5 = Convert.ToHexStringLower(MD5.HashData(after));
        Assert.Equal($"00000000000000000000000000000000  ./other\n{newMd5}  ./grub.cfg\n", iso.ReadText("md5sum.txt"));
    }

    [Fact]
    public void A_menu_that_doesnt_fit_is_refused_before_anything_is_written()
    {
        using var s = new MemoryStream();
        s.Write(SeedIso.Build("TEST", new Dictionary<string, byte[]> { ["grub.cfg"] = "short"u8.ToArray() }));
        var before = s.ToArray();
        Assert.Throws<InvalidOperationException>(() => IsoBootPatcher.Patch(s, "grub.cfg", "this is longer than the file"));
        Assert.Equal(before, s.ToArray());
    }

    [Theory]
    [InlineData("grub-ubuntu-26.04.cfg", "/casper/vmlinuz", "/casper/initrd")]
    [InlineData("grub-debian-13.cfg", "/install.amd/vmlinuz", "/install.amd/initrd.gz")]
    public void Install_entry_is_found_in_real_menus(string fixture, string kernel, string initrd)
    {
        var entry = LinuxAutoinstall.FindInstallEntry(Fixture(fixture));
        Assert.Equal(kernel, entry.Kernel);
        Assert.Equal(initrd, entry.Initrd);
    }

    [Theory]
    [InlineData("grub-ubuntu-26.04.cfg", LinuxInstaller.Subiquity)]
    [InlineData("grub-debian-13.cfg", LinuxInstaller.DebianInstaller)]
    public void Replacement_menus_fit_in_the_real_menus(string fixture, LinuxInstaller installer)
    {
        var menu = Fixture(fixture);
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(installer, "Test"), Account, menu);
        Assert.True(Encoding.UTF8.GetByteCount(plan.Menu!) <= Encoding.UTF8.GetByteCount(menu));
        Assert.Contains("set timeout=0", plan.Menu);
    }

    [Fact]
    public void Ubuntu_skips_the_confirmation_and_powers_off()
    {
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.Subiquity, "Ubuntu"), Account, Fixture("grub-ubuntu-26.04.cfg"));
        Assert.Equal("CIDATA", plan.SeedLabel);
        Assert.Contains("linux /casper/vmlinuz autoinstall fsck.mode=skip ---", plan.Menu);
        var user = Text(plan, "user-data");
        Assert.StartsWith("#cloud-config\nautoinstall:\n  version: 1\n", user);
        Assert.Contains("username: jeff", user);
        Assert.Contains("password: '$6$abcdefgh$hash'", user);
        Assert.Contains("hostname: test-vm1", user);
        Assert.Contains("shutdown: poweroff", user);
        Assert.Contains("ubuntu-desktop-minimal", user);
        Assert.Contains("local-hostname: test-vm1", Text(plan, "meta-data"));
    }

    [Fact]
    public void Ubuntu_server_with_no_desktop_needs_no_network()
    {
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.Subiquity, "Ubuntu"), Account with { Desktop = false }, Fixture("grub-ubuntu-26.04.cfg"));
        Assert.False(plan.NeedsNetwork);
        Assert.DoesNotContain("packages:", Text(plan, "user-data"));
    }

    [Fact]
    public void Debian_loads_its_preseed_as_a_second_initrd_from_the_seed()
    {
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.DebianInstaller, "Debian"), Account, Fixture("grub-debian-13.cfg"));
        Assert.Contains("search --no-floppy --label --set=gpupvm GPUPVMSEED", plan.Menu);
        Assert.Contains("auto=true priority=critical", plan.Menu);
        Assert.Contains("initrd /install.amd/initrd.gz ($gpupvm)/preseed.img", plan.Menu);
        var cpio = Text(plan, "preseed.img");
        Assert.StartsWith("070701", cpio);
        Assert.Contains("preseed.cfg\0", cpio);
        Assert.Contains("d-i passwd/user-password-crypted password $6$abcdefgh$hash\n", cpio);
        Assert.Contains("d-i passwd/root-login boolean false\n", cpio);
        Assert.Contains("d-i debian-installer/exit/poweroff boolean true\n", cpio);
        Assert.Contains("TRAILER!!!", cpio);
    }

    [Fact]
    public void Cpio_pads_every_field_to_four_bytes()
    {
        var cpio = Cpio.Build(new Dictionary<string, byte[]> { ["a"] = [1, 2, 3, 4, 5] });
        Assert.Equal(0, cpio.Length % 4);
        Assert.Equal("00000005", Encoding.ASCII.GetString(cpio, 6 + 6 * 8, 8));
    }

    [Fact]
    public void Unsupported_iso_is_refused_with_its_reason()
    {
        var info = new LinuxIsoInfo(LinuxInstaller.Refused, "Arch", "No installer.");
        Assert.False(info.CanInstallSilently);
        Assert.Equal("No installer.", Assert.Throws<InvalidOperationException>(() => LinuxAutoinstall.Build(info, Account)).Message);
    }

    [Theory]
    [InlineData("en-US", "en_US.UTF-8")]
    [InlineData("de-DE", "de_DE.UTF-8")]
    [InlineData("zh-Hans-CN", "en_US.UTF-8")]
    [InlineData("", "en_US.UTF-8")]
    public void Locale_falls_back_to_en_us(string culture, string expected) =>
        Assert.Equal(expected, LinuxAutoinstall.LocaleFor(culture));

    [Fact]
    public void Catalog_offers_ubuntu_desktop()
    {
        var series = DistroCatalog.UbuntuSeries(Fixture("ubuntu-meta-release-lts.txt"));
        Assert.Equal("26.04", series);
        var sums = Fixture("ubuntu-26.04-SHA256SUMS");
        var desktop = DistroCatalog.UbuntuDesktop(series, sums);
        Assert.Equal("ubuntu-26.04.1-desktop-amd64.iso", desktop.FileName);
        Assert.Equal("601e30fbf5d97759367c632e2c33630665039b7e2158fd068403da3ccf1bda1f", desktop.Sha256);
    }

    [Fact]
    public void Catalog_reads_the_debian_dvd_not_its_other_discs()
    {
        var image = DistroCatalog.Debian(Fixture("debian-dvd-SHA256SUMS"));
        Assert.Equal("debian-13.7.0-amd64-DVD-1.iso", image.FileName);
        Assert.Equal("Debian 13.7.0", image.Name);
        Assert.Contains("/iso-dvd/", image.Url);
        Assert.Equal("347b6c67a3cc0b7ddb60b178f683470c4e2b7ac426c996d9337a2ff36c1a32d2", image.Sha256);
    }

    [Theory]
    [InlineData("ubuntu-desktop", false, true)]
    [InlineData("debian", true, null)]
    public void Catalog_knows_what_each_image_needs(string id, bool network, bool? desktop)
    {
        Assert.Equal(network, DistroCatalog.NeedsNetwork(id));
        Assert.Equal(desktop, DistroCatalog.FixedDesktop(id));
    }

    [Fact]
    public void Ubuntu_desktop_image_installs_nothing_extra_and_needs_no_network()
    {
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.Subiquity, "Ubuntu", DesktopImage: true), Account, Fixture("grub-ubuntu-desktop-26.04.cfg"));
        Assert.DoesNotContain("packages:", Text(plan, "user-data"));
        Assert.False(plan.NeedsNetwork);
        Assert.Contains("linux /casper/vmlinuz autoinstall fsck.mode=skip ---", plan.Menu);
    }

    [Theory]
    [InlineData("jeff", true)]
    [InlineData("a-b_1", true)]
    [InlineData("Jeff", false)]
    [InlineData("1abc", false)]
    [InlineData("root", false)]
    [InlineData("", false)]
    public void Linux_usernames(string name, bool valid) =>
        Assert.Equal(valid, GuestAccount.ValidateLinuxName(name) is null);

    [Theory]
    [InlineData("Jeff", true)]
    [InlineData("Jeff Wilbur", true)]
    [InlineData("Administrator", false)]
    [InlineData("a/b", false)]
    [InlineData("", false)]
    public void Windows_usernames(string name, bool valid) =>
        Assert.Equal(valid, GuestAccount.ValidateWindowsName(name) is null);

    [Theory]
    [InlineData(0UL, 10UL, 0)]
    [InlineData(5UL, 10UL, 50)]
    [InlineData(10UL, 10UL, 95)]
    [InlineData(20UL, 10UL, 95)]
    [InlineData(5UL, 0UL, 0)]
    public void Install_percent_holds_until_the_vm_turns_off(ulong written, ulong expected, int percent) =>
        Assert.Equal(percent, InstallProgress.Percent(written, expected));

    [Fact]
    public void Install_status_says_how_far_along_it_is()
    {
        Assert.Equal("Installing Dev: 3.5 of about 10 GB written. CPU 40%, 4 min so far.",
            InstallProgress.Describe("Dev", 3758096384, 10UL << 30, 40, 4));
        Assert.Equal("Installing Dev: 12.0 GB written, finishing up. CPU 5%, 9 min so far.",
            InstallProgress.Describe("Dev", 12UL << 30, 10UL << 30, 5, 9));
    }

    // Real lines from a 26.04 install on Hyper-V.
    [Theory]
    [InlineData("start:   subiquity/Install/install/postinstall/install_ubuntu-desktop-minimal/retrieving: retrieving ubuntu-desktop-minimal", "Retrieving ubuntu-desktop-minimal", 45)]
    [InlineData("start:   subiquity/Install/install/postinstall/install_ubuntu-desktop-minimal/unpacking: unpacking ubuntu-desktop-minimal", "Unpacking ubuntu-desktop-minimal", 60)]
    [InlineData("start:   subiquity/Install/install/postinstall/run_unattended_upgrades: downloading and installing security updates", "Downloading and installing security updates", 90)]
    [InlineData("finish:  subiquity/Install/install/curtin_install/run_curtin_step/cmd-install/stage-curthooks: configuring installed system", "Configuring installed system", 25)]
    public void Installer_events_become_steps(string line, string text, int percent)
    {
        var step = InstallerLog.Parse(line);
        Assert.Equal(text, step!.Text);
        Assert.Equal(percent, step.Percent);
    }

    [Theory]
    [InlineData("start: subiquity/Meta/status_GET:")]
    [InlineData("some other journal line")]
    public void Other_lines_are_ignored(string line) => Assert.Null(InstallerLog.Parse(line));

    [Fact]
    public void Installer_percent_never_goes_back() =>
        Assert.Equal(60, InstallerLog.Parse("finish: subiquity/Install/install/postinstall/get_target_packages: calculating extra packages to install", 60)!.Percent);

    [Fact]
    public void Ubuntu_sends_its_events_to_com1()
    {
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.Subiquity, "Ubuntu"), Account, Fixture("grub-ubuntu-26.04.cfg"));
        Assert.Contains("  early-commands:\n    - sh -c 'setsid sh -c \"journalctl -f -o cat | grep --line-buffered subiquity > /dev/ttyS0\" >/dev/null 2>&1 &'\n", Text(plan, "user-data"));
    }

    [Fact]
    public void Pe_signature_is_read_from_the_security_directory()
    {
        var pe = new byte[0x400];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BitConverter.TryWriteBytes(pe.AsSpan(0x3C), 0x80);
        BitConverter.TryWriteBytes(pe.AsSpan(0x80 + 24), (ushort)0x20B);
        Assert.False(OsIdentifier.IsSigned(pe));
        BitConverter.TryWriteBytes(pe.AsSpan(0x80 + 24 + 112 + 4 * 8 + 4), 2048);
        Assert.True(OsIdentifier.IsSigned(pe));
        Assert.False(OsIdentifier.IsSigned(new byte[8]));
    }

    [Fact]
    public void An_iso_with_no_uefi_boot_files_is_unusable()
    {
        using var s = new MemoryStream(SeedIso.Build("TEST", new Dictionary<string, byte[]> { ["readme.txt"] = "hi"u8.ToArray() }));
        var check = OsIdentifier.Check(IsoImage.Open(s));
        Assert.Equal(OsInstall.Unusable, check.Install);
        Assert.Contains("UEFI", check.Reason);
    }

    private static byte[] Wim(int major = 10, int build = 26100, string type = "Client")
    {
        var xml = Encoding.Unicode.GetBytes($"﻿<WIM><IMAGE INDEX=\"1\"><WINDOWS><INSTALLATIONTYPE>{type}</INSTALLATIONTYPE><VERSION><MAJOR>{major}</MAJOR><MINOR>0</MINOR><BUILD>{build}</BUILD></VERSION></WINDOWS></IMAGE></WIM>");
        var wim = new byte[208 + xml.Length];
        "MSWIM"u8.CopyTo(wim);
        BitConverter.TryWriteBytes(wim.AsSpan(72), (long)xml.Length);
        BitConverter.TryWriteBytes(wim.AsSpan(80), 208L);
        xml.CopyTo(wim, 208);
        return wim;
    }

    [Fact]
    public void A_windows_iso_that_only_has_udf_installs_silently()
    {
        var check = CheckWindowsUdfIso(Wim());
        Assert.Equal(OsKind.Windows, check.Kind);
        Assert.Equal(OsInstall.Silent, check.Install);
    }

    [Theory]
    [InlineData(6, 7601, "Client", "isn't Windows 11")] // Windows 7
    [InlineData(10, 19045, "Client", "isn't Windows 11")] // Windows 10
    [InlineData(10, 26100, "Server", "Windows Server")]
    [InlineData(10, 26100, "Server Core", "Windows Server")]
    public void Only_windows_11_is_accepted(int major, int build, string type, string reason)
    {
        var check = CheckWindowsUdfIso(Wim(major, build, type));
        Assert.Equal(OsInstall.Unusable, check.Install);
        Assert.Contains(reason, check.Reason);
    }

    [Fact]
    public void A_windows_image_that_cannot_be_confirmed_is_refused()
    {
        var check = CheckWindowsUdfIso(new byte[300]);
        Assert.Equal(OsInstall.Unusable, check.Install);
        Assert.Contains("couldn't confirm", check.Reason);
    }

    [Theory]
    [InlineData("Debian GNU/Linux 13.7.0 \"Trixie\" - Official amd64 DVD Binary-1 with firmware 20260905-10:00", true)]
    [InlineData("Ubuntu 26.04.1 LTS \"Resolute Raccoon\" - Release amd64 (20260806)", true)]
    [InlineData("Ubuntu-Server 24.04 LTS \"Noble Numbat\" - Release amd64 (20240423)", false)]
    [InlineData("Xubuntu 26.04 LTS - Release amd64", false)]
    [InlineData("Kubuntu 26.04 LTS - Release amd64", false)]
    [InlineData("Ubuntu-MATE 26.04 LTS - Release amd64", false)]
    [InlineData("Ubuntu MATE 26.04 LTS - Release amd64", false)]
    [InlineData("Kali GNU/Linux 2026.1 - Official amd64", false)]
    [InlineData("Linux Mint 22 - Release amd64", false)]
    [InlineData(null, false)]
    public void Only_stock_ubuntu_and_debian_labels_pass(string? label, bool stock) =>
        Assert.Equal(stock, LinuxIsoDetector.IsStockLabel(label));

    /// <summary>As Microsoft's discs are: a notice in ISO 9660, everything else in UDF.</summary>
    private static OsCheck CheckWindowsUdfIso(byte[] wim)
    {
        var seed = SeedIso.Build("WINDOWS", new Dictionary<string, byte[]> { ["readme.txt"] = "hi"u8.ToArray() });
        const int sector = IsoImage.SectorSize, partition = 300;
        var image = new byte[600 * sector];
        seed.CopyTo(image, 0);
        void Put(int lba, int offset, uint value) => BitConverter.TryWriteBytes(image.AsSpan(lba * sector + offset), value);
        void Tag(int lba, ushort tag) => BitConverter.TryWriteBytes(image.AsSpan(lba * sector), tag);

        Tag(256, 2); Put(256, 16, 3 * sector); Put(256, 20, 257);
        Tag(257, 5); Put(257, 188, partition);
        Tag(258, 6); Put(258, 252, 0);
        Tag(259, 8);
        Tag(partition, 256); Put(partition, 404, 1);

        var next = 1;
        int Directory(params (string Name, int Entry)[] children)
        {
            var entry = next++;
            var data = next++;
            var at = (partition + data) * sector;
            foreach (var (name, child) in children)
            {
                var units = Encoding.BigEndianUnicode.GetBytes(name);
                BitConverter.TryWriteBytes(image.AsSpan(at), (ushort)257);
                image[at + 19] = (byte)(units.Length + 1);
                BitConverter.TryWriteBytes(image.AsSpan(at + 24), (uint)child);
                image[at + 38] = 16;
                units.CopyTo(image, at + 39);
                at += (38 + units.Length + 1 + 3) & ~3;
            }
            var used = at - (partition + data) * sector;
            Tag(partition + entry, 261);
            BitConverter.TryWriteBytes(image.AsSpan((partition + entry) * sector + 56), (long)used);
            Put(partition + entry, 172, 8);
            Put(partition + entry, 176, (uint)used);
            Put(partition + entry, 180, (uint)data);
            return entry;
        }

        int Contents(byte[] data)
        {
            const int block = 100;
            var entry = next++;
            data.CopyTo(image, (partition + block) * sector);
            Tag(partition + entry, 261);
            BitConverter.TryWriteBytes(image.AsSpan((partition + entry) * sector + 56), (long)data.Length);
            Put(partition + entry, 172, 8);
            Put(partition + entry, 176, (uint)data.Length);
            Put(partition + entry, 180, block);
            return entry;
        }

        var root = next; // The root is entered first in the file set, so it's built with its children's numbers known.
        next = 20;
        var sources = Directory(("install.wim", Contents(wim)));
        var loader = Directory();
        var boot = Directory(("BOOTX64.EFI", loader));
        var efi = Directory(("boot", boot));
        next = root;
        Directory(("efi", efi), ("sources", sources));

        using var s = new MemoryStream(image);
        return OsIdentifier.Check(IsoImage.Open(s));
    }

    [Theory]
    [InlineData("GPUPVM-IP 192.168.1.25", "192.168.1.25")]
    [InlineData("noise GPUPVM-IP 10.0.0.7", "10.0.0.7")]
    [InlineData("start: subiquity/Install/install: installing", null)]
    public void Guest_address_is_read_from_com1(string line, string? address) =>
        Assert.Equal(address, InstallerLog.ParseAddress(line));

    [Fact]
    public void Every_installer_arranges_the_address_report()
    {
        var install = LinuxAutoinstall.InstallAddressReport("/target");
        Assert.Contains("/target/usr/local/sbin/gpupvm-ip", install);
        Assert.DoesNotContain("'", install);
        Assert.Contains(install, Text(LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.Subiquity, "U"), Account, Fixture("grub-ubuntu-26.04.cfg")), "user-data"));
        Assert.Contains("d-i preseed/late_command string " + LinuxAutoinstall.InstallAddressReport("/target", "chroot /target base64 -d") + "\n", Text(LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.DebianInstaller, "D"), Account, Fixture("grub-debian-13.cfg")), "preseed.img"));
    }

    private static readonly StaticIp Ip = new("192.168.1.50", 24, "192.168.1.1", ["1.1.1.1", "8.8.8.8"]);

    [Theory]
    [InlineData("255.255.255.0", 24, "255.255.255.0")]
    [InlineData("24", 24, "255.255.255.0")]
    [InlineData("/20", 20, "255.255.240.0")]
    [InlineData("255.255.0.0", 16, "255.255.0.0")]
    public void Static_ip_reads_a_mask_or_a_prefix(string subnet, int prefix, string mask)
    {
        var ip = StaticIp.Parse("192.168.1.50", subnet, "192.168.1.1", "1.1.1.1, 8.8.8.8", out var error);
        Assert.Equal("", error);
        Assert.Equal(prefix, ip!.PrefixLength);
        Assert.Equal(mask, ip.Netmask);
        Assert.Equal(["1.1.1.1", "8.8.8.8"], ip.Dns);
    }

    [Theory]
    [InlineData("", "24", "192.168.1.1", "1.1.1.1")]
    [InlineData("192.168.1", "24", "192.168.1.1", "1.1.1.1")]
    [InlineData("192.168.1.300", "24", "192.168.1.1", "1.1.1.1")]
    [InlineData("192.168.1.50", "33", "192.168.1.1", "1.1.1.1")]
    [InlineData("192.168.1.50", "255.0.255.0", "192.168.1.1", "1.1.1.1")]
    [InlineData("192.168.1.50", "24", "10.0.0.1", "1.1.1.1")]
    [InlineData("192.168.1.1", "24", "192.168.1.1", "1.1.1.1")]
    [InlineData("192.168.1.0", "24", "192.168.1.1", "1.1.1.1")]
    [InlineData("192.168.1.255", "24", "192.168.1.1", "1.1.1.1")]
    [InlineData("192.168.1.50", "24", "192.168.1.1", "")]
    [InlineData("192.168.1.50", "24", "192.168.1.1", "dns.google")]
    public void Static_ip_refuses_bad_values(string address, string subnet, string gateway, string dns)
    {
        Assert.Null(StaticIp.Parse(address, subnet, gateway, dns, out var error));
        Assert.NotEqual("", error);
    }

    [Fact]
    public void Windows_static_ip_is_set_before_setup_cleans_up()
    {
        var cmd = UnattendBuilder.SetupComplete(Ip);
        Assert.StartsWith("@echo off\r\npowershell.exe ", cmd);
        Assert.Contains("-IPAddress '192.168.1.50' -PrefixLength 24 -DefaultGateway '192.168.1.1'", cmd);
        Assert.Contains("-ServerAddresses '1.1.1.1','8.8.8.8'", cmd);
        Assert.Contains("-Dhcp Disabled", cmd);
        Assert.EndsWith(UnattendBuilder.SetupCompleteCmd.Replace("@echo off\r\n", ""), cmd);
        Assert.Equal(UnattendBuilder.SetupCompleteCmd, UnattendBuilder.SetupComplete(null));
    }

    [Fact]
    public void Ubuntu_static_ip_goes_in_netplan()
    {
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.Subiquity, "Ubuntu"), Account with { Network = Ip }, Fixture("grub-ubuntu-26.04.cfg"));
        var user = Text(plan, "user-data");
        Assert.Contains("  network:\n    version: 2\n    ethernets:\n      primary:\n        match:\n          name: e*\n        dhcp4: false\n", user);
        Assert.Contains("addresses: [192.168.1.50/24]", user);
        Assert.Contains("- to: default\n            via: 192.168.1.1\n", user);
        Assert.Contains("addresses: [1.1.1.1, 8.8.8.8]", user);
    }

    [Fact]
    public void Debian_installs_a_desktop_on_a_kernel_whose_headers_still_exist()
    {
        var preseed = Text(LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.DebianInstaller, "D"), Account, Fixture("grub-debian-13.cfg")), "preseed.img");
        Assert.Contains("\ntasksel tasksel/first multiselect standard, ssh-server, desktop, gnome-desktop\n", preseed);
        Assert.Contains("d-i pkgsel/upgrade select full-upgrade\n", preseed);
        Assert.Contains("d-i apt-setup/use_mirror boolean true\n", preseed);
    }

    [Fact]
    public void Debian_asks_nothing_about_the_keyboard_or_the_seed_drive()
    {
        var preseed = Text(LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.DebianInstaller, "D"), Account, Fixture("grub-debian-13.cfg")), "preseed.img");
        Assert.Contains("\nd-i partman/early_command string mkdir -p /etc/default; k=/etc/default/keyboard; echo XKBMODEL=pc105 > $k; echo XKBLAYOUT=us >> $k;", preseed);
        Assert.Contains("c=$(grep ' /cdrom ' /proc/mounts | cut -d' ' -f1); if [ -n \"$c\" ]; then for s in /sys/block/sr*; do [ \"/dev/${s##*/}\" = \"$c\" ] || echo 1 > \"$s/device/delete\"; done; fi\n", preseed);
        Assert.Contains("d-i apt-setup/cdrom/failed note\n", preseed);
    }

    [Fact]
    public void Debian_static_ip_turns_off_autoconfig_in_the_preseed()
    {
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.DebianInstaller, "Debian"), Account with { Network = Ip }, Fixture("grub-debian-13.cfg"));
        var preseed = Text(plan, "preseed.img");
        Assert.Contains("d-i netcfg/disable_autoconfig boolean true\n", preseed);
        Assert.Contains("d-i netcfg/get_ipaddress string 192.168.1.50\n", preseed);
        Assert.Contains("d-i netcfg/get_netmask string 255.255.255.0\n", preseed);
        Assert.Contains("d-i netcfg/get_gateway string 192.168.1.1\n", preseed);
        Assert.Contains("d-i netcfg/get_nameservers string 1.1.1.1 8.8.8.8\n", preseed);
        Assert.Contains("d-i netcfg/confirm_static boolean true\n", preseed);
        Assert.Contains("\nd-i netcfg/get_hostname string test-vm1\n", preseed);
    }

    [Fact]
    public void Dhcp_preseed_has_no_static_settings()
    {
        var plan = LinuxAutoinstall.Build(new LinuxIsoInfo(LinuxInstaller.DebianInstaller, "Debian"), Account, Fixture("grub-debian-13.cfg"));
        Assert.DoesNotContain("disable_autoconfig", Text(plan, "preseed.img"));
    }

    /// <summary>Runs against real ISOs: set GPUPVM_LINUX_ISOS to a folder of them.</summary>
    [Fact]
    public void Real_isos_are_recognized_and_patch_cleanly()
    {
        var folder = Environment.GetEnvironmentVariable("GPUPVM_LINUX_ISOS");
        if (string.IsNullOrEmpty(folder)) return;
        foreach (var path in Directory.GetFiles(folder, "*.iso"))
        {
            using var read = File.OpenRead(path);
            var iso = IsoImage.Open(read);
            var info = LinuxIsoDetector.Detect(iso);
            if (!info.CanInstallSilently) continue;
            var menuPath = LinuxAutoinstall.MenuPath(info.Installer);
            var plan = LinuxAutoinstall.Build(info, Account, menuPath is null ? "" : iso.ReadText(menuPath)!);
            using var seed = new MemoryStream(SeedIso.Build(plan.SeedLabel, plan.SeedFiles));
            var back = IsoImage.Open(seed);
            Assert.All(plan.SeedFiles, f => Assert.Equal(f.Value, back.ReadAllBytes(f.Key)));
        }
    }
}
