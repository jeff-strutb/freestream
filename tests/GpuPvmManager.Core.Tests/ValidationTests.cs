using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Validation;

namespace GpuPvmManager.Core.Tests;

public class ValidationTests
{
    private const ulong G = TestData.GiB;
    private const ulong Reserve = 4 * G;

    private static HostSnapshot Snap(HostInfo? host = null, IReadOnlyList<VmInfo>? vms = null, ulong? diskFree = null) =>
        new(host ?? TestData.Host(), vms ?? [], Reserve, diskFree);

    private static ResourceRequest Req(int vp = 8, ulong memGb = 16, ulong? vhdxGb = null, string? gpu = null, int pct = 100) =>
        new(vp, memGb * G, vhdxGb * G, gpu, pct);

    private static IReadOnlyList<ValidationMessage> For(string field, IReadOnlyList<ValidationMessage> all) =>
        all.Where(m => m.Field == field).ToList();

    // ---- Virtual processors: hard 2..logical ----
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(32, false)]
    [InlineData(33, true)]
    public void Processor_hard_limits(int vp, bool hard)
    {
        var m = For(Fields.Processors, ResourceValidator.Validate(Req(vp: vp), Snap()));
        Assert.Equal(hard, m.Any(x => x.Severity == Severity.Hard));
    }

    [Fact]
    public void Processor_soft_limit_counts_running_vms_only()
    {
        var vms = new[]
        {
            TestData.PlainVm("a", VmState.Running, 16, 4),
            TestData.PlainVm("b", VmState.Running, 8, 4),
            TestData.PlainVm("c", VmState.Off, 32, 4),
        };
        // 24 running + 8 = 32 = logical -> no warning.
        Assert.Empty(For(Fields.Processors, ResourceValidator.Validate(Req(vp: 8), Snap(vms: vms))));
        // 24 running + 9 = 33 > 32 -> warning.
        var m = For(Fields.Processors, ResourceValidator.Validate(Req(vp: 9), Snap(vms: vms)));
        Assert.Equal(Severity.Soft, Assert.Single(m).Severity);
    }

    [Fact]
    public void Processor_soft_limit_excludes_the_vm_being_modified()
    {
        var self = TestData.JulianPc(state: VmState.Running, processors: 30);
        var other = TestData.PlainVm("a", VmState.Running, 2, 4);
        Assert.Empty(For(Fields.Processors, ResourceValidator.Validate(Req(vp: 30), Snap(vms: [self, other]), self.Id)));
    }

    // ---- Startup memory: hard 4 GB .. total - reserve, 1 GB steps ----
    [Theory]
    [InlineData(3UL, true)]
    [InlineData(4UL, false)]
    [InlineData(124UL, false)]  // 128 - 4
    [InlineData(125UL, true)]
    public void Memory_hard_limits(ulong gb, bool hard)
    {
        var host = TestData.Host(totalGb: 128, freeGb: 128);
        var m = For(Fields.Memory, ResourceValidator.Validate(Req(memGb: gb), Snap(host)));
        Assert.Equal(hard, m.Any(x => x.Severity == Severity.Hard));
    }

    [Fact]
    public void Memory_must_be_whole_gigabytes()
    {
        var r = new ResourceRequest(8, 8 * G + (512UL << 20), null, null, 100);
        Assert.Contains(For(Fields.Memory, ResourceValidator.Validate(r, Snap())), m => m.Severity == Severity.Hard);
    }

    [Fact]
    public void Memory_soft_limit_free_minus_reserve()
    {
        var host = TestData.Host(totalGb: 128, freeGb: 20);
        Assert.Empty(For(Fields.Memory, ResourceValidator.Validate(Req(memGb: 16), Snap(host))));     // 20 - 4 = 16
        Assert.Single(For(Fields.Memory, ResourceValidator.Validate(Req(memGb: 17), Snap(host))));    // > 16
    }

    [Fact]
    public void Memory_soft_limit_counts_this_vms_assigned_memory_as_free()
    {
        var host = TestData.Host(totalGb: 128, freeGb: 4);
        var self = TestData.JulianPc(state: VmState.Running, startupGb: 16);
        // free 4 + 16 held by self - 4 reserve = 16.
        Assert.Empty(For(Fields.Memory, ResourceValidator.Validate(Req(memGb: 16), Snap(host, [self]), self.Id)));
    }

    [Fact]
    public void Memory_soft_limit_if_every_vm_runs_at_once()
    {
        var host = TestData.Host(totalGb: 64, freeGb: 64);
        var others = new[] { TestData.PlainVm("a", VmState.Off, 2, 30), TestData.PlainVm("b", VmState.Off, 2, 14) };
        Assert.Empty(For(Fields.Memory, ResourceValidator.Validate(Req(memGb: 16), Snap(host, others))));  // 60 = 64 - 4
        var m = For(Fields.Memory, ResourceValidator.Validate(Req(memGb: 17), Snap(host, others)));
        Assert.Contains(m, x => x.Severity == Severity.Soft && x.Message.StartsWith("If every virtual machine"));
    }

    // ---- VHDX ----
    [Theory]
    [InlineData(63UL, true)]
    [InlineData(64UL, false)]
    public void Vhdx_minimum(ulong gb, bool hard) =>
        Assert.Equal(hard, For(Fields.Vhdx, ResourceValidator.Validate(Req(vhdxGb: gb), Snap())).Any(m => m.Severity == Severity.Hard));

    [Fact]
    public void Vhdx_soft_limit_free_space()
    {
        Assert.Empty(For(Fields.Vhdx, ResourceValidator.Validate(Req(vhdxGb: 256), Snap(diskFree: 256 * G))));
        Assert.Equal(Severity.Soft, Assert.Single(For(Fields.Vhdx, ResourceValidator.Validate(Req(vhdxGb: 256), Snap(diskFree: 255 * G)))).Severity);
    }

    [Fact]
    public void Existing_vhdx_is_not_size_checked() =>
        Assert.Empty(For(Fields.Vhdx, ResourceValidator.Validate(Req(vhdxGb: null), Snap(diskFree: 0))));

    // ---- GPU ----
    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(100, false)]
    [InlineData(105, true)]
    [InlineData(52, true)]
    public void Allocation_hard_limits(int pct, bool hard) =>
        Assert.Equal(hard, For(Fields.Allocation, ResourceValidator.Validate(Req(gpu: TestData.AmdInstancePath, pct: pct), Snap()))
            .Any(m => m.Severity == Severity.Hard));

    [Fact]
    public void Allocation_overcommit_is_a_warning()
    {
        var other = TestData.JulianPc(percent: 50, id: Guid.NewGuid());
        Assert.Empty(For(Fields.Allocation, ResourceValidator.Validate(Req(gpu: TestData.AmdInstancePath, pct: 50), Snap(vms: [other]))));
        var m = For(Fields.Allocation, ResourceValidator.Validate(Req(gpu: TestData.AmdInstancePath, pct: 55), Snap(vms: [other])));
        Assert.Equal(Severity.Soft, Assert.Single(m).Severity);
    }

    [Fact]
    public void Unknown_gpu_is_blocked() =>
        Assert.Contains(ResourceValidator.Validate(Req(gpu: @"\\?\PCI#NOPE"), Snap()), m => m.Field == Fields.Gpu && m.Severity == Severity.Hard);

    [Fact]
    public void Only_display_adapter_is_a_warning()
    {
        var m = For(Fields.Gpu, ResourceValidator.Validate(Req(gpu: TestData.AmdInstancePath), Snap(TestData.Host(displayAdapters: 1))));
        Assert.Equal(Severity.Soft, Assert.Single(m).Severity);
        Assert.Empty(For(Fields.Gpu, ResourceValidator.Validate(Req(gpu: TestData.AmdInstancePath), Snap(TestData.Host(displayAdapters: 2)))));
    }

    [Fact]
    public void Valid_request_has_no_messages() =>
        Assert.Empty(ResourceValidator.Validate(Req(vhdxGb: 256, gpu: TestData.AmdInstancePath), Snap(diskFree: 1000 * G)));
}
