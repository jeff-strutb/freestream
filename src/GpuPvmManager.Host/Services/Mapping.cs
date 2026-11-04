using System.Globalization;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Host.Dto;

namespace GpuPvmManager.Host.Services;

internal static class Mapping
{
    public static GpuResourceLimits ToLimits(LimitsDto d) => new(
        d.MinVram, d.MaxVram, d.OptimalVram,
        d.MinEncode, d.MaxEncode, d.OptimalEncode,
        d.MinDecode, d.MaxDecode, d.OptimalDecode,
        d.MinCompute, d.MaxCompute, d.OptimalCompute);

    public static LimitsArgs ToArgs(GpuResourceLimits l) => new(
        S(l.MinVram), S(l.MaxVram), S(l.OptimalVram),
        S(l.MinEncode), S(l.MaxEncode), S(l.OptimalEncode),
        S(l.MinDecode), S(l.MaxDecode), S(l.OptimalDecode),
        S(l.MinCompute), S(l.MaxCompute), S(l.OptimalCompute));

    public static string S(ulong v) => v.ToString(CultureInfo.InvariantCulture);

    public static DateOnly ParseDate(string? s) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : default;

    public static PartitionableGpu ToGpu(GpuDto g) => new(
        g.InstancePath,
        PnpIdConverter.FromInstancePath(g.InstancePath),
        string.IsNullOrWhiteSpace(g.FriendlyName) ? g.PnpId : g.FriendlyName,
        g.VramBytes,
        g.DriverVersion ?? "",
        ParseDate(g.DriverDate),
        g.InfName ?? "",
        g.ValidPartitionCounts ?? [],
        g.PartitionCount,
        ToLimits(g.Limits),
        CommittedPercent: 0)
    {
        DriverPackageFolder = g.DriverPackageFolder ?? "",
    };
}

/// <summary>Limits sent to Set-GpuPartition.ps1: decimal strings so UInt64.MaxValue survives 5.1's JSON parser.</summary>
public sealed record LimitsArgs(
    string MinVram, string MaxVram, string OptimalVram,
    string MinEncode, string MaxEncode, string OptimalEncode,
    string MinDecode, string MaxDecode, string OptimalDecode,
    string MinCompute, string MaxCompute, string OptimalCompute);
