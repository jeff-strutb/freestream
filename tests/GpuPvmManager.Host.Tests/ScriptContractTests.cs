using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Tests;

/// <summary>Static checks of the embedded scripts against the runner contract. No PowerShell needed.</summary>
public class ScriptContractTests
{
    public static TheoryData<string> Scripts()
    {
        var d = new TheoryData<string>();
        foreach (var s in ScriptNames.All) d.Add(s);
        return d;
    }

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Script_is_embedded_and_follows_the_contract(string name)
    {
        var text = ScriptCatalog.ReadEmbeddedText(name);

        Assert.Contains("$ErrorActionPreference = 'Stop'", text);
        Assert.Contains("param([Parameter(Mandatory = $true)][string]$ArgsJson)", text);
        Assert.Contains("Write-Envelope $true $script:Result $null", text);
        Assert.Contains("Write-Envelope $false $null (ConvertTo-ErrorObject $_)", text);
        // Scripts never prompt.
        Assert.DoesNotContain("Read-Host", text);
        Assert.DoesNotContain("Get-Credential", text);
        // Nothing but the envelope may reach stdout.
        Assert.DoesNotMatch(new Regex(@"^\s*Write-(Host|Output)\b", RegexOptions.Multiline), text);
    }

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Script_is_ascii(string name)
    {
        var bytes = ScriptCatalog.ReadEmbedded(name);
        Assert.True(bytes.Skip(3).All(b => b < 0x80), $"{name}.ps1 contains non-ASCII bytes");
    }

    [Theory]
    [InlineData(ScriptNames.DeployWindowsImage)]
    [InlineData(ScriptNames.SyncGpuDriverOffline)]
    [InlineData(ScriptNames.GetWindowsEditions)]
    public void Scripts_that_mount_dismount_in_finally(string name)
    {
        var text = ScriptCatalog.ReadEmbeddedText(name);
        var finallyIndex = text.LastIndexOf("finally", StringComparison.Ordinal);
        Assert.True(finallyIndex > 0);
        Assert.Matches(new Regex("Dismount-(VHD|DiskImage)"), text[finallyIndex..]);
    }

    [Fact]
    public void Add_adapter_always_passes_instance_path()
    {
        var text = ScriptCatalog.ReadEmbeddedText(ScriptNames.SetGpuPartition);
        foreach (Match m in Regex.Matches(text, @"Add-VMGpuPartitionAdapter[^\r\n]*"))
            Assert.Contains("-InstancePath", m.Value);
    }

    [Fact]
    public void R13_scripts_only_disable_integration_services()
    {
        foreach (var name in new[] { ScriptNames.NewGpuVm, ScriptNames.SetVmResources })
        {
            var text = ScriptCatalog.ReadEmbeddedText(name);
            Assert.Contains("Disable-VMIntegrationService", text);
            Assert.DoesNotContain("Enable-VMIntegrationService", text);
        }
    }

    [Fact]
    public void Embedded_scripts_have_a_utf8_bom()
    {
        var bytes = ScriptCatalog.ReadEmbedded(ScriptNames.GetHostInventory);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
    }

    [Fact]
    public void Materialized_file_name_is_the_content_hash()
    {
        var root = Path.Combine(Path.GetTempPath(), "gpvm-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var catalog = new ScriptCatalog(new AppPaths(root));
            var path = catalog.Materialize(ScriptNames.TestPrerequisites);
            Assert.Equal(ScriptCatalog.Hash(File.ReadAllBytes(path)) + ".ps1", Path.GetFileName(path));
            Assert.Equal(path, catalog.Materialize(ScriptNames.TestPrerequisites));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Logged_arguments_are_redacted()
    {
        var node = JsonNode.Parse("""{"vmId":"x","credentialBlob":"secret","nested":{"adminPassword":"p"},"list":[{"unattendBlob":"u"}]}""")!;
        var redacted = PowerShellRunner.Redact(node).ToJsonString();
        Assert.DoesNotContain("secret", redacted);
        Assert.DoesNotContain("\"p\"", redacted);
        Assert.DoesNotContain("\"u\"", redacted);
        Assert.Contains("\"vmId\":\"x\"", redacted);
    }
}
