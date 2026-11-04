using GpuPvmManager.Core.Events;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>
/// After any failure, reads the Hyper-V event logs for that VM from 2 minutes before the operation and
/// translates what it finds. The message Hyper-V shows is rarely the cause.
/// </summary>
public sealed class DiagnosticsService(PowerShellRunner runner, AppPaths paths, ILogger<DiagnosticsService> log)
{
    public static readonly TimeSpan Lookback = TimeSpan.FromMinutes(2);
    private KnownEventTable? _table;

    public KnownEventTable Table => _table ??= KnownEventTable.Load(paths.KnownEventsOverride);

    public async Task<IReadOnlyList<HyperVEvent>> GetEventsAsync(DateTimeOffset operationStartUtc, Guid? vmId, string? vmName, CancellationToken ct = default)
    {
        var r = await runner.RunAsync<EventsDto>(ScriptNames.GetHyperVEvents, new
        {
            sinceUtc = (operationStartUtc - Lookback).UtcDateTime.ToString("o"),
            vmId = vmId?.ToString(),
            vmName,
        }, ScriptAccess.Read, ct: ct).ConfigureAwait(false);
        return r.Events.Select(e => new HyperVEvent(e.LogName, e.Id, e.Level, e.TimeCreated, e.Message)).ToList();
    }

    /// <summary>Root cause first. Never throws: a failure to read the logs falls back to the original error.</summary>
    public async Task<Translation> ExplainAsync(Exception failure, DateTimeOffset operationStartUtc, Guid? vmId, string? vmName,
        CancellationToken ct = default)
    {
        var cmdletError = failure is ScriptFailedException sf ? sf.Error.Message : failure.Message;
        IReadOnlyList<HyperVEvent> events = [];
        try
        {
            events = await GetEventsAsync(operationStartUtc, vmId, vmName, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Couldn't read Hyper-V event logs");
        }
        return EventTranslator.Translate(Table, events, cmdletError);
    }

    public Task<DiagnosticsDto> ExportAsync(string zipPath, IProgress<ScriptProgress>? progress = null, CancellationToken ct = default) =>
        runner.RunAsync<DiagnosticsDto>(ScriptNames.ExportDiagnostics, new
        {
            zipPath,
            appLogDir = paths.Logs,
            journalPath = paths.JournalFile,
            settingsPath = paths.SettingsFile,
        }, ScriptAccess.Read, progress, ct);

    public Task<DismountDto> DismountAsync(IEnumerable<string> imagePaths, CancellationToken ct = default) =>
        runner.RunAsync<DismountDto>(ScriptNames.DismountImage, new { paths = imagePaths.ToArray() }, ScriptAccess.Write, ct: ct);
}
