using System.Text.Json;
using System.Text.Json.Serialization;
using GpuPvmManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>What the app knows about a guest that Hyper-V doesn't report (R13 turns off Data Exchange).</summary>
public sealed record GuestProfile
{
    [JsonPropertyName("guestOs")] public GuestOs GuestOs { get; init; } = GuestOs.Unknown;

    /// <summary>Linux: the address SSH connects to (host name or IP).</summary>
    [JsonPropertyName("linuxAddress")] public string? LinuxAddress { get; init; }

    [JsonPropertyName("linuxPort")] public int LinuxPort { get; init; } = 22;

    /// <summary>Linux GPU-P: the dxgkrnl branch and WSL release last installed.</summary>
    [JsonPropertyName("dxgkrnlBranch")] public string? DxgkrnlBranch { get; init; }
    [JsonPropertyName("wslVersion")] public string? WslVersion { get; init; }

    /// <summary>Dedicated GPU: the vendor driver version last installed in the guest.</summary>
    [JsonPropertyName("guestVendorDriver")] public string? GuestVendorDriver { get; init; }
}

/// <summary>%ProgramData%\GpuPvmManager\vms\&lt;VMId&gt;.profile.json.</summary>
public sealed class GuestProfileStore(AppPaths paths, ILogger<GuestProfileStore> log)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private string PathFor(Guid vmId) => Path.Combine(paths.Vms, $"{vmId}.profile.json");

    public GuestProfile Get(Guid vmId)
    {
        var p = PathFor(vmId);
        if (!File.Exists(p)) return new GuestProfile();
        try
        {
            return JsonSerializer.Deserialize<GuestProfile>(File.ReadAllText(p), Options) ?? new GuestProfile();
        }
        catch (JsonException ex)
        {
            log.LogWarning(ex, "Guest profile {Path} is invalid", p);
            return new GuestProfile();
        }
    }

    public void Save(Guid vmId, GuestProfile profile) => AtomicFile.WriteAllText(PathFor(vmId), JsonSerializer.Serialize(profile, Options));

    public void Update(Guid vmId, Func<GuestProfile, GuestProfile> change) => Save(vmId, change(Get(vmId)));

    /// <summary>The chosen OS, else inferred: the Microsoft UEFI CA template is what Linux guests use.</summary>
    public GuestOs Resolve(Guid vmId, string secureBootTemplate)
    {
        var chosen = Get(vmId).GuestOs;
        if (chosen != GuestOs.Unknown) return chosen;
        if (secureBootTemplate.Contains("UEFICertificateAuthority", StringComparison.OrdinalIgnoreCase)) return GuestOs.Linux;
        if (secureBootTemplate.Contains("MicrosoftWindows", StringComparison.OrdinalIgnoreCase)) return GuestOs.Windows;
        return GuestOs.Unknown;
    }
}
