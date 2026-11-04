using System.Text.Json;
using System.Text.Json.Nodes;
using GpuPvmManager.Core.Operations;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>
/// Persists every multi-step operation to %ProgramData%\GpuPvmManager\journal.json. Each step is recorded
/// before and after it runs, so a crash leaves a resumable or reversible record. Operations still marked
/// Running when the app starts were interrupted.
/// </summary>
public sealed class OperationJournal
{
    private const int MaxHistory = 200;
    private readonly AppPaths _paths;
    private readonly ILogger<OperationJournal> _log;
    private readonly Lock _gate = new();
    private readonly JournalDocument _doc;
    private readonly HashSet<Guid> _interrupted;

    public event EventHandler? Changed;

    public OperationJournal(AppPaths paths, ILogger<OperationJournal> log)
    {
        _paths = paths;
        _log = log;
        _doc = Load();
        _interrupted = _doc.Operations.Where(o => o.State == OperationState.Running).Select(o => o.Id).ToHashSet();
    }

    public IReadOnlyList<OperationRecord> History
    {
        get { lock (_gate) return _doc.Operations.OrderByDescending(o => o.StartedUtc).ToList(); }
    }

    /// <summary>Operations paused for a restart (host driver update).</summary>
    public IReadOnlyList<OperationRecord> AwaitingRestart
    {
        get { lock (_gate) return _doc.Operations.Where(o => o.State == OperationState.AwaitingRestart).ToList(); }
    }

    /// <summary>Marks the operation as paused for a restart; the app resumes it when it starts again.</summary>
    public void AwaitRestart(OperationRecord op) => Mutate(() => op.State = OperationState.AwaitingRestart);

    public void Save(OperationRecord op, Action<OperationRecord> change) => Mutate(() => change(op));

    /// <summary>Operations the previous app process left Running.</summary>
    public IReadOnlyList<OperationRecord> Interrupted
    {
        get { lock (_gate) return _doc.Operations.Where(o => _interrupted.Contains(o.Id) && o.State == OperationState.Running).ToList(); }
    }

    public OperationRecord Begin(string kind, string title, Guid? vmId, string? vmName,
        IEnumerable<(string Name, string Title)> steps, JsonObject? request = null)
    {
        var op = new OperationRecord
        {
            Kind = kind,
            Title = title,
            VmId = vmId,
            VmName = vmName,
            Request = request,
            Steps = steps.Select(s => new StepRecord { Name = s.Name, Title = s.Title }).ToList(),
        };
        lock (_gate)
        {
            _doc.Operations.Add(op);
            Trim();
            SaveLocked();
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return op;
    }

    /// <summary>
    /// Runs one step with before/after records. <paramref name="possiblyMounted"/> lists images the step may
    /// mount; they stay in the record until the step returns, so a crash mid-step is cleaned up on next launch.
    /// </summary>
    public async Task<T> RunStepAsync<T>(OperationRecord op, string stepName, Func<Task<T>> body,
        IEnumerable<string>? possiblyMounted = null)
    {
        var step = op.Steps.FirstOrDefault(s => s.Name == stepName)
            ?? throw new InvalidOperationException($"Operation {op.Kind} has no step {stepName}.");
        Mutate(() =>
        {
            step.State = StepState.Running;
            step.StartedUtc = DateTimeOffset.UtcNow;
            step.EndedUtc = null;
            step.Detail = null;
            if (possiblyMounted is not null) op.PossiblyMounted.AddRange(possiblyMounted);
        });
        try
        {
            var result = await body().ConfigureAwait(false);
            Mutate(() =>
            {
                step.State = StepState.Done;
                step.EndedUtc = DateTimeOffset.UtcNow;
                op.PossiblyMounted.Clear();
            });
            return result;
        }
        catch (Exception ex)
        {
            // Mounted list is kept: the caller dismounts, then calls ClearMounted.
            Mutate(() =>
            {
                step.State = StepState.Failed;
                step.EndedUtc = DateTimeOffset.UtcNow;
                step.Detail = ex.Message;
            });
            throw;
        }
    }

    public Task RunStepAsync(OperationRecord op, string stepName, Func<Task> body, IEnumerable<string>? possiblyMounted = null) =>
        RunStepAsync(op, stepName, async () => { await body().ConfigureAwait(false); return true; }, possiblyMounted);

    public void SkipStep(OperationRecord op, string stepName, string? detail = null) => Mutate(() =>
    {
        var s = op.Steps.First(x => x.Name == stepName);
        s.State = StepState.Skipped;
        s.Detail = detail;
    });

    public void RecordCreated(OperationRecord op, Action<CreatedResources> change) => Mutate(() => change(op.Created));

    public void SetVm(OperationRecord op, Guid vmId) => Mutate(() => op.VmId = vmId);

    public void ClearMounted(OperationRecord op) => Mutate(() => op.PossiblyMounted.Clear());

    public void Complete(OperationRecord op, OperationState state, string? error = null) => Mutate(() =>
    {
        op.State = state;
        op.EndedUtc = DateTimeOffset.UtcNow;
        op.Error = error;
        _interrupted.Remove(op.Id);
    });

    /// <summary>Resets failed/running steps to Pending so Resume continues from the first unfinished step.</summary>
    public void ResumeAfterRestart(OperationRecord op) => Mutate(() => op.State = OperationState.Running);

    public void PrepareResume(OperationRecord op) => Mutate(() =>
    {
        foreach (var s in op.Steps.Where(s => s.State is StepState.Failed or StepState.Running))
        {
            s.State = StepState.Pending;
            s.Detail = null;
        }
        op.State = OperationState.Running;
        op.EndedUtc = null;
        op.Error = null;
        _interrupted.Remove(op.Id);
    });

    private void Mutate(Action change)
    {
        lock (_gate)
        {
            change();
            SaveLocked();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Trim()
    {
        var finished = _doc.Operations.Where(o => o.State != OperationState.Running).OrderBy(o => o.StartedUtc).ToList();
        var excess = _doc.Operations.Count - MaxHistory;
        foreach (var o in finished.Take(Math.Max(0, excess)))
            _doc.Operations.Remove(o);
    }

    private void SaveLocked()
    {
        try
        {
            AtomicFile.WriteAllText(_paths.JournalFile, JsonSerializer.Serialize(_doc, JournalDocument.JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogError(ex, "Couldn't write the operation journal");
        }
    }

    private JournalDocument Load()
    {
        try
        {
            if (File.Exists(_paths.JournalFile))
                return JsonSerializer.Deserialize<JournalDocument>(File.ReadAllText(_paths.JournalFile), JournalDocument.JsonOptions)
                       ?? new JournalDocument();
        }
        catch (JsonException ex)
        {
            var bad = _paths.JournalFile + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
            _log.LogError(ex, "journal.json is invalid; moved to {Path}", bad);
            File.Move(_paths.JournalFile, bad);
        }
        return new JournalDocument();
    }
}
