using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Validation;

namespace GpuPvmManager.Core.Tests;

/// <summary>Against responses captured from amd.com, nvidia.com and GitHub on 2026-11-04.</summary>
public class VendorDriverTests
{
    private static string Fixture(string name) => File.ReadAllText(TestData.FixturePath(name));

    [Fact]
    public void Amd_page_yields_the_newest_full_whql_package()
    {
        var r = AmdDriverPage.ParseLatest(Fixture("amd-7900xtx-download-links.html"), "page")!;
        Assert.Equal("26.10.2", r.Version);
        Assert.Equal("https://drivers.amd.com/drivers/whql-amd-software-adrenalin-edition-26.10.2-win11-b.exe", r.DownloadUrl);
        Assert.Equal("https://www.amd.com/", r.Referer);
        Assert.True(r.IsWhql);
        Assert.Equal("whql-amd-software-adrenalin-edition-26.10.2-win11-b.exe", r.FileName);
    }

    [Fact]
    public void Amd_minimal_setup_and_tools_are_not_packages() =>
        Assert.Null(AmdDriverPage.ParseLatest(
            "<a href=\"https://drivers.amd.com/drivers/installer/26.20/beta/amd-software-adrenalin-edition-26.10.2-minimalsetup-261029_web.exe\">", "p"));

    [Theory]
    [InlineData("AMD Radeon RX 7900 XTX", "https://www.amd.com/en/support/downloads/drivers.html/graphics/radeon-rx/radeon-rx-7000-series/amd-radeon-rx-7900-xtx.html")]
    [InlineData("AMD Radeon RX 6950 XT", "https://www.amd.com/en/support/downloads/drivers.html/graphics/radeon-rx/radeon-rx-6000-series/amd-radeon-rx-6950-xt.html")]
    [InlineData("AMD Radeon(TM) Graphics", null)]
    public void Amd_product_page_from_device_name(string name, string? expected) =>
        Assert.Equal(expected, AmdDriverPage.ProductPageUrl(name));

    [Fact]
    public void Nvidia_desktop_series_and_exact_product()
    {
        var series = NvidiaLookup.ParseValues(Fixture("nvidia-series.xml"));
        var desktop = NvidiaLookup.CandidateSeries(series, "NVIDIA GeForce RTX 4090").ToList();
        Assert.Contains(desktop, s => s.Id == 127 && s.Name == "GeForce RTX 40 Series");
        Assert.DoesNotContain(desktop, s => s.Name.Contains("Notebooks"));

        var products = NvidiaLookup.ParseValues(Fixture("nvidia-products-127.xml"));
        Assert.Equal(995, NvidiaLookup.MatchProduct(products, "NVIDIA GeForce RTX 4090")!.Id);   // not the "4090 D"
        Assert.Null(NvidiaLookup.MatchProduct(products, "NVIDIA GeForce RTX 3090"));
    }

    [Fact]
    public void Nvidia_driver_lookup_gives_version_and_url()
    {
        var r = NvidiaLookup.ParseDriver(Fixture("nvidia-driver-4090.json"))!;
        Assert.Equal("621.14", r.Version);
        Assert.Equal("https://us.download.nvidia.com/Windows/621.14/621.14-desktop-win10-win11-64bit-international-dch-whql.exe", r.DownloadUrl);
        Assert.Null(r.Referer);
        Assert.True(r.IsWhql);
    }

    [Theory]
    [InlineData("32.0.15.6214", "562.14")]
    [InlineData("31.0.15.5222", "552.22")]
    [InlineData("32.0.16.2114", "621.14")]
    [InlineData("bad", "")]
    public void Nvidia_public_version(string windows, string expected) =>
        Assert.Equal(expected, NvidiaLookup.PublicVersion(windows));

    [Theory]
    [InlineData("26.10.2", "26.9.2", 1)]
    [InlineData("26.9.2", "26.10.2", -1)]
    [InlineData("621.14", "621.14", 0)]
    [InlineData("1.2", "1.2.0", 0)]
    public void Versions_compare_numerically(string a, string b, int sign) =>
        Assert.Equal(sign, Math.Sign(DriverVersion.Compare(a, b)));

    [Fact]
    public void Newer_when_nothing_is_installed() => Assert.True(DriverVersion.IsNewer("26.10.2", ""));
}

public class LinuxGuestPlanTests
{
    [Fact]
    public void Os_release_and_kernel_parse()
    {
        var g = LinuxGuestInfo.Parse("PRETTY_NAME=\"Ubuntu 24.04.1 LTS\"\nNAME=\"Ubuntu\"\nID=ubuntu\nID_LIKE=debian\n", "6.8.0-45-generic\n");
        Assert.Equal(LinuxFamily.Debian, g.Family);
        Assert.Equal(new Version(6, 8), g.KernelVersion);
        Assert.Equal("Ubuntu 24.04.1 LTS", g.PrettyName);
    }

    [Theory]
    [InlineData("fedora", "", LinuxFamily.Fedora)]
    [InlineData("rocky", "rhel centos fedora", LinuxFamily.Fedora)]
    [InlineData("arch", "", LinuxFamily.Arch)]
    [InlineData("opensuse-tumbleweed", "opensuse suse", LinuxFamily.Suse)]
    [InlineData("nixos", "", LinuxFamily.Unknown)]
    public void Families(string id, string like, LinuxFamily expected) =>
        Assert.Equal(expected, new LinuxGuestInfo(id, like, "", "6.8.0").Family);

    [Theory]
    [InlineData(6, 8, "linux-msft-wsl-6.6.y")]
    [InlineData(6, 18, "linux-msft-wsl-6.18.y")]
    [InlineData(6, 20, "linux-msft-wsl-6.18.y")]
    [InlineData(5, 15, "linux-msft-wsl-5.15.y")]
    [InlineData(4, 4, null)]
    public void Dxgkrnl_branch_is_the_newest_not_newer_than_the_guest(int major, int minor, string? expected)
    {
        var branches = LinuxGuestPlan.ParseBranchNames(File.ReadAllText(TestData.FixturePath("wsl-kernel-branches.json")));
        Assert.Equal(expected, LinuxGuestPlan.DxgkrnlBranch(branches, new Version(major, minor)));
    }

    [Fact]
    public void Wsl_msi_is_picked_from_the_release()
    {
        const string json = """{"tag_name":"3.0.3","assets":[{"name":"wsl.3.0.3.0.arm64.msi","browser_download_url":"a"},{"name":"wsl.3.0.3.0.x64.msi","browser_download_url":"x"}]}""";
        Assert.Equal(("3.0.3", "x"), LinuxGuestPlan.WslMsi(json));
    }
}

public class DdaTests
{
    private static DisplayAdapter Amd(Guid? assignedTo = null, bool dismounted = false) =>
        new(TestData.AmdPnpId, "PCIROOT(0)#PCI(0100)#PCI(0000)", "AMD Radeon RX 7900 XTX", "32.0.21025.1001", "OK",
            true, dismounted, assignedTo, assignedTo is null ? null : "Other") { VramBytes = 24 * TestData.GiB };

    private static DisplayAdapter Intel() =>
        new(PnpIdConverter.FromInstancePath(TestData.IntelInstancePath), "PCIROOT(0)#PCI(0200)", "Intel(R) UHD Graphics 770", "32.0.101.6874", "OK",
            true, false, null, null);

    private static HostInfo Host(params DisplayAdapter[] adapters) => TestData.Host() with { Adapters = adapters };

    [Fact]
    public void Modes()
    {
        var partitioned = TestData.JulianPc();
        Assert.Equal(GpuMode.Partitioned, DdaRules.ModeOf(Amd(), [partitioned]));
        Assert.Equal(GpuMode.HostOnly, DdaRules.ModeOf(Intel(), [partitioned]));
        Assert.Equal(GpuMode.Dedicated, DdaRules.ModeOf(Amd(dismounted: true), []));
    }

    [Fact]
    public void Attach_is_blocked_while_partitioned_or_on_client()
    {
        var target = TestData.PlainVm("Game", VmState.Off, 8, 16);
        var host = Host(Amd(), Intel());
        Assert.Contains(DdaRules.CheckAttach(Amd(), target, host, [TestData.JulianPc(), target]),
            m => m.Severity == Severity.Hard && m.Message.Contains("partitioned to JulianPC"));
        Assert.Contains(DdaRules.CheckAttach(Amd(), target, host with { IsServerSku = false }, [target]),
            m => m.Severity == Severity.Hard && m.Message.Contains("Windows Server"));
    }

    [Fact]
    public void Attach_ok_with_reset_note_and_only_display_warning()
    {
        var target = TestData.PlainVm("Game", VmState.Off, 8, 16);
        var withIgpu = DdaRules.CheckAttach(Amd(), target, Host(Amd(), Intel()), [target]);
        Assert.DoesNotContain(withIgpu, m => m.Severity == Severity.Hard);
        Assert.DoesNotContain(withIgpu, m => m.Message.Contains("only display adapter"));
        Assert.Contains(withIgpu, m => m.Message.Contains("don't reset"));

        var alone = DdaRules.CheckAttach(Amd(), target, Host(Amd()), [target]);
        Assert.Contains(alone, m => m.Severity == Severity.Soft && m.Message.Contains("only display adapter"));
    }

    [Fact]
    public void Dedicated_vm_needs_3_GB_low_mmio_and_R6_high_mmio()
    {
        var vm = TestData.PlainVm("Game", VmState.Off, 8, 16) with
        {
            Dedicated = new DedicatedGpu("PCIROOT(0)#PCI(0100)#PCI(0000)", TestData.AmdPnpId, "AMD Radeon RX 7900 XTX"),
            LowMmioBytes = 1 * TestData.GiB, HighMmioBytes = 32 * TestData.GiB,
            GuestControlledCacheTypes = true, AutomaticStopAction = "TurnOff", CheckpointType = "Disabled",
            IntegrationServices = TestData.R13Services(),
        };
        var kinds = ComplianceChecker.Check(vm, Host(Amd(dismounted: true), Intel())).Select(i => i.Kind).ToList();
        Assert.Contains(ComplianceIssueKind.LowMmio, kinds);
        Assert.Contains(ComplianceIssueKind.HighMmio, kinds);   // 24 GB card → 64 GB

        var fixedVm = vm with { LowMmioBytes = 3 * TestData.GiB, HighMmioBytes = 64 * TestData.GiB };
        Assert.Empty(ComplianceChecker.Check(fixedVm, Host(Amd(dismounted: true), Intel())));
    }

    [Theory]
    [InlineData(@"PCI\VEN_1002&DEV_744C&SUBSYS_471E1DA2&REV_C8\6&3A2260D7&0&00000008", GpuVendor.Amd, "744C")]
    [InlineData(@"PCI\VEN_10DE&DEV_2684&SUBSYS_16F11043", GpuVendor.Nvidia, "2684")]
    [InlineData(@"PCI\VEN_8086&DEV_A780", GpuVendor.Intel, "A780")]
    public void Pci_ids(string id, GpuVendor vendor, string dev)
    {
        Assert.Equal(vendor, PciIds.Vendor(id));
        Assert.Equal(dev, PciIds.DeviceId(id));
    }
}
