namespace GpuPvmManager.Core.Deploy;

public enum OsKind { Windows, Linux }

/// <summary>How an ISO can be installed.</summary>
public enum OsInstall { Silent, Manual, Unusable }

/// <summary>What an ISO is and how it can be installed, read from its contents.</summary>
/// <param name="Reason">Why it can't install silently; empty when it can.</param>
/// <param name="UnsignedBoot">Its UEFI loader isn't signed, so the VM needs Secure Boot off to start it.</param>
public sealed record OsCheck(OsKind Kind, string Name, OsInstall Install, string Reason = "", bool UnsignedBoot = false);

/// <summary>An ISO saved on this machine. Added means the user's own file, which stays where it is.</summary>
public sealed record SavedOs(string Id, string Name, OsKind Kind, string Path, bool Added,
    OsInstall Install = OsInstall.Silent, string Reason = "", bool UnsignedBoot = false);

/// <summary>Checks an ISO from what's on it, without booting anything.</summary>
public static class OsIdentifier
{
    private const string UefiLoader = "EFI/BOOT/BOOTX64.EFI";

    public static OsCheck Check(IsoImage iso)
    {
        var bootable = iso.EfiBootImage() is not null || iso.Exists(UefiLoader);
        var windows = iso.Exists("sources/boot.wim") || iso.Exists("sources/install.wim") || iso.Exists("sources/install.esd");
        var kind = windows ? OsKind.Windows : OsKind.Linux;
        var linux = windows ? null : LinuxIsoDetector.Detect(iso);
        var name = linux?.Name ?? (string.IsNullOrEmpty(iso.VolumeId) ? "Windows" : iso.VolumeId);
        var unsigned = iso.ReadAllBytes(UefiLoader) is { } loader && !IsSigned(loader);

        if (!bootable)
            return new OsCheck(kind, name, OsInstall.Unusable, "This ISO has no UEFI boot files, so a Generation 2 virtual machine can't start it.");
        if (windows)
            return iso.Exists("sources/install.wim") || iso.Exists("sources/install.esd")
                ? new OsCheck(kind, name, OsInstall.Silent, "", unsigned)
                : new OsCheck(kind, name, OsInstall.Manual, "It has no Windows image for the app to apply, so it will be attached for you to install by hand.", unsigned);
        if (linux!.Installer == LinuxInstaller.Refused)
            return new OsCheck(kind, name, OsInstall.Unusable, linux.Reason, unsigned);
        return linux.CanInstallSilently
            ? new OsCheck(kind, name, OsInstall.Silent, "", unsigned)
            : new OsCheck(kind, name, OsInstall.Manual, linux.Reason, unsigned);
    }

    /// <summary>Whether a PE file carries an Authenticode signature: its security directory has a size.</summary>
    public static bool IsSigned(byte[] pe)
    {
        if (pe.Length < 0x40 || pe[0] != 'M' || pe[1] != 'Z') return false;
        var optional = BitConverter.ToInt32(pe, 0x3C) + 24;
        if (optional < 0 || optional + 2 > pe.Length) return false;
        var directories = BitConverter.ToUInt16(pe, optional) == 0x20B ? 112 : 96;
        var size = optional + directories + 4 * 8 + 4;
        return size + 4 <= pe.Length && BitConverter.ToUInt32(pe, size) != 0;
    }
}
