using GpuPvmManager.Core.Models;

namespace GpuPvmManager.Core.Rules;

/// <summary>
/// R9 / R10 allocation math. All arithmetic is integer (UInt128), never double, so that
/// 100% round-trips to exactly the host Max* values, including Encode at UInt64.MaxValue.
/// </summary>
public static class GpuAllocation
{
    public const int MinPercent = 5;
    public const int MaxPercent = 100;
    public const int Step = 5;

    /// <summary>
    /// For an allocation of p%: Max* = Optimal* = round(host Max* x p / 100), Min* = host Min*.
    /// Rounding is half-up.
    /// </summary>
    public static GpuResourceLimits Compute(GpuResourceLimits host, int percent)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (percent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), percent, "Allocation must be between 1 and 100 percent.");

        var vram = Scale(host.MaxVram, percent);
        var encode = Scale(host.MaxEncode, percent);
        var decode = Scale(host.MaxDecode, percent);
        var compute = Scale(host.MaxCompute, percent);

        return new GpuResourceLimits(
            host.MinVram, vram, vram,
            host.MinEncode, encode, encode,
            host.MinDecode, decode, decode,
            host.MinCompute, compute, compute);
    }

    /// <summary>round(max x percent / 100), half-up, exact for the full UInt64 range.</summary>
    public static ulong Scale(ulong max, int percent)
    {
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
        UInt128 product = (UInt128)max * (uint)percent;
        return (ulong)((product + 50) / 100);
    }

    /// <summary>
    /// AllocationPercent derived from OptimalVram / host MaxVram, rounded to the nearest 5 (half-up), capped at 100.
    /// Returns 0 when the adapter has no allocation set or the host max is unknown.
    /// </summary>
    public static int DerivePercent(ulong optimalVram, ulong hostMaxVram)
    {
        if (hostMaxVram == 0 || optimalVram == 0) return 0;
        // k = round(optimal * 20 / max); percent = 5k.
        UInt128 numerator = (UInt128)optimalVram * 40 + hostMaxVram;
        UInt128 denominator = (UInt128)hostMaxVram * 2;
        var k = (int)Math.Min((ulong)(numerator / denominator), 20UL);
        return k * Step;
    }

    /// <summary>Committed percentage on one GPU: sum(OptimalPartitionVRAM) / host MaxPartitionVRAM x 100.</summary>
    public static double CommittedPercent(IEnumerable<ulong> optimalVrams, ulong hostMaxVram)
    {
        if (hostMaxVram == 0) return 0;
        // decimal (max ~7.9e28) holds any realistic sum of VRAM values exactly.
        decimal sum = 0;
        foreach (var v in optimalVrams) sum += v;
        return (double)(sum * 100m / hostMaxVram);
    }

    public static bool IsValidPercent(int percent) =>
        percent is >= MinPercent and <= MaxPercent && percent % Step == 0;
}
