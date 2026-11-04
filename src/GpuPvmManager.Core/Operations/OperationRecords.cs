using System.Text.Json;
using System.Text.Json.Nodes;

namespace GpuPvmManager.Core.Operations;

public enum OperationState { Running, Succeeded, Failed, Cancelled, RolledBack, Abandoned, AwaitingRestart }

public enum StepState { Pending, Running, Done, Failed, Skipped }

public static class OperationKinds
{
    public const string CreateVm = "CreateVm";
    public const string ModifyVm = "ModifyVm";
    public const string DriverSync = "DriverSync";
    public const string ApplyPolicy = "ApplyPolicy";
    public const string RemoveGpu = "RemoveGpu";
    public const string PowerState = "PowerState";
    public const string Diagnostics = "Diagnostics";
    public const string HostDriverUpdate = "HostDriverUpdate";
    public const string DedicateGpu = "DedicateGpu";
    public const string ReturnGpu = "ReturnGpu";
    public const string GuestDriver = "GuestDriver";
}

/// <summary>
/// The host driver update (spec-changes: "Host GPU driver updates"). Steps marked Reboot end with a restart; the
/// app resumes at the next step when it starts again.
/// </summary>
public static class HostDriverSteps
{
    public const string Download = "download";
    public const string Extract = "extract";
    public const string Patch = "patch";
    public const string SecureBootOff = "secureBootOff";    // restart into firmware: the person turns Secure Boot off
    public const string TestSigningOn = "testSigningOn";    // bcdedit on, then a normal restart so it takes effect
    public const string Install = "install";
    public const string LeaveTestMode = "leaveTestMode";    // bcdedit off, restart (into firmware when Secure Boot was on)
    public const string Finish = "finish";
    public const string SyncVms = "syncVms";

    public static readonly (string Name, string Title)[] All =
    [
        (Download, "Download the driver"),
        (Extract, "Extract the package"),
        (Patch, "Allow the driver on Windows Server"),
        (SecureBootOff, "Turn off Secure Boot"),
        (TestSigningOn, "Turn on test signing"),
        (Install, "Install the driver"),
        (LeaveTestMode, "Turn off test signing and Secure Boot back on"),
        (Finish, "Finish and protect the driver"),
        (SyncVms, "Update the virtual machines"),
    ];

    /// <summary>Not needed when the package installs signed (client SKU, or no workstation-only restriction).</summary>
    public static readonly string[] OnlyWhenPatched = [Patch, SecureBootOff, TestSigningOn, LeaveTestMode];
}

public sealed class StepRecord
{
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public StepState State { get; set; } = StepState.Pending;
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
    public string? Detail { get; set; }
}

/// <summary>
/// One multi-step operation. The journal records each step before and after it runs, the resources the
/// run created (for Remove partially created virtual machine), and the images it may have mounted
/// (dismounted on the next launch if the app died).
/// </summary>
public sealed class OperationRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public Guid? VmId { get; set; }
    public string? VmName { get; set; }
    public OperationState State { get; set; } = OperationState.Running;
    public DateTimeOffset StartedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedUtc { get; set; }
    public List<StepRecord> Steps { get; set; } = [];

    /// <summary>The request that started the operation, without secrets, so Resume can re-run it.</summary>
    public JsonObject? Request { get; set; }

    /// <summary>Things this run created (only these are deleted on roll back).</summary>
    public CreatedResources Created { get; set; } = new();

    /// <summary>VHDX/ISO paths a step may have mounted. Cleared when the step's script returns.</summary>
    public List<string> PossiblyMounted { get; set; } = [];

    public string? Error { get; set; }

    public StepRecord? CurrentStep => Steps.FirstOrDefault(s => s.State == StepState.Running);
    public StepRecord? FirstUnfinished => Steps.FirstOrDefault(s => s.State is StepState.Pending or StepState.Running or StepState.Failed);
}

public sealed class CreatedResources
{
    public Guid? VmId { get; set; }
    public List<string> VhdxPaths { get; set; } = [];
    public List<string> Folders { get; set; } = [];
}

public sealed class JournalDocument
{
    public int Schema { get; set; } = 1;
    public List<OperationRecord> Operations { get; set; } = [];

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
}
