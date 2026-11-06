using System.Text;
using System.Xml.Linq;
using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Scripting;

namespace GpuPvmManager.Core.Tests;

public class ComplianceTests
{
    [Theory]
    [InlineData(DriverSyncStatus.CantRead, "GPU driver hasn't been checked")]
    [InlineData(DriverSyncStatus.NeverSynced, "Drivers: Never synced")]
    [InlineData(DriverSyncStatus.HostDriverUpdated, "Drivers: Host driver updated")]
    public void Each_driver_status_names_its_own_problem(DriverSyncStatus status, string title)
    {
        var issue = Assert.Single(ComplianceChecker.Check(TestData.JulianPc() with { DriverStatus = status }, TestData.Host()));
        Assert.Equal(title, issue.Title);
    }

    [Fact]
    public void JulianPC_as_built_by_the_original_scripts_is_compliant() =>
        Assert.Empty(ComplianceChecker.Check(TestData.JulianPc(), TestData.Host()));

    [Fact]
    public void Each_R5_deviation_is_a_fixable_issue()
    {
        var vm = TestData.JulianPc() with
        {
            DynamicMemory = true,
            GuestControlledCacheTypes = false,
            LowMmioBytes = 128UL << 20,
            HighMmioBytes = 32 * TestData.GiB,   // 7900 XTX needs 64 GB
            AutomaticStopAction = "Save",
            CheckpointType = "Production",
        };
        var kinds = ComplianceChecker.Check(vm, TestData.Host()).Select(i => i.Kind).ToHashSet();

        Assert.Equal(
            new HashSet<ComplianceIssueKind>
            {
                ComplianceIssueKind.DynamicMemory, ComplianceIssueKind.GuestControlledCacheTypes,
                ComplianceIssueKind.LowMmio, ComplianceIssueKind.HighMmio,
                ComplianceIssueKind.AutomaticStopAction, ComplianceIssueKind.CheckpointType,
            },
            kinds);
        Assert.All(ComplianceChecker.Check(vm, TestData.Host()), i => Assert.True(i.Fixable));
    }

    [Theory]
    [InlineData("Time Synchronization")]
    [InlineData("Key-Value Pair Exchange")]
    [InlineData("VSS")]
    [InlineData("Guest Service Interface")]
    public void Each_R13_service_left_on_is_a_fixable_settings_issue(string service)
    {
        var vm = TestData.JulianPc() with { IntegrationServices = TestData.R13Services(service) };
        var issue = Assert.Single(ComplianceChecker.Check(vm, TestData.Host()));
        Assert.Equal(ComplianceIssueKind.IntegrationServices, issue.Kind);
        Assert.True(issue.Fixable);
        Assert.True(ComplianceChecker.IsSettingsIssue(issue.Kind));
        Assert.Contains(service, issue.Detail);
    }

    [Fact]
    public void Shutdown_and_heartbeat_may_be_on_or_off()
    {
        var off = TestData.R13Services().Select(s => s with { Enabled = false }).ToList();
        Assert.Empty(ComplianceChecker.Check(TestData.JulianPc() with { IntegrationServices = off }, TestData.Host()));
        Assert.Empty(ComplianceChecker.Check(TestData.JulianPc() with { IntegrationServices = TestData.R13Services() }, TestData.Host()));
    }

    [Fact]
    public void R13_is_matched_by_service_guid_not_localized_name()
    {
        var localized = TestData.R13Services().Select(s => s.Key == "2497F4DE-E9FA-4204-80E4-4B75C46419C0"
            ? s with { Name = "Zeitsynchronisierung", Enabled = true } : s).ToList();
        var issue = Assert.Single(ComplianceChecker.Check(TestData.JulianPc() with { IntegrationServices = localized }, TestData.Host()));
        Assert.Contains("Zeitsynchronisierung", issue.Detail);
    }

    [Fact]
    public void Larger_high_mmio_than_required_is_fine() =>
        Assert.Empty(ComplianceChecker.Check(TestData.JulianPc() with { HighMmioBytes = 128 * TestData.GiB }, TestData.Host()));

    [Fact]
    public void Generation_1_is_informational()
    {
        var issue = Assert.Single(ComplianceChecker.Check(TestData.JulianPc() with { Generation = 1 }, TestData.Host()));
        Assert.Equal(ComplianceIssueKind.NotGeneration2, issue.Kind);
        Assert.False(issue.Fixable);
    }

    [Fact]
    public void Gpu_missing_after_swap_is_flagged()
    {
        var host = TestData.Host(gpus: [TestData.IntelUhd770()]);
        Assert.Contains(ComplianceChecker.Check(TestData.JulianPc(), host), i => i.Kind == ComplianceIssueKind.GpuMissingOnHost);
    }

    [Fact]
    public void Server_policy_is_flagged_only_on_server()
    {
        Assert.Contains(ComplianceChecker.Check(TestData.JulianPc(), TestData.Host(server: true, policyCompliant: false)),
            i => i.Kind == ComplianceIssueKind.DevicePolicy && i.Fixable);
        Assert.Empty(ComplianceChecker.Check(TestData.JulianPc(), TestData.Host(server: false, policyCompliant: false)));
    }

    [Fact]
    public void Driver_status_needing_sync_is_flagged() =>
        Assert.Contains(ComplianceChecker.Check(TestData.JulianPc(driver: DriverSyncStatus.HostDriverUpdated), TestData.Host()),
            i => i.Kind == ComplianceIssueKind.DriverSync && i.Fixable);

    [Fact]
    public void Vm_without_gpu_is_only_checked_for_generation() =>
        Assert.Empty(ComplianceChecker.Check(TestData.PlainVm("x", VmState.Off, 2, 4), TestData.Host(policyCompliant: false)));
}

public class ProtocolTests
{
    [Theory]
    [InlineData("##progress|40|Copying driver files", 40, "Copying driver files")]
    [InlineData("##progress|150|x|y", 100, "x|y")]
    public void Progress_lines_parse(string line, int pct, string text)
    {
        Assert.True(ScriptProtocol.TryParseProgress(line, out var p));
        Assert.Equal(pct, p.Percent);
        Assert.Equal(text, p.Text);
    }

    [Theory]
    [InlineData("WARNING: something")]
    [InlineData("##progress|abc|x")]
    [InlineData(null)]
    public void Other_stderr_lines_are_not_progress(string? line) =>
        Assert.False(ScriptProtocol.TryParseProgress(line, out _));

    [Fact]
    public void Envelope_is_the_last_json_line_and_keeps_uint64_max()
    {
        var stdout = "noise\r\n{\"ok\":true,\"data\":{\"maxEncode\":\"18446744073709551615\"},\"error\":null}\r\n";
        var env = ScriptProtocol.ParseEnvelope(stdout)!;
        Assert.True(env.Ok);
        Assert.Equal("18446744073709551615", env.Data.GetProperty("maxEncode").GetString());
    }

    [Fact]
    public void Error_envelope_parses()
    {
        var env = ScriptProtocol.ParseEnvelope("{\"ok\":false,\"data\":null,\"error\":{\"message\":\"m\",\"category\":\"VmNotOff\",\"fullyQualifiedErrorId\":\"GpuPvm.VmNotOff\"}}")!;
        Assert.False(env.Ok);
        Assert.Equal("VmNotOff", env.Error!.Category);
    }

    [Fact]
    public void Missing_envelope_is_null() => Assert.Null(ScriptProtocol.ParseEnvelope("no json here"));

    [Theory]
    [InlineData("credentialBlob", true)]
    [InlineData("unattendBlob", true)]
    [InlineData("adminPassword", true)]
    [InlineData("vmId", false)]
    public void Secret_names_are_redacted(string name, bool secret) => Assert.Equal(secret, ScriptProtocol.IsSecretName(name));
}

public class UnattendTests
{
    private static readonly XNamespace U = "urn:schemas-microsoft-com:unattend";

    private static XDocument Build(string password = "P@ss<&>word") =>
        XDocument.Parse(UnattendBuilder.Build(new UnattendOptions("gamer", password, "JulianPC", "en-US", "en-US")));

    [Fact]
    public void Specialize_pass_prevents_device_encryption()
    {
        var specialize = Build().Root!.Elements(U + "settings").Single(s => (string?)s.Attribute("pass") == "specialize");
        Assert.Contains(specialize.Descendants(U + "Path"), p => p.Value == UnattendBuilder.PreventDeviceEncryptionCommand);
    }

    [Fact]
    public void Product_key_goes_in_the_specialize_pass_only_when_there_is_one()
    {
        Assert.Empty(Build().Descendants(U + "ProductKey"));
        var doc = XDocument.Parse(UnattendBuilder.Build(new UnattendOptions("gamer", "p", "JulianPC", "en-US", "en-US", "AAAAA-BBBBB-CCCCC-DDDDD-EEEEE")));
        var key = doc.Descendants(U + "ProductKey").Single();
        Assert.Equal("AAAAA-BBBBB-CCCCC-DDDDD-EEEEE", key.Value);
        Assert.Equal("specialize", (string?)key.Ancestors(U + "settings").Single().Attribute("pass"));
        Assert.Equal("Microsoft-Windows-Shell-Setup", (string?)key.Parent!.Attribute("name"));
    }

    [Theory]
    [InlineData(" aaaaa-bbbbb-ccccc-ddddd-11111 ", "AAAAA-BBBBB-CCCCC-DDDDD-11111")]
    [InlineData("AAAAA-BBBBB-CCCCC-DDDDD", null)]
    [InlineData("AAAAABBBBBCCCCCDDDDDEEEEE", null)]
    [InlineData("<AAA-BBBBB-CCCCC-DDDDD-EEEEE", null)]
    public void Product_key_form_is_checked(string key, string? expected) =>
        Assert.Equal(expected, UnattendBuilder.NormalizeProductKey(key));

    [Fact]
    public void Password_is_encoded_not_plain()
    {
        var doc = Build();
        var value = doc.Descendants(U + "Password").Single().Element(U + "Value")!.Value;
        Assert.Equal("P@ss<&>wordPassword", Encoding.Unicode.GetString(Convert.FromBase64String(value)));
        Assert.Equal("false", doc.Descendants(U + "PlainText").Single().Value);
        Assert.DoesNotContain("P@ss", doc.ToString());
    }

    [Fact]
    public void Admin_is_in_administrators()
    {
        var acct = Build().Descendants(U + "LocalAccount").Single();
        Assert.Equal("gamer", acct.Element(U + "Name")!.Value);
        Assert.Equal("Administrators", acct.Element(U + "Group")!.Value);
    }

    [Theory]
    [InlineData("JulianPC", "JulianPC")]
    [InlineData("My Gaming VM #1 extra long", "MyGamingVM1extr")]
    [InlineData("12345", "GPUVM12345")]
    [InlineData("!!!", "GPUVM")]
    public void Computer_name_is_netbios_safe(string input, string expected) =>
        Assert.Equal(expected, UnattendBuilder.SanitizeComputerName(input));
}
