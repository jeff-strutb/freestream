using System.Text.Json;
using System.Text.Json.Serialization;

namespace GpuPvmManager.Core.Drivers;

/// <summary>
/// Driver sync manifest. Stored in the guest at C:\Windows\System32\HostDriverStore\GpuPvmManager.json
/// and mirrored on the host at %ProgramData%\GpuPvmManager\vms\&lt;VMId&gt;.json.
/// </summary>
public sealed record DriverManifest
{
    public const int CurrentSchema = 1;

    [JsonPropertyName("schema")] public int Schema { get; init; } = CurrentSchema;
    [JsonPropertyName("gpuPnpId")] public string GpuPnpId { get; init; } = "";
    [JsonPropertyName("friendlyName")] public string FriendlyName { get; init; } = "";
    [JsonPropertyName("driverVersion")] public string DriverVersion { get; init; } = "";
    [JsonPropertyName("driverDate")] public string DriverDate { get; init; } = "";
    [JsonPropertyName("infName")] public string InfName { get; init; } = "";
    [JsonPropertyName("repoFolders")] public IReadOnlyList<string> RepoFolders { get; init; } = [];
    [JsonPropertyName("looseFiles")] public IReadOnlyList<string> LooseFiles { get; init; } = [];
    /// <summary>Copied folders holding AMD's OpenGL driver (atio6axx.dll). Empty in manifests written before the app copied it.</summary>
    [JsonPropertyName("openGlFolders")] public IReadOnlyList<string> OpenGlFolders { get; init; } = [];
    [JsonPropertyName("syncedUtc")] public DateTimeOffset SyncedUtc { get; init; }
    [JsonPropertyName("method")] public string Method { get; init; } = "offline";
    [JsonPropertyName("appVersion")] public string AppVersion { get; init; } = "";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Parses manifest JSON; tolerates a UTF-8 BOM. Returns null for empty input.</summary>
    public static DriverManifest? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        json = json.TrimStart('\uFEFF');
        return JsonSerializer.Deserialize<DriverManifest>(json, JsonOptions);
    }
}

public static class ManifestMethods
{
    public const string Offline = "offline";
    public const string PowerShellDirect = "powershell-direct";

    /// <summary>
    /// Host-side record only: the guest already had the host's package folder but no manifest (synced by the
    /// original scripts). Lists no loose files, so the app never deletes files it didn't copy.
    /// </summary>
    public const string External = "external";
}
