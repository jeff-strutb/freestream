using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace GpuPvmManager.Core.Deploy;

/// <summary>What the installer says it's doing: the step in its own words and how far through the install that is.</summary>
public sealed record InstallerStep(string Text, int Percent);

/// <summary>
/// Reads Ubuntu's installer events, such as
/// "start: subiquity/Install/install/postinstall/install_ubuntu-desktop-minimal/unpacking: unpacking ubuntu-desktop-minimal".
/// The order is from a real 26.04 install on Hyper-V. The percentages are rough shares of the time.
/// </summary>
public static partial class InstallerLog
{
    private static readonly (string Path, int Percent)[] Stages =
    [
        ("partitioning", 5),
        ("extract", 10),
        ("curthooks", 25),
        ("install-grub", 35),
        ("postinstall/get_target_packages", 40),
        ("/retrieving", 45),
        ("/unpacking", 60),
        ("install_openssh-server", 85),
        ("configure_cloud_init", 87),
        ("run_unattended_upgrades", 90),
        ("Late", 98),
    ];

    /// <summary>The step a line describes, or null for anything else. <paramref name="floor"/> keeps the percent from going back.</summary>
    public static InstallerStep? Parse(string line, int floor = 0)
    {
        var m = Event().Match(line);
        if (!m.Success) return null;
        var path = m.Groups["path"].Value;
        var text = m.Groups["text"].Value.Trim();
        if (text.Length == 0 || path.Contains("Meta/", StringComparison.Ordinal)) return null;
        var percent = floor;
        foreach (var (stage, share) in Stages)
            if (path.Contains(stage, StringComparison.Ordinal)) percent = Math.Max(percent, share);
        return new InstallerStep(char.ToUpperInvariant(text[0]) + text[1..], percent);
    }

    /// <summary>The address a guest reports over COM1, or null for any other line.</summary>
    public static string? ParseAddress(string line)
    {
        var m = Address().Match(line);
        return m.Success ? m.Groups["ip"].Value : null;
    }

    [GeneratedRegex(@"GPUPVM-IP (?<ip>\d{1,3}(\.\d{1,3}){3})")]
    private static partial Regex Address();

    [GeneratedRegex(@"(?<path>subiquity/[^\s:]+):\s*(?<text>.*)$")]
    private static partial Regex Event();
}

/// <summary>An install's progress, from what Hyper-V can see: how much the guest has written to its disk.</summary>
public static class InstallProgress
{
    /// <summary>Holds at 95 until the VM actually turns off: the estimate can run out before the installer does.</summary>
    public static int Percent(ulong written, ulong expected) =>
        expected == 0 ? 0 : (int)Math.Min(95, written * 100 / expected);

    public static string Describe(string vm, ulong written, ulong expected, int cpuPercent, int minutes)
    {
        const double gib = 1UL << 30;
        var amount = written < expected
            ? $"{written / gib:0.0} of about {expected / gib:0} GB written"
            : $"{written / gib:0.0} GB written, finishing up";
        return $"Installing {vm}: {amount}. CPU {cpuPercent}%, {minutes} min so far.";
    }
}

/// <summary>A fixed IPv4 configuration for a new VM, applied by its automatic install.</summary>
public sealed partial record StaticIp(string Address, int PrefixLength, string Gateway, string[] Dns)
{
    public string Cidr => $"{Address}/{PrefixLength}";

    public string Netmask
    {
        get
        {
            var mask = PrefixLength == 0 ? 0u : uint.MaxValue << (32 - PrefixLength);
            return string.Join('.', new[] { mask >> 24, (mask >> 16) & 255, (mask >> 8) & 255, mask & 255 });
        }
    }

    /// <summary>Reads what was typed. The subnet is a mask (255.255.255.0) or a prefix length (24 or /24).</summary>
    /// <returns>The configuration, or null with <paramref name="error"/> saying what to fix.</returns>
    public static StaticIp? Parse(string address, string subnet, string gateway, string dns, out string error)
    {
        address = address.Trim();
        gateway = gateway.Trim();
        error = "";
        if (ToUInt(address) is not { } ip) { error = "Enter the IP address, such as 192.168.1.50."; return null; }
        if (Prefix(subnet.Trim()) is not { } prefix) { error = "Enter the subnet as a mask, such as 255.255.255.0, or a prefix length, such as 24."; return null; }
        if (ToUInt(gateway) is not { } gw) { error = "Enter the gateway, such as 192.168.1.1."; return null; }

        var servers = dns.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (servers.Length == 0 || servers.Any(s => ToUInt(s) is null))
        {
            error = "Enter at least one DNS server, such as 1.1.1.1. Separate several with commas.";
            return null;
        }

        var mask = uint.MaxValue << (32 - prefix);
        if ((ip & mask) != (gw & mask)) { error = "The gateway must be in the same subnet as the IP address."; return null; }
        if (ip == gw) { error = "The IP address and the gateway must be different."; return null; }
        if (prefix < 31 && (ip & ~mask) is var host && (host == 0 || host == ~mask))
        {
            error = "That's the subnet's network or broadcast address. Choose another IP address.";
            return null;
        }
        return new StaticIp(address, prefix, gateway, servers);
    }

    private static int? Prefix(string subnet)
    {
        var s = subnet.TrimStart('/');
        if (int.TryParse(s, out var n)) return n is >= 1 and <= 31 ? n : null;
        if (ToUInt(s) is not { } mask || mask == 0) return null;
        var bits = System.Numerics.BitOperations.LeadingZeroCount(~mask);
        return bits <= 31 && mask == uint.MaxValue << (32 - bits) ? bits : null;
    }

    private static uint? ToUInt(string s)
    {
        if (!Dotted().IsMatch(s) || !IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return null;
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$")]
    private static partial Regex Dotted();
}
