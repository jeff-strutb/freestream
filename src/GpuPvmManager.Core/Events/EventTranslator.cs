using System.Text.Json;
using System.Text.Json.Serialization;

namespace GpuPvmManager.Core.Events;

/// <summary>One Hyper-V event log record. Level follows Windows: 1 Critical, 2 Error, 3 Warning, 4 Information.</summary>
public sealed record HyperVEvent(string LogName, int Id, int Level, DateTimeOffset TimeCreated, string Message)
{
    public bool IsErrorOrWorse => Level is 1 or 2;
}

public sealed record KnownEvent
{
    [JsonPropertyName("key")] public string Key { get; init; } = "";
    /// <summary>VMMS, Worker, Compute or Cmdlet.</summary>
    [JsonPropertyName("log")] public string Log { get; init; } = "";
    [JsonPropertyName("id")] public int? Id { get; init; }
    [JsonPropertyName("patterns")] public IReadOnlyList<string> Patterns { get; init; } = [];
    /// <summary>All patterns must match (default: any).</summary>
    [JsonPropertyName("matchAll")] public bool MatchAll { get; init; }
    [JsonPropertyName("cause")] public string Cause { get; init; } = "";
    [JsonPropertyName("fix")] public string Fix { get; init; } = "";
    [JsonPropertyName("fixAction")] public string? FixAction { get; init; }
    /// <summary>Generic event that is always paired with a more specific one; used only if nothing else matches.</summary>
    [JsonPropertyName("paired")] public bool Paired { get; init; }
}

public sealed record KnownEventTable
{
    [JsonPropertyName("schema")] public int Schema { get; init; } = 1;
    [JsonPropertyName("entries")] public IReadOnlyList<KnownEvent> Entries { get; init; } = [];

    public static KnownEventTable Parse(string json) =>
        JsonSerializer.Deserialize<KnownEventTable>(json) ?? new KnownEventTable();

    /// <summary>The table shipped with the app.</summary>
    public static KnownEventTable LoadEmbedded()
    {
        using var stream = typeof(KnownEventTable).Assembly.GetManifestResourceStream("GpuPvmManager.Core.KnownEvents.json")
            ?? throw new InvalidOperationException("Embedded KnownEvents.json is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>Loads an override file if present (lets new entries ship without code changes), else the embedded table.</summary>
    public static KnownEventTable Load(string? overridePath)
    {
        if (overridePath is not null && File.Exists(overridePath))
            return Parse(File.ReadAllText(overridePath));
        return LoadEmbedded();
    }
}

/// <summary>Root cause shown first: InfoBar title = Cause, body = Fix, Details = raw events.</summary>
public sealed record Translation(
    string Cause,
    string Fix,
    string? FixAction,
    string? MatchedKey,
    HyperVEvent? MatchedEvent,
    string? SecondaryMessage,
    IReadOnlyList<HyperVEvent> RawEvents);

public static class EventTranslator
{
    public static Translation Translate(KnownEventTable table, IReadOnlyList<HyperVEvent> events, string? cmdletError)
    {
        var ordered = events.OrderBy(e => e.TimeCreated).ToList();

        // First pass: specific entries, in table order. Table order encodes priority (34508 before 12006).
        foreach (var entry in table.Entries.Where(e => !e.Paired))
        {
            if (TryMatch(entry, ordered, cmdletError, out var ev))
                return new Translation(entry.Cause, entry.Fix, entry.FixAction, entry.Key, ev,
                    ev is null ? null : cmdletError, ordered);
        }

        // Second pass: paired (generic) entries -> show the earliest other error event instead.
        foreach (var entry in table.Entries.Where(e => e.Paired))
        {
            if (!TryMatch(entry, ordered, cmdletError, out var pairedEvent)) continue;
            var other = ordered.FirstOrDefault(e => e.IsErrorOrWorse && !ReferenceEquals(e, pairedEvent));
            if (other is not null)
                return new Translation(FirstLine(other.Message), entry.Fix, null, entry.Key, other, cmdletError, ordered);
            return new Translation(entry.Cause, entry.Fix, entry.FixAction, entry.Key, pairedEvent, cmdletError, ordered);
        }

        // Nothing matched: earliest error event is the cause, cmdlet error secondary.
        var earliest = ordered.FirstOrDefault(e => e.IsErrorOrWorse);
        if (earliest is not null)
            return new Translation(FirstLine(earliest.Message), "", null, null, earliest, cmdletError, ordered);

        return new Translation(
            string.IsNullOrWhiteSpace(cmdletError) ? "The operation failed" : FirstLine(cmdletError),
            "", null, null, null, null, ordered);
    }

    private static bool TryMatch(KnownEvent entry, IReadOnlyList<HyperVEvent> events, string? cmdletError, out HyperVEvent? matched)
    {
        matched = null;
        if (string.Equals(entry.Log, "Cmdlet", StringComparison.OrdinalIgnoreCase))
            return cmdletError is not null && PatternsMatch(entry, cmdletError);

        foreach (var e in events)
        {
            if (!LogMatches(entry.Log, e.LogName)) continue;
            if (entry.Id is { } id && id != e.Id) continue;
            if (!PatternsMatch(entry, e.Message)) continue;
            matched = e;
            return true;
        }
        return false;
    }

    private static bool PatternsMatch(KnownEvent entry, string text)
    {
        if (entry.Patterns.Count == 0) return true;
        return entry.MatchAll
            ? entry.Patterns.All(p => text.Contains(p, StringComparison.OrdinalIgnoreCase))
            : entry.Patterns.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Maps the table's short log name to the full channel name.</summary>
    public static bool LogMatches(string shortName, string logName) => shortName.ToUpperInvariant() switch
    {
        "VMMS" => logName.Contains("Hyper-V-VMMS", StringComparison.OrdinalIgnoreCase),
        "WORKER" => logName.Contains("Hyper-V-Worker", StringComparison.OrdinalIgnoreCase),
        "COMPUTE" => logName.Contains("Hyper-V-Compute", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static string FirstLine(string s)
    {
        var i = s.IndexOfAny(['\r', '\n']);
        return (i < 0 ? s : s[..i]).Trim();
    }
}
