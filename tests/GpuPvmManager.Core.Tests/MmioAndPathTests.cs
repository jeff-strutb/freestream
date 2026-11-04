using System.Text.Json;
using GpuPvmManager.Core.Rules;

namespace GpuPvmManager.Core.Tests;

public class MmioTests
{
    private const ulong G = TestData.GiB;

    [Theory]
    [InlineData(16UL, 32UL)]  // 6950 XT, proven
    [InlineData(24UL, 64UL)]  // 7900 XTX, proven
    [InlineData(8UL, 32UL)]
    [InlineData(48UL, 128UL)]
    [InlineData(32UL, 64UL)]
    [InlineData(0UL, 32UL)]   // unknown VRAM still gets the floor
    public void High_mmio_follows_R6(ulong vramGb, ulong expectedGb) =>
        Assert.Equal(expectedGb * G, MmioSizing.HighMmioBytes(vramGb * G));

    [Fact]
    public void Card_reporting_slightly_under_24_GiB_sizes_as_24() =>
        Assert.Equal(64 * G, MmioSizing.HighMmioBytes(24 * G - 16 * (1UL << 20)));

    [Fact]
    public void Card_reporting_slightly_over_16_GiB_sizes_as_32() =>
        Assert.Equal(64 * G, MmioSizing.HighMmioBytes(16 * G + 1));
}

public class PnpIdTests
{
    public static TheoryData<string, string> FixturePaths()
    {
        var data = new TheoryData<string, string>();
        using var doc = JsonDocument.Parse(File.ReadAllText(TestData.FixturePath("strutb-s3-partitionable-gpus.json")));
        foreach (var gpu in doc.RootElement.EnumerateArray())
            data.Add(gpu.GetProperty("Name").GetString()!, gpu.GetProperty("ExpectedPnpId").GetString()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(FixturePaths))]
    public void StrutB_S3_instance_paths_convert(string instancePath, string expected) =>
        Assert.Equal(expected, PnpIdConverter.FromInstancePath(instancePath));

    [Fact]
    public void Amd_path_matches_manifest_example() =>
        Assert.Equal(TestData.AmdPnpId, PnpIdConverter.FromInstancePath(TestData.AmdInstancePath));

    [Fact]
    public void Intel_path_converts() =>
        Assert.Equal(@"PCI\VEN_8086&DEV_A780&SUBSYS_7D251462&REV_04\3&11583659&0&10",
            PnpIdConverter.FromInstancePath(TestData.IntelInstancePath));

    [Fact]
    public void Path_without_prefix_or_guid_converts() =>
        Assert.Equal(@"PCI\VEN_1002&DEV_744C\6&ABC&0&00000008",
            PnpIdConverter.FromInstancePath(@"PCI#VEN_1002&DEV_744C#6&abc&0&00000008\GPUPARAV"));

    [Fact]
    public void Empty_path_throws() =>
        Assert.ThrowsAny<ArgumentException>(() => PnpIdConverter.FromInstancePath(" "));
}
