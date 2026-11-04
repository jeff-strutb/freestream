using System.Text.RegularExpressions;

namespace GpuPvmManager.Core.Models;

public enum GuestOs { Unknown, Windows, Linux }

/// <summary>How a host GPU is used.</summary>
public enum GpuMode
{
    /// <summary>Only the host uses it.</summary>
    HostOnly,
    /// <summary>GPU-P: shared by the host and any number of VMs.</summary>
    Partitioned,
    /// <summary>DDA: dismounted from the host and assigned to one VM, which sees the real card.</summary>
    Dedicated,
}

public enum GpuVendor { Other, Amd, Nvidia, Intel }

/// <summary>
/// A host display adapter, including ones dismounted for DDA (which no longer show as display devices).
/// </summary>
public sealed record DisplayAdapter(
    string PnpId, string LocationPath, string FriendlyName, string DriverVersion, string Status,
    bool IsPartitionable, bool IsDismounted, Guid? AssignedVmId, string? AssignedVmName)
{
    /// <summary>AMD's RadeonSoftwareVersion (e.g. 26.9.2) from the display class key; empty for other vendors.</summary>
    public string VendorSoftwareVersion { get; init; } = "";
    public ulong VramBytes { get; init; }

    public GpuVendor Vendor => PciIds.Vendor(PnpId);
    public string DeviceId => PciIds.DeviceId(PnpId);
}

/// <summary>A GPU dedicated (DDA) to a VM.</summary>
public sealed record DedicatedGpu(string LocationPath, string InstanceId, string FriendlyName);

public static partial class PciIds
{
    [GeneratedRegex(@"VEN_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VenRx();

    [GeneratedRegex(@"DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex DevRx();

    public static string VendorId(string pnpOrHardwareId) => VenRx().Match(pnpOrHardwareId) is { Success: true } m ? m.Groups[1].Value.ToUpperInvariant() : "";

    public static string DeviceId(string pnpOrHardwareId) => DevRx().Match(pnpOrHardwareId) is { Success: true } m ? m.Groups[1].Value.ToUpperInvariant() : "";

    public static GpuVendor Vendor(string pnpOrHardwareId) => VendorId(pnpOrHardwareId) switch
    {
        "1002" => GpuVendor.Amd,
        "10DE" => GpuVendor.Nvidia,
        "8086" => GpuVendor.Intel,
        _ => GpuVendor.Other,
    };
}
