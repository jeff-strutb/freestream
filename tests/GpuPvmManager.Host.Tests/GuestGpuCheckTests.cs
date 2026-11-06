using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.Services;
using Xunit;

namespace GpuPvmManager.Host.Tests;

public class GuestGpuCheckTests
{
    private const string Gpu = "AMD Radeon RX 7900 XTX";
    private const string HostDriver = "32.0.32015.2008";

    /// <summary>As a Windows 11 LTSC guest really reports it: the device runs Microsoft's Virtual Render Driver.</summary>
    private static VerifyDto Guest(string guestDriver = HostDriver, string d3d = "hardware", int problem = 0, string name = Gpu) =>
        new([new GuestDeviceDto("Microsoft Hyper-V Video", "VMBUS\\1", "OK", 0, "10.0.26100.1150"),
             new GuestDeviceDto(name, "VMBUS\\2", "OK", problem, "10.0.26100.1150")], guestDriver, d3d);

    private static GuestVerification Check(VerifyDto guest) => DriverSyncService.Evaluate(guest, Gpu, HostDriver);

    [Fact]
    public void The_virtual_render_drivers_windows_version_is_not_a_mismatch() =>
        Assert.Equal(GuestGpuState.Working, Check(Guest()).State);

    [Fact]
    public void A_guest_copied_from_an_older_host_driver_is_a_mismatch()
    {
        var result = Check(Guest(guestDriver: "32.0.21025.1001"));
        Assert.Equal(GuestGpuState.VersionMismatch, result.State);
        Assert.Contains("32.0.21025.1001", result.Message);
    }

    [Fact]
    public void A_guest_with_no_copy_record_is_a_mismatch() =>
        Assert.Equal(GuestGpuState.VersionMismatch, Check(Guest(guestDriver: "")).State);

    [Fact]
    public void Direct3D_not_seeing_the_gpu_is_a_problem() =>
        Assert.Equal(GuestGpuState.NoDirect3D, Check(Guest(d3d: "none")).State);

    [Fact]
    public void Direct3D_that_could_not_be_checked_says_so()
    {
        var result = Check(Guest(d3d: "unknown"));
        Assert.Equal(GuestGpuState.Working, result.State);
        Assert.Contains("couldn't check", result.Message);
    }

    [Fact]
    public void A_problem_code_is_reported() =>
        Assert.Equal(GuestGpuState.ProblemCode, Check(Guest(problem: 43)).State);

    [Fact]
    public void A_missing_adapter_is_reported() =>
        Assert.Equal(GuestGpuState.NotFound, Check(Guest(name: "Something Else")).State);
}
