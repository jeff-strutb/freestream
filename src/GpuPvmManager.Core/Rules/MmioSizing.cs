using System.Numerics;

namespace GpuPvmManager.Core.Rules;

/// <summary>R6: HighMemoryMappedIoSpace = max(32 GB, 2 x nextPow2(VRAM in GB)).</summary>
public static class MmioSizing
{
    /// <summary>
    /// VRAM is converted to whole GiB by rounding up, so a card reporting slightly under its
    /// marketed size (e.g. 23.98 GiB) still sizes as 24 GiB.
    /// 16 GB -> 32 GB, 24 GB -> 64 GB, 8 GB -> 32 GB, 48 GB -> 128 GB.
    /// </summary>
    public static ulong HighMmioBytes(ulong vramBytes)
    {
        var gb = (vramBytes + ProvenRules.GiB - 1) / ProvenRules.GiB;
        var pow2 = gb <= 1 ? 1UL : BitOperations.RoundUpToPowerOf2(gb);
        var mmioGb = Math.Max(ProvenRules.MinHighMmioBytes / ProvenRules.GiB, 2 * pow2);
        return mmioGb * ProvenRules.GiB;
    }
}
