using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GpuPvmManager.Core.Scripting;

/// <summary>Progress reported by a script on stderr as "##progress|&lt;percent&gt;|&lt;text&gt;".</summary>
public sealed record ScriptProgress(int Percent, string Text);

public sealed record ScriptError
{
    [JsonPropertyName("message")] public string Message { get; init; } = "";
    [JsonPropertyName("category")] public string Category { get; init; } = "";
    [JsonPropertyName("fullyQualifiedErrorId")] public string FullyQualifiedErrorId { get; init; } = "";
    [JsonPropertyName("scriptStackTrace")] public string? ScriptStackTrace { get; init; }
}

/// <summary>The one JSON object every script writes to stdout: { ok, data, error }.</summary>
public sealed record ScriptEnvelope
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("data")] public JsonElement Data { get; init; }
    [JsonPropertyName("error")] public ScriptError? Error { get; init; }
}

public static class ScriptProtocol
{
    public const string ProgressPrefix = "##progress|";

    /// <summary>Error categories raised by the scripts themselves (FullyQualifiedErrorId "GpuPvm.&lt;Category&gt;").</summary>
    public static class Categories
    {
        public const string VmNotOff = "VmNotOff";
        public const string GuestUnreadable = "GuestUnreadable";
        public const string NotFound = "NotFound";
        public const string DriverNotFound = "DriverNotFound";
        public const string Cancelled = "Cancelled";
        public const string InvalidArgument = "InvalidArgument";
        public const string Prerequisite = "Prerequisite";
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static bool TryParseProgress(string? line, out ScriptProgress progress)
    {
        progress = new ScriptProgress(0, "");
        if (line is null || !line.StartsWith(ProgressPrefix, StringComparison.Ordinal)) return false;
        var rest = line[ProgressPrefix.Length..];
        var bar = rest.IndexOf('|');
        if (bar < 0) return false;
        if (!int.TryParse(rest[..bar], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pct)) return false;
        progress = new ScriptProgress(Math.Clamp(pct, 0, 100), rest[(bar + 1)..]);
        return true;
    }

    /// <summary>
    /// Extracts the result object from stdout: the last non-empty line that starts with '{'. Anything a cmdlet
    /// leaked to stdout before it is ignored.
    /// </summary>
    public static ScriptEnvelope? ParseEnvelope(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        var lines = stdout.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim().TrimStart('﻿');
            if (line.Length == 0) continue;
            if (!line.StartsWith('{')) continue;
            try
            {
                return JsonSerializer.Deserialize<ScriptEnvelope>(line, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>Property names whose values are replaced with "***" when arguments are logged.</summary>
    public static bool IsSecretName(string name) =>
        name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("blob", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("unattend", StringComparison.OrdinalIgnoreCase);
}
