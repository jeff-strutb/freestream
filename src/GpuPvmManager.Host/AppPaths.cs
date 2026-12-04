using System.Security.AccessControl;
using System.Security.Principal;

namespace GpuPvmManager.Host;

/// <summary>Machine-wide locations under %ProgramData%\GpuPvmManager (the app is an admin tool).</summary>
public sealed class AppPaths
{
    public AppPaths() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GpuPvmManager")) { }

    public AppPaths(string root)
    {
        Root = root;
    }

    public string Root { get; }

    /// <summary>Demo mode (screenshots): the script runner refuses every script, so nothing runs on the host.</summary>
    public bool Demo { get; init; }
    public string Scripts => Path.Combine(Root, "scripts");
    public string Runs => Path.Combine(Root, "runs");
    public string Logs => Path.Combine(Root, "logs");
    public string Vms => Path.Combine(Root, "vms");
    public string JournalFile => Path.Combine(Root, "journal.json");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string KnownEventsOverride => Path.Combine(Root, "known-events.json");
    public string Downloads => Path.Combine(Root, "downloads");
    public string Isos => Path.Combine(Root, "isos");

    public static string PowerShellExe =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>
    /// Creates the root restricted to Administrators and SYSTEM (it holds run arguments, journal and logs),
    /// plus the subfolders, which inherit that ACL.
    /// </summary>
    public void EnsureCreated()
    {
        if (!Directory.Exists(Root))
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(Root).Create(sec);
        }
        foreach (var d in new[] { Scripts, Runs, Logs, Vms, Downloads, Isos })
            Directory.CreateDirectory(d);
    }
}
