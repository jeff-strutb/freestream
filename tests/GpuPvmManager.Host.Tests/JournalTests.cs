using GpuPvmManager.Core.Operations;
using GpuPvmManager.Host.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GpuPvmManager.Host.Tests;

public class JournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gpvm-journal-" + Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;

    public JournalTests()
    {
        _paths = new AppPaths(_root);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private OperationJournal NewJournal() => new(_paths, NullLogger<OperationJournal>.Instance);

    [Fact]
    public async Task Steps_are_recorded_before_and_after()
    {
        var j = NewJournal();
        var op = j.Begin(OperationKinds.CreateVm, "Create X", null, "X", [("a", "A"), ("b", "B")]);

        StepState? during = null;
        await j.RunStepAsync(op, "a", () =>
        {
            during = NewJournal().History.Single().Steps[0].State;   // read back from disk mid-step
            return Task.CompletedTask;
        });

        Assert.Equal(StepState.Running, during);
        Assert.Equal(StepState.Done, op.Steps[0].State);
        Assert.Equal(StepState.Pending, op.Steps[1].State);
    }

    [Fact]
    public async Task Interrupted_operation_with_mounts_survives_restart()
    {
        var j = NewJournal();
        var op = j.Begin(OperationKinds.DriverSync, "Sync", Guid.NewGuid(), "X", [("copy", "Copy")]);
        var tcs = new TaskCompletionSource();
        var running = j.RunStepAsync(op, "copy", () => tcs.Task, [@"D:\VMs\x.vhdx"]);

        // Simulated crash: a new process loads the journal while the step is still running.
        var after = NewJournal();
        var interrupted = Assert.Single(after.Interrupted);
        Assert.Equal(op.Id, interrupted.Id);
        Assert.Equal(new[] { @"D:\VMs\x.vhdx" }, interrupted.PossiblyMounted);
        Assert.Equal(StepState.Running, interrupted.Steps[0].State);

        tcs.SetResult();
        await running;
        Assert.Empty(op.PossiblyMounted);
    }

    [Fact]
    public async Task Failed_step_is_recorded_and_resume_resets_it()
    {
        var j = NewJournal();
        var op = j.Begin(OperationKinds.CreateVm, "Create X", null, "X", [("a", "A"), ("b", "B")]);
        await j.RunStepAsync(op, "a", () => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => j.RunStepAsync(op, "b", () => throw new InvalidOperationException("boom")));
        j.Complete(op, OperationState.Failed, "boom");

        Assert.Equal(StepState.Failed, op.Steps[1].State);
        Assert.Equal("boom", op.Steps[1].Detail);

        j.PrepareResume(op);
        Assert.Equal(StepState.Done, op.Steps[0].State);
        Assert.Equal(StepState.Pending, op.Steps[1].State);
        Assert.Equal("b", op.FirstUnfinished!.Name);
    }

    [Fact]
    public void Created_resources_persist()
    {
        var j = NewJournal();
        var op = j.Begin(OperationKinds.CreateVm, "Create X", null, "X", [("a", "A")]);
        var id = Guid.NewGuid();
        j.RecordCreated(op, c => { c.VmId = id; c.VhdxPaths.Add(@"D:\x.vhdx"); });

        var reloaded = NewJournal().History.Single();
        Assert.Equal(id, reloaded.Created.VmId);
        Assert.Equal(new[] { @"D:\x.vhdx" }, reloaded.Created.VhdxPaths);
    }

    [Fact]
    public void Resume_rules()
    {
        var op = new OperationRecord
        {
            Kind = OperationKinds.CreateVm,
            Request = new System.Text.Json.Nodes.JsonObject { ["autoDeploy"] = true },
            Steps = [new StepRecord { Name = VmOperations.CreateSteps.Disk, State = StepState.Failed }],
        };
        Assert.False(VmOperations.CanResume(op));   // would need the password again
        op.Steps[0].State = StepState.Done;
        Assert.True(VmOperations.CanResume(op));
        op.Request["autoDeploy"] = false;
        op.Steps[0].State = StepState.Failed;
        Assert.True(VmOperations.CanResume(op));
    }

    [Theory]
    [InlineData(@"\\?\PCI#VEN_1002&DEV_744C#x", @"\\?\PCI#VEN_1002&DEV_73BF#y", true)]
    [InlineData(@"\\?\PCI#VEN_1002&DEV_744C#x", @"\\?\PCI#VEN_8086&DEV_A780#y", false)]
    public void Vendor_comparison(string a, string b, bool same) => Assert.Equal(same, VmOperations.SameVendor(a, b));
}
