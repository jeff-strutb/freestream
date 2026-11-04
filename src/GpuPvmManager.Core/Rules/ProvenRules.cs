namespace GpuPvmManager.Core.Rules;

/// <summary>Constants for the proven GPU-P requirements R1-R12. The app never lets the user skip these.</summary>
public static class ProvenRules
{
    public const ulong GiB = 1UL << 30;

    // R1: Server device-assignment policy.
    public const string DevicePolicyKey = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\HyperV";
    public const string RequireSecureDeviceAssignment = "RequireSecureDeviceAssignment";
    public const string RequireSupportedDeviceAssignment = "RequireSupportedDeviceAssignment";

    // R4
    public const int RequiredGeneration = 2;

    // R5
    public const bool GuestControlledCacheTypes = true;
    public const ulong LowMmioBytes = 1 * GiB;
    public const string AutomaticStopAction = "TurnOff";
    public const string CheckpointType = "Disabled";
    public const bool DynamicMemory = false;

    // R13: integration services. Off: Time Synchronization, Data Exchange (KVP), Backup (VSS), Guest Service Interface.
    // Kept (may stay on): Shutdown (graceful Shut down before changes) and Heartbeat (wait for the guest to boot).
    // Matched by service GUID, which is stable across host languages.
    public static IReadOnlyList<(string Key, string Name)> DisabledIntegrationServices { get; } =
    [
        ("2497F4DE-E9FA-4204-80E4-4B75C46419C0", "Time Synchronization"),
        ("2A34B1C2-FD73-4043-8A5B-DD2159BC743F", "Key-Value Pair Exchange"),
        ("5CED1297-4598-4915-A5FC-AD21BB4D02A4", "VSS"),
        ("6C09BB55-D683-4DA0-8931-C9BF705F6480", "Guest Service Interface"),
    ];

    public static IReadOnlyList<(string Key, string Name)> KeptIntegrationServices { get; } =
    [
        ("9F8233AC-BE49-4C79-8EE3-E7E1985B2077", "Shutdown"),
        ("84EAAE65-2F2E-45F5-9BB5-0E857DC8EB47", "Heartbeat"),
    ];

    public static bool IsDisabledIntegrationService(string key) =>
        DisabledIntegrationServices.Any(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

    // R6 floor
    public const ulong MinHighMmioBytes = 32 * GiB;

    // R9 normalized 100% values
    public const ulong NormalizedFull = 1_000_000_000UL;
    public const ulong NormalizedFullEncode = ulong.MaxValue;

    // R11 guest paths
    public const string GuestHostDriverStore = @"C:\Windows\System32\HostDriverStore";
    public const string GuestFileRepository = @"C:\Windows\System32\HostDriverStore\FileRepository";
    public const string GuestManifestPath = @"C:\Windows\System32\HostDriverStore\GpuPvmManager.json";

    // Windows 11 minimums used by validation.
    public const int MinProcessors = 2;
    public const ulong MinStartupMemoryBytes = 4 * GiB;
    public const ulong MinVhdxBytes = 64 * GiB;
}
