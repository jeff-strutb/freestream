using GpuPvmManager.Host.PowerShell;
using GpuPvmManager.Host.Services;
using Microsoft.Extensions.DependencyInjection;

namespace GpuPvmManager.Host;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddGpuPvmHost(this IServiceCollection services, AppPaths paths)
    {
        services.AddSingleton(paths);
        services.AddSingleton<ScriptCatalog>();
        services.AddSingleton<PowerShellRunner>();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<ManifestStore>();
        services.AddSingleton<OperationJournal>();
        services.AddSingleton<CredentialStore>();
        services.AddSingleton<PolicyService>();
        services.AddSingleton<HostInventoryService>();
        services.AddSingleton<VmService>();
        services.AddSingleton<GpuPartitionService>();
        services.AddSingleton<DriverSyncService>();
        services.AddSingleton<ImageDeployService>();
        services.AddSingleton<DiagnosticsService>();
        services.AddSingleton<InventoryService>();
        services.AddSingleton<VmOperations>();
        services.AddSingleton<StartupChecks>();
        services.AddSingleton<GuestProfileStore>();
        services.AddSingleton<DownloadService>();
        services.AddSingleton<VendorDriverService>();
        services.AddSingleton<HostDriverUpdateService>();
        services.AddSingleton<DedicatedGpuService>();
        services.AddSingleton<LinuxGuestService>();
        services.AddSingleton<LinuxDeployService>();
        services.AddSingleton<OsLibraryService>();
        return services;
    }
}
