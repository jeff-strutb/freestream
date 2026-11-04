using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.App.Services;
using Wpf.Ui.Controls;

namespace GpuPvmManager.App.ViewModels;

/// <summary>Text and glyphs shared by pages. Hyper-V Manager vocabulary; sentence case.</summary>
public static class Display
{
    public static string State(VmState s) => s switch
    {
        VmState.Off => "Off",
        VmState.Running => "Running",
        VmState.Saved => "Saved",
        VmState.Paused => "Paused",
        VmState.Starting => "Starting",
        VmState.Stopping => "Stopping",
        VmState.Saving => "Saving",
        VmState.Pausing => "Pausing",
        VmState.Resuming => "Resuming",
        VmState.Reset => "Resetting",
        _ => "Other",
    };

    /// <summary>Fluent symbol for a VM state.</summary>
    public static SymbolRegular StateSymbol(VmState s) => s switch
    {
        VmState.Running => SymbolRegular.Play24,
        VmState.Off => SymbolRegular.Power24,
        VmState.Saved => SymbolRegular.Save24,
        VmState.Paused => SymbolRegular.Pause24,
        _ => SymbolRegular.Timer24,
    };

    public static string Bytes(ulong b) => Format.Bytes(b);

    public static string Graphics(VmInfo vm, HostInfo host)
    {
        if (vm.Gpu is null) return "None";
        var gpu = host.FindGpu(vm.Gpu.InstancePath);
        var name = gpu?.FriendlyName ?? "GPU not on this host";
        return vm.Gpu.AllocationPercent > 0 ? $"{name} · {vm.Gpu.AllocationPercent}%" : $"{name} · not set";
    }

    public static string Driver(DriverSyncStatus s) => DriverSyncEvaluator.Describe(s);
}

public sealed record VmRow(VmInfo Vm, HostInfo Host, bool Installing = false)
{
    public Guid Id => Vm.Id;
    public string Name => Vm.Name;
    public string StateText => Installing ? "Installing" : Display.State(Vm.State);
    public SymbolRegular StateSymbol => Display.StateSymbol(Vm.State);
    public string Processors => $"{Vm.ProcessorCount} virtual processors";
    public string Memory => $"{Display.Bytes(Vm.StartupMemoryBytes)} startup memory";
    public string Graphics => Display.Graphics(Vm, Host);
    public string Driver => Vm.Gpu is null ? "" : $"Drivers: {Display.Driver(Vm.DriverStatus)}";
    public bool NeedsAttention => !Installing && Vm.Issues.Count > 0;
    public string AttentionText => Vm.Issues.Count switch
    {
        0 => "",
        1 => Vm.Issues[0].Title,
        _ => $"{Vm.Issues[0].Title} and {Vm.Issues.Count - 1} more",
    };
    public string AttentionDetail => string.Join("\n", Vm.Issues.Select(i => i.Title));
    public string AutomationName => $"{Name}, {StateText}, {Graphics}";
}

/// <summary>An entry in a GPU ComboBox. Instance path appears only in Details.</summary>
public sealed record GpuChoice(PartitionableGpu? Gpu)
{
    public string Name => Gpu?.FriendlyName ?? "None";
    public string? InstancePath => Gpu?.InstancePath;
    public override string ToString() => Name;
}

public sealed record SwitchChoice(string? Name)
{
    public string Display => Name ?? "Not connected";
    public override string ToString() => Display;
}

public sealed record IssueRow(ComplianceIssue Issue)
{
    public string Title => Issue.Title;
    public string Detail => Issue.Detail;
    public bool Fixable => Issue.Fixable;
}
