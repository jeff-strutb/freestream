using System.Text.Json.Serialization;

namespace GpuPvmManager.Core.Settings;

/// <summary>Machine-wide settings in %ProgramData%\GpuPvmManager\settings.json.</summary>
public sealed record AppSettings
{
    /// <summary>Empty = Get-VMHost VirtualMachinePath.</summary>
    [JsonPropertyName("defaultVmFolder")] public string DefaultVmFolder { get; init; } = "";

    /// <summary>Empty = Get-VMHost VirtualHardDiskPath.</summary>
    [JsonPropertyName("defaultVhdFolder")] public string DefaultVhdFolder { get; init; } = "";

    [JsonPropertyName("hostMemoryReserveGB")] public int HostMemoryReserveGB { get; init; } = 4;
    [JsonPropertyName("defaultVhdSizeGB")] public int DefaultVhdSizeGB { get; init; } = 256;
    [JsonPropertyName("defaultAllocationPercent")] public int DefaultAllocationPercent { get; init; } = 100;
    [JsonPropertyName("shutdownTimeoutSeconds")] public int ShutdownTimeoutSeconds { get; init; } = 120;
    [JsonPropertyName("checkForUpdates")] public bool CheckForUpdates { get; init; } = true;

    /// <summary>The first-run walkthrough was finished (it still shows while the host isn't ready).</summary>
    [JsonPropertyName("firstRunDone")] public bool FirstRunDone { get; init; }

    /// <summary>PnP ID -> driver version last seen at launch.</summary>
    [JsonPropertyName("lastSeenDriverVersions")]
    public Dictionary<string, string> LastSeenDriverVersions { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When the app last applied R1; used to detect a GPO refresh reverting it (R2).</summary>
    [JsonPropertyName("devicePolicyAppliedUtc")] public DateTimeOffset? DevicePolicyAppliedUtc { get; init; }

    /// <summary>
    /// GPUs dedicated to VMs, by PCIe location path: their name and VRAM, which Windows no longer reports once a GPU
    /// is dismounted from the host.
    /// </summary>
    [JsonPropertyName("dedicatedGpus")]
    public Dictionary<string, DedicatedGpuMemo> DedicatedGpus { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public ulong HostMemoryReserveBytes => (ulong)Math.Max(0, HostMemoryReserveGB) * Rules.ProvenRules.GiB;
}

public sealed record DedicatedGpuMemo(
    [property: JsonPropertyName("friendlyName")] string FriendlyName,
    [property: JsonPropertyName("pnpId")] string PnpId,
    [property: JsonPropertyName("vramBytes")] ulong VramBytes);
