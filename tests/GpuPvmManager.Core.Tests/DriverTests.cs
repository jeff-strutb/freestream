using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;

namespace GpuPvmManager.Core.Tests;

public class ManifestDiffTests
{
    private static DriverManifest Old(string[] repos, string[] loose) => new() { RepoFolders = repos, LooseFiles = loose };

    [Fact]
    public void Added_removed_and_unchanged_are_split()
    {
        var prev = Old(["u01.inf_amd64_aaa", "u02.inf_amd64_bbb"], [@"C:\Windows\System32\a.dll", @"C:\Windows\SysWOW64\b.dll"]);
        var d = ManifestDiff.Compute(prev,
            ["U01.INF_AMD64_AAA", "u03.inf_amd64_ccc"],
            [@"c:\windows\system32\A.dll", @"C:\Windows\System32\c.dll"]);

        Assert.Equal(new[] { "u03.inf_amd64_ccc" }, d.AddedRepoFolders);
        Assert.Equal(new[] { "u02.inf_amd64_bbb" }, d.RemovedRepoFolders);
        Assert.Equal(new[] { "U01.INF_AMD64_AAA" }, d.UnchangedRepoFolders);
        Assert.Equal(new[] { @"C:\Windows\System32\c.dll" }, d.AddedLooseFiles);
        Assert.Equal(new[] { @"C:\Windows\SysWOW64\b.dll" }, d.RemovedLooseFiles);
        Assert.Equal(new[] { @"c:\windows\system32\A.dll" }, d.UnchangedLooseFiles);
    }

    [Fact]
    public void No_previous_manifest_means_everything_added_nothing_removed()
    {
        var d = ManifestDiff.Compute(null, ["r1"], ["f1"]);
        Assert.Equal(new[] { "r1" }, d.AddedRepoFolders);
        Assert.Empty(d.RemovedRepoFolders);
        Assert.Equal(new[] { "f1" }, d.AddedLooseFiles);
        Assert.Empty(d.RemovedLooseFiles);
    }

    [Fact]
    public void Identical_sets_are_unchanged()
    {
        var d = ManifestDiff.Compute(Old(["r1"], ["f1"]), ["r1"], ["f1"]);
        Assert.Empty(d.AddedRepoFolders);
        Assert.Empty(d.RemovedRepoFolders);
        Assert.Empty(d.AddedLooseFiles);
        Assert.Empty(d.RemovedLooseFiles);
    }

    [Fact]
    public void Manifest_round_trips_and_tolerates_bom()
    {
        var m = TestData.ManifestFor(TestData.Amd7900Xtx());
        var parsed = DriverManifest.Parse("\uFEFF" + m.ToJson())!;
        Assert.Equal(m.GpuPnpId, parsed.GpuPnpId);
        Assert.Equal(m.RepoFolders, parsed.RepoFolders);
        Assert.Equal(m.SyncedUtc, parsed.SyncedUtc);
        Assert.Contains("\"gpuPnpId\"", m.ToJson());
    }
}

public class DriverSyncEvaluatorTests
{
    private static readonly PartitionableGpu Gpu = TestData.Amd7900Xtx();

    [Fact]
    public void Matching_manifest_is_up_to_date() =>
        Assert.Equal(DriverSyncStatus.UpToDate,
            DriverSyncEvaluator.Evaluate(true, Gpu, TestData.ManifestFor(Gpu), true, false));

    [Fact]
    public void Newer_host_driver_is_detected() =>
        Assert.Equal(DriverSyncStatus.HostDriverUpdated,
            DriverSyncEvaluator.Evaluate(true, Gpu with { DriverVersion = "32.0.21025.2000" }, TestData.ManifestFor(Gpu), true, false));

    [Fact]
    public void New_package_folder_is_detected() =>
        Assert.Equal(DriverSyncStatus.HostDriverUpdated,
            DriverSyncEvaluator.Evaluate(true, Gpu with { DriverPackageFolder = "u0499999.inf_amd64_new" }, TestData.ManifestFor(Gpu), true, false));

    [Fact]
    public void Amd_windows_copy_without_opengl_is_flagged() =>
        Assert.Equal(DriverSyncStatus.NoOpenGl,
            DriverSyncEvaluator.Evaluate(true, Gpu, TestData.ManifestFor(Gpu) with { OpenGlFolders = [] }, true, false));

    [Fact]
    public void Manifest_from_before_opengl_copy_parses_as_flagged()
    {
        var json = TestData.ManifestFor(Gpu).ToJson().Replace("\"openGlFolders\"", "\"unused\"");
        Assert.Equal(DriverSyncStatus.NoOpenGl, DriverSyncEvaluator.Evaluate(true, Gpu, DriverManifest.Parse(json), true, false));
    }

    [Fact]
    public void Linux_copy_needs_no_windows_opengl() =>
        Assert.Equal(DriverSyncStatus.UpToDate,
            DriverSyncEvaluator.Evaluate(true, Gpu, TestData.ManifestFor(Gpu) with { OpenGlFolders = [], Method = "ssh" }, true, false));

    [Fact]
    public void Newer_host_driver_outranks_missing_opengl() =>
        Assert.Equal(DriverSyncStatus.HostDriverUpdated,
            DriverSyncEvaluator.Evaluate(true, Gpu with { DriverVersion = "32.0.21025.2000" }, TestData.ManifestFor(Gpu) with { OpenGlFolders = [] }, true, false));

    [Fact]
    public void Manifest_for_other_device_is_different_gpu() =>
        Assert.Equal(DriverSyncStatus.DifferentGpu,
            DriverSyncEvaluator.Evaluate(true, Gpu, TestData.ManifestFor(TestData.IntelUhd770()), true, false));

    [Fact]
    public void No_manifest_is_never_synced() =>
        Assert.Equal(DriverSyncStatus.NeverSynced, DriverSyncEvaluator.Evaluate(true, Gpu, null, true, false));

    [Fact]
    public void Unreadable_is_cant_read() =>
        Assert.Equal(DriverSyncStatus.CantRead, DriverSyncEvaluator.Evaluate(true, Gpu, null, false, false));

    [Fact]
    public void Manual_install_waits_for_windows() =>
        Assert.Equal(DriverSyncStatus.WaitingForWindowsInstallation, DriverSyncEvaluator.Evaluate(true, Gpu, null, true, true));

    [Fact]
    public void No_adapter_is_not_applicable() =>
        Assert.Equal(DriverSyncStatus.NotApplicable, DriverSyncEvaluator.Evaluate(false, null, null, true, false));

    [Fact]
    public void Driver_change_detection()
    {
        var seen = new Dictionary<string, string> { [TestData.AmdPnpId.ToLowerInvariant()] = "32.0.1" };
        var changes = DriverChangeDetector.Detect(seen, [Gpu, TestData.IntelUhd770()]);
        var c = Assert.Single(changes);
        Assert.Equal("32.0.1", c.OldVersion);
        Assert.Equal(Gpu.DriverVersion, c.NewVersion);

        Assert.Empty(DriverChangeDetector.Detect(new Dictionary<string, string> { [Gpu.PnpId] = Gpu.DriverVersion }, [Gpu]));
    }
}
