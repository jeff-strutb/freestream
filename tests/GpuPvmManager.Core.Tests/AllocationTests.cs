using GpuPvmManager.Core.Rules;

namespace GpuPvmManager.Core.Tests;

public class AllocationTests
{
    private static readonly Models.GpuResourceLimits Host = TestData.HostLimits;

    [Fact]
    public void Full_allocation_is_exactly_host_max_including_encode()
    {
        var v = GpuAllocation.Compute(Host, 100);

        Assert.Equal(1_000_000_000UL, v.MaxVram);
        Assert.Equal(1_000_000_000UL, v.OptimalVram);
        Assert.Equal(ulong.MaxValue, v.MaxEncode);
        Assert.Equal(ulong.MaxValue, v.OptimalEncode);
        Assert.Equal(1_000_000_000UL, v.MaxDecode);
        Assert.Equal(1_000_000_000UL, v.OptimalDecode);
        Assert.Equal(1_000_000_000UL, v.MaxCompute);
        Assert.Equal(1_000_000_000UL, v.OptimalCompute);
    }

    [Fact]
    public void Min_values_are_host_min()
    {
        var host = Host with { MinVram = 7, MinEncode = 8, MinDecode = 9, MinCompute = 10 };
        var v = GpuAllocation.Compute(host, 50);
        Assert.Equal(7UL, v.MinVram);
        Assert.Equal(8UL, v.MinEncode);
        Assert.Equal(9UL, v.MinDecode);
        Assert.Equal(10UL, v.MinCompute);
    }

    [Fact]
    public void Half_allocation_rounds_correctly()
    {
        var v = GpuAllocation.Compute(Host, 50);
        Assert.Equal(500_000_000UL, v.MaxVram);
        Assert.Equal(500_000_000UL, v.OptimalVram);
        // (2^64 - 1) * 50 / 100 = 2^63 - 0.5 -> rounds half-up to 2^63.
        Assert.Equal(9_223_372_036_854_775_808UL, v.MaxEncode);
        Assert.Equal(v.MaxEncode, v.OptimalEncode);
    }

    [Fact]
    public void Five_percent_rounds_correctly()
    {
        var v = GpuAllocation.Compute(Host, 5);
        Assert.Equal(50_000_000UL, v.OptimalVram);
        // (2^64 - 1) / 20 = 922337203685477580.75 -> 922337203685477581.
        Assert.Equal(922_337_203_685_477_581UL, v.OptimalEncode);
    }

    [Fact]
    public void Every_step_derives_back_to_its_percent()
    {
        for (var p = GpuAllocation.MinPercent; p <= GpuAllocation.MaxPercent; p += GpuAllocation.Step)
        {
            var v = GpuAllocation.Compute(Host, p);
            Assert.Equal(p, GpuAllocation.DerivePercent(v.OptimalVram, Host.MaxVram));
        }
    }

    [Theory]
    [InlineData(0UL, 0)]                 // not set
    [InlineData(370_000_000UL, 35)]      // 37%   -> 35
    [InlineData(375_000_000UL, 40)]      // 37.5% -> 40 (half-up)
    [InlineData(1_000_000_000UL, 100)]
    [InlineData(1_200_000_000UL, 100)]   // capped
    public void Derive_rounds_to_nearest_five(ulong optimal, int expected) =>
        Assert.Equal(expected, GpuAllocation.DerivePercent(optimal, 1_000_000_000UL));

    [Fact]
    public void Derive_with_unknown_host_max_is_zero() =>
        Assert.Equal(0, GpuAllocation.DerivePercent(500, 0));

    [Fact]
    public void Committed_sums_optimal_vram()
    {
        var half = GpuAllocation.Compute(Host, 50).OptimalVram;
        Assert.Equal(100.0, GpuAllocation.CommittedPercent([half, half], Host.MaxVram), 9);
        Assert.Equal(200.0, GpuAllocation.CommittedPercent([Host.MaxVram, Host.MaxVram], Host.MaxVram), 9);
        Assert.Equal(0.0, GpuAllocation.CommittedPercent([], Host.MaxVram));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void Compute_rejects_out_of_range(int percent) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => GpuAllocation.Compute(Host, percent));

    [Theory]
    [InlineData(5, true)]
    [InlineData(100, true)]
    [InlineData(0, false)]
    [InlineData(4, false)]
    [InlineData(7, false)]
    [InlineData(105, false)]
    public void Valid_percent_is_5_to_100_in_steps_of_5(int p, bool valid) =>
        Assert.Equal(valid, GpuAllocation.IsValidPercent(p));
}
