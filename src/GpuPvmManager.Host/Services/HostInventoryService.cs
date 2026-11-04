using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>CPU, memory, switches, partitionable GPUs, host GPU driver and R1 policy state.</summary>
public sealed class HostInventoryService(PowerShellRunner runner, PolicyService policy, SettingsStore settings, ILogger<HostInventoryService> log)
{
    private readonly Lock _gate = new();
    private Dictionary<string, GpuDto> _driverCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _packages = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="includeDrivers">
    /// False skips the slow driver/VRAM queries and reuses the last full read (used by the 10 s Host page refresh).
    /// </param>
    public async Task<HostInfo> GetHostAsync(bool includeDrivers = true, CancellationToken ct = default)
    {
        Dictionary<string, GpuDto> cache;
        lock (_gate) cache = _driverCache;
        // During a Windows deploy, use what's already known instead of waiting minutes for DISM.
        var needDrivers = cache.Count == 0 || (includeDrivers && !PowerShellRunner.DismBusy);

        Dictionary<string, string> known;
        lock (_gate) known = new(_packages, StringComparer.OrdinalIgnoreCase);
        Task<HostInventoryDto> Read() => runner.RunAsync<HostInventoryDto>(ScriptNames.GetHostInventory,
            new { includeDrivers = needDrivers, knownPackages = known }, ScriptAccess.Read, ct: ct);
        var dto = await (needDrivers ? runner.WithDismAsync(Read, ct) : Read()).ConfigureAwait(false);

        var gpus = new List<PartitionableGpu>();
        foreach (var g in dto.Gpus)
        {
            var src = g;
            if (needDrivers)
            {
                lock (_gate)
                {
                    _driverCache[g.InstancePath] = g;
                    if (!string.IsNullOrEmpty(g.DriverPackageFolder)) _packages[$"{g.InfName}|{g.DriverVersion}"] = g.DriverPackageFolder;
                }
            }
            else if (cache.TryGetValue(g.InstancePath, out var cached))
            {
                src = g with
                {
                    VramBytes = cached.VramBytes,
                    DriverVersion = cached.DriverVersion,
                    DriverDate = cached.DriverDate,
                    InfName = cached.InfName,
                    DriverPackageFolder = cached.DriverPackageFolder,
                    FriendlyName = cached.FriendlyName,
                };
            }

            var gpu = Mapping.ToGpu(src);
            if (!string.Equals(gpu.PnpId, g.PnpId, StringComparison.OrdinalIgnoreCase))
                log.LogWarning("PnP ID conversion differs: app {App}, script {Script}", gpu.PnpId, g.PnpId);
            gpus.Add(gpu);
        }

        var compliant = dto.RequireSecureDeviceAssignment == 0 && dto.RequireSupportedDeviceAssignment == 0;
        return new HostInfo(
            dto.ComputerName, dto.OsCaption, dto.Build, dto.IsServerSku,
            dto.LogicalProcessors, dto.TotalMemoryBytes, dto.FreeMemoryBytes,
            PolicyCompliant: compliant,
            PolicyManagedByGpo: policy.LastGpo?.ManagedByGpo ?? false,
            gpus,
            dto.Switches.Select(s => new VmSwitchInfo(Guid.TryParse(s.Id, out var id) ? id : Guid.Empty, s.Name, s.SwitchType)).ToList())
        {
            IsDomainJoined = dto.IsDomainJoined,
            DisplayAdapterCount = dto.DisplayAdapterCount,
            DefaultVmPath = dto.DefaultVmPath,
            DefaultVhdPath = dto.DefaultVhdPath,
            RequireSecureDeviceAssignment = dto.RequireSecureDeviceAssignment,
            RequireSupportedDeviceAssignment = dto.RequireSupportedDeviceAssignment,
            Adapters = MapAdapters(dto.Adapters ?? [], gpus),
            SecureBootOn = dto.SecureBoot,
            TestSigningOn = dto.TestSigning,
        };
    }

    private IReadOnlyList<DisplayAdapter> MapAdapters(AdapterDto[] adapters, List<PartitionableGpu> gpus)
    {
        var memos = settings.Current.DedicatedGpus;
        var list = new List<DisplayAdapter>();
        foreach (var a in adapters)
        {
            var location = a.LocationPath ?? "";
            memos.TryGetValue(location, out var memo);
            var partitionable = gpus.FirstOrDefault(g => string.Equals(g.PnpId, a.PnpId, StringComparison.OrdinalIgnoreCase));
            var name = !string.IsNullOrWhiteSpace(a.FriendlyName) ? a.FriendlyName! : memo?.FriendlyName ?? $"GPU at {location}";
            var vram = a.VramBytes != 0 ? a.VramBytes : partitionable?.VramBytes ?? memo?.VramBytes ?? 0;
            list.Add(new DisplayAdapter(a.PnpId, location, name, a.DriverVersion ?? "", a.Status ?? "",
                a.IsPartitionable, a.IsDismounted,
                Guid.TryParse(a.AssignedVmId, out var vmId) ? vmId : null, a.AssignedVmName)
            {
                VendorSoftwareVersion = a.VendorSoftwareVersion ?? "",
                VramBytes = vram,
            });
        }
        return list;
    }

    /// <summary>Fills CommittedPercent per GPU from every VM's adapter on that instance path.</summary>
    public static HostInfo WithCommitted(HostInfo host, IReadOnlyList<VmInfo> vms) => host with
    {
        Gpus = host.Gpus.Select(g => g with
        {
            CommittedPercent = GpuAllocation.CommittedPercent(
                vms.Where(v => v.Gpu is not null &&
                               string.Equals(v.Gpu.InstancePath, g.InstancePath, StringComparison.OrdinalIgnoreCase))
                   .Select(v => v.Gpu!.Values.OptimalVram),
                g.Limits.MaxVram),
        }).ToList(),
    };
}
