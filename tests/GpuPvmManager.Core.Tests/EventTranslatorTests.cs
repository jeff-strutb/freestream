using GpuPvmManager.Core.Events;

namespace GpuPvmManager.Core.Tests;

public class EventTranslatorTests
{
    private static readonly KnownEventTable Table = KnownEventTable.LoadEmbedded();

    private static HyperVEvent Ev(string log, int id, string msg, int level = 2, int second = 0) =>
        new($"Microsoft-Windows-Hyper-V-{log}-Admin", id, level,
            new DateTimeOffset(2026, 10, 28, 21, 14, second, TimeSpan.Zero), msg);

    [Fact]
    public void JulianPC_sequence_yields_R1_cause_and_fix()
    {
        var t = EventTranslator.Translate(Table, TestData.JulianPcEvents(), "Insufficient system resources exist to complete the requested service.");

        Assert.Equal("vmms-34508-policy", t.MatchedKey);
        Assert.Equal("Windows Server blocks this GPU for partitioning", t.Cause);
        Assert.Equal("ApplyDevicePolicy", t.FixAction);
        Assert.Equal(34508, t.MatchedEvent!.Id);
        Assert.Equal(3, t.RawEvents.Count);
        // Raw events are in time order.
        Assert.Equal(34508, t.RawEvents[0].Id);
    }

    [Fact]
    public void Reserve_failure_without_34508_points_at_mmio_and_allocation()
    {
        var t = EventTranslator.Translate(Table,
        [
            Ev("Worker", 12006, "'Vm' GPU Partition (Instance ID x): Failed to finish reserving resources: ...", second: 1),
            Ev("Worker", 12030, "'Vm' failed to start.", second: 2),
        ], null);

        Assert.Equal("worker-12006-reserve", t.MatchedKey);
        Assert.Equal("CheckMmioAndAllocation", t.FixAction);
    }

    [Fact]
    public void Start_failure_shows_the_paired_event()
    {
        var t = EventTranslator.Translate(Table,
        [
            Ev("Worker", 12030, "'Vm' failed to start.", second: 2),
            Ev("Worker", 3040, "'Vm' could not initialize memory: Ran out of memory.\r\nmore", second: 1),
        ], null);

        Assert.Equal("worker-12030-start", t.MatchedKey);
        Assert.Equal(3040, t.MatchedEvent!.Id);
        Assert.Equal("'Vm' could not initialize memory: Ran out of memory.", t.Cause);
    }

    [Fact]
    public void Lone_start_failure_shows_generic_cause()
    {
        var t = EventTranslator.Translate(Table, [Ev("Worker", 12030, "'Vm' failed to start.")], null);
        Assert.Equal("The virtual machine failed to start", t.Cause);
    }

    [Fact]
    public void Execution_policy_error_is_internal()
    {
        var t = EventTranslator.Translate(Table, [], "File x.ps1 cannot be loaded because running scripts is disabled on this system.");
        Assert.Equal("cmdlet-execution-policy", t.MatchedKey);
        Assert.StartsWith("Internal error", t.Cause);
    }

    [Fact]
    public void Mount_in_use_is_translated()
    {
        var t = EventTranslator.Translate(Table, [],
            "The process cannot access the file because it is being used by another process. (0x80070020)");
        Assert.Equal("cmdlet-mount-in-use", t.MatchedKey);
        Assert.Equal("TurnOffOrDismount", t.FixAction);
    }

    [Fact]
    public void Unknown_events_show_earliest_error_with_cmdlet_error_secondary()
    {
        var t = EventTranslator.Translate(Table,
        [
            Ev("Worker", 18560, "later error", second: 5),
            Ev("Worker", 18500, "informational", level: 4, second: 0),
            Ev("VMMS", 15000, "earliest error", second: 1),
        ], "cmdlet failed");

        Assert.Null(t.MatchedKey);
        Assert.Equal("earliest error", t.Cause);
        Assert.Equal("cmdlet failed", t.SecondaryMessage);
    }

    [Fact]
    public void No_events_uses_cmdlet_error()
    {
        var t = EventTranslator.Translate(Table, [], "Something broke.\nStack");
        Assert.Equal("Something broke.", t.Cause);
    }

    [Fact]
    public void Override_table_is_used_when_present()
    {
        var path = Path.Combine(Path.GetTempPath(), $"known-events-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            { "schema": 1, "entries": [ { "key": "custom", "log": "Compute", "id": 1, "patterns": ["boom"], "cause": "Custom cause", "fix": "Custom fix" } ] }
            """);
        try
        {
            var table = KnownEventTable.Load(path);
            var t = EventTranslator.Translate(table, [Ev("Compute", 1, "it went boom")], null);
            Assert.Equal("custom", t.MatchedKey);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
