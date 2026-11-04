namespace GpuPvmManager.Core.Rules;

/// <summary>
/// Converts a partitionable GPU instance path (Get-VMHostPartitionableGpu .Name) to a PnP instance ID:
/// strip \\?\, cut at #{, replace # with \, drop a trailing \GPUPARAV. The result is upper-cased so it
/// compares equal to Get-PnpDevice / Win32_PnPSignedDriver DeviceID values.
/// </summary>
public static class PnpIdConverter
{
    private const string LongPathPrefix = @"\\?\";
    private const string GpuParavSuffix = @"\GPUPARAV";

    public static string FromInstancePath(string instancePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instancePath);

        var s = instancePath.Trim();
        if (s.StartsWith(LongPathPrefix, StringComparison.Ordinal))
            s = s[LongPathPrefix.Length..];

        var cut = s.IndexOf("#{", StringComparison.Ordinal);
        if (cut >= 0)
            s = s[..cut];

        s = s.Replace('#', '\\');

        if (s.EndsWith(GpuParavSuffix, StringComparison.OrdinalIgnoreCase))
            s = s[..^GpuParavSuffix.Length];

        return s.ToUpperInvariant();
    }
}
