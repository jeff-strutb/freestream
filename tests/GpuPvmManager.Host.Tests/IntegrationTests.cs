using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.PowerShell;
using GpuPvmManager.Host.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GpuPvmManager.Host.Tests;

/// <summary>Runs only on a real GPU-P host, elevated, with GPUPVM_INTEGRATION=1.</summary>
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute(string? requiresEnv = null)
    {
        if (Environment.GetEnvironmentVariable("GPUPVM_INTEGRATION") != "1")
            Skip = "Integration test: set GPUPVM_INTEGRATION=1 on a GPU-P host.";
        else if (requiresEnv is not null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(requiresEnv)))
            Skip = $"Integration test: set {requiresEnv}.";
    }
}

public sealed class HostFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "gpvm-int-" + Guid.NewGuid().ToString("N"));
    public AppPaths Paths { get; }
    public PowerShellRunner Runner { get; }
    public SettingsStore Settings { get; }
    public ManifestStore Manifests { get; }
    public PolicyService Policy { get; }
    public HostInventoryService Hosts { get; }
    public VmService Vms { get; }
    public InventoryService Inventory { get; }
    public GpuPartitionService Gpus { get; }
    public GuestProfileStore Profiles { get; }
    public CredentialStore Credentials { get; } = new();

    public HostFixture()
    {
        Paths = new AppPaths(Root);
        Directory.CreateDirectory(Root);
        foreach (var d in new[] { Paths.Scripts, Paths.Runs, Paths.Logs, Paths.Vms, Paths.Downloads }) Directory.CreateDirectory(d);
        Runner = new PowerShellRunner(new ScriptCatalog(Paths), Paths, NullLogger<PowerShellRunner>.Instance);
        Settings = new SettingsStore(Paths, NullLogger<SettingsStore>.Instance);
        Manifests = new ManifestStore(Paths, NullLogger<ManifestStore>.Instance);
        Policy = new PolicyService(Runner, Settings);
        Hosts = new HostInventoryService(Runner, Policy, Settings, NullLogger<HostInventoryService>.Instance);
        Profiles = new GuestProfileStore(Paths, NullLogger<GuestProfileStore>.Instance);
        Vms = new VmService(Runner, Manifests, Settings, Profiles);
        Inventory = new InventoryService(Hosts, Vms, Settings);
        Gpus = new GpuPartitionService(Runner);
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }
}

public class IntegrationTests(HostFixture f) : IClassFixture<HostFixture>
{
    [IntegrationFact]
    public async Task Prerequisites_pass()
    {
        var r = await new StartupChecks(f.Runner).RunAsync();
        Assert.True(r.Passed, $"{r.Title}: {r.Message}");
    }

    [IntegrationFact]
    public async Task Host_inventory_reports_partitionable_gpus_with_R9_maxima()
    {
        var host = await f.Hosts.GetHostAsync();
        Assert.NotEmpty(host.Gpus);
        Assert.True(host.LogicalProcessors >= 2);
        foreach (var g in host.Gpus)
        {
            Assert.Equal(PnpIdConverter.FromInstancePath(g.InstancePath), g.PnpId);
            Assert.Equal(ProvenRules.NormalizedFull, g.Limits.MaxVram);
            Assert.Equal(ProvenRules.NormalizedFullEncode, g.Limits.MaxEncode);
            Assert.Contains(32, g.ValidPartitionCounts);
            Assert.NotEqual(g.PnpId, g.FriendlyName);
        }
        Assert.NotEmpty(host.Adapters);
        Assert.All(host.Adapters.Where(a => !a.IsDismounted), a => Assert.False(string.IsNullOrEmpty(a.LocationPath)));
        // The discrete card has VRAM and a driver (Intel iGPU VRAM may report 0).
        Assert.Contains(host.Gpus, g => g.VramBytes >= 8 * ProvenRules.GiB && g.DriverVersion.Length > 0 && g.DriverPackageFolder.Length > 0);
    }

    [IntegrationFact("GPUPVM_COMPLIANT_VM")]
    public async Task Vm_built_by_the_original_scripts_is_compliant()
    {
        var name = Environment.GetEnvironmentVariable("GPUPVM_COMPLIANT_VM")!;
        var snap = await f.Inventory.LoadAsync();
        var vm = snap.Vms.Single(v => v.Name == name);
        var detail = await f.Inventory.LoadVmAsync(vm.Id, snap.Host, readGuest: vm.IsOff);
        Assert.Empty(detail.Issues);
    }

    /// <summary>Needs an Off scratch VM with a GPU adapter (GPUPVM_TEST_VM = its name). Restores 100% afterwards.</summary>
    [IntegrationFact("GPUPVM_TEST_VM")]
    public async Task Allocation_round_trips_exactly_through_Hyper_V()
    {
        var name = Environment.GetEnvironmentVariable("GPUPVM_TEST_VM")!;
        var snap = await f.Inventory.LoadAsync();
        var vm = snap.Vms.Single(v => v.Name == name);
        Assert.Equal(VmState.Off, vm.State);
        var gpu = snap.Host.FindGpu(vm.Gpu!.InstancePath)!;

        try
        {
            await f.Gpus.ApplyAsync(vm.Id, gpu, 50);
            var at50 = await f.Inventory.LoadVmAsync(vm.Id, snap.Host, readGuest: false);
            Assert.Equal(GpuAllocation.Compute(gpu.Limits, 50), at50.Gpu!.Values);
            Assert.Equal(50, at50.Gpu.AllocationPercent);
        }
        finally
        {
            await f.Gpus.ApplyAsync(vm.Id, gpu, 100);
        }
        var at100 = await f.Inventory.LoadVmAsync(vm.Id, snap.Host, readGuest: false);
        Assert.Equal(gpu.Limits.MaxEncode, at100.Gpu!.Values.OptimalEncode);
    }

    [IntegrationFact]
    public async Task Runner_parses_progress_and_error_envelopes()
    {
        var script = Path.Combine(f.Root, "contract-test.ps1");
        var body = ScriptCatalog.ReadEmbeddedText(ScriptNames.RemoveGpuPartition);
        // Reuse the real prelude; replace the body with a progress line and a categorized failure.
        var start = body.IndexOf("& {", StringComparison.Ordinal) + 3;
        var end = body.IndexOf("} | Out-Null", StringComparison.Ordinal);
        var test = body[..start] + "\r\n        Send-Progress 42 'half way'\r\n        Stop-WithCategory 'VmNotOff' 'test failure'\r\n    " + body[end..];
        await File.WriteAllTextAsync(script, test, new System.Text.UTF8Encoding(true));

        var reports = new List<ScriptProgress>();
        var ex = await Assert.ThrowsAsync<ScriptFailedException>(() =>
            f.Runner.RunFileAsync("contract-test", script, new { }, ScriptAccess.Read, new SyncProgress<ScriptProgress>(reports.Add), default));
        Assert.Equal("VmNotOff", ex.Category);
        Assert.Equal("test failure", ex.Error.Message);
        Assert.Contains(reports, p => p.Percent == 42 && p.Text == "half way");
    }

    [IntegrationFact]
    public async Task Dpapi_blob_decrypts_inside_windows_powershell()
    {
        var script = Path.Combine(f.Root, "dpapi-test.ps1");
        var body = ScriptCatalog.ReadEmbeddedText(ScriptNames.RemoveGpuPartition);
        var start = body.IndexOf("& {", StringComparison.Ordinal) + 3;
        var end = body.IndexOf("} | Out-Null", StringComparison.Ordinal);
        var test = body[..start] + "\r\n        $script:Result = [ordered]@{ plain = (Unprotect-Blob ([string]$A.blob)) }\r\n    " + body[end..];
        await File.WriteAllTextAsync(script, test, new System.Text.UTF8Encoding(true));

        var secret = "päss\"w<o>rd";
        var data = await f.Runner.RunFileAsync("dpapi-test", script, new { blob = f.Credentials.ProtectStringForScript(secret) },
            ScriptAccess.Read, null, default);
        Assert.Equal(secret, data.GetProperty("plain").GetString());
    }
}

public class DriverSourceIntegrationTests(HostFixture f) : IClassFixture<HostFixture>
{
    /// <summary>Reads the vendor's site for the host's discrete GPU (network). AMD: needs RadeonSoftwareVersion in the registry.</summary>
    [IntegrationFact]
    public async Task Latest_driver_is_found_for_the_discrete_gpu()
    {
        var host = await f.Hosts.GetHostAsync();
        var gpu = host.Adapters.Where(a => a.Vendor is GpuPvmManager.Core.Models.GpuVendor.Amd or GpuPvmManager.Core.Models.GpuVendor.Nvidia)
            .OrderByDescending(a => a.VramBytes).First();
        var vendors = new VendorDriverService(new DownloadService(f.Paths, NullLogger<DownloadService>.Instance), NullLogger<VendorDriverService>.Instance);
        var check = await vendors.CheckAsync(gpu);
        Assert.Null(check.Unavailable);
        Assert.NotNull(check.Latest);
        Assert.False(string.IsNullOrEmpty(check.Installed), "The installed vendor version couldn't be read (AMD: RadeonSoftwareVersion).");
    }
}
