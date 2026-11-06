using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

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
    private const int MinWindowsMajor = 10;

    public static OsCheck Check(IsoImage iso)
    {
        var bootable = iso.EfiBootImage() is not null || iso.Exists(UefiLoader);
        var windows = iso.Exists("sources/boot.wim") || iso.Exists("sources/install.wim") || iso.Exists("sources/install.esd");
        var kind = windows ? OsKind.Windows : OsKind.Linux;
        var linux = windows ? null : LinuxIsoDetector.Detect(iso);
        var name = linux?.Name ?? (string.IsNullOrEmpty(iso.VolumeId) ? "Windows" : iso.VolumeId);
        var unsigned = iso.ReadAllBytes(UefiLoader) is { } loader && !IsSigned(loader);

        if (windows && WindowsMajorVersion(iso) is < MinWindowsMajor)
            return new OsCheck(kind, name, OsInstall.Unusable, "This is older than Windows 10, which can't use a partitioned GPU, so the app can't install it.");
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

    /// <summary>
    /// The Windows major version in the ISO's image file, from the XML every WIM and ESD keeps uncompressed: 6 for Windows 7, 8
    /// and 8.1, 10 for Windows 10 and 11. Null when it can't be read, which isn't evidence that the ISO is too old.
    /// </summary>
    private static int? WindowsMajorVersion(IsoImage iso)
    {
        const int headerSize = 208, xmlSizeAt = 72, xmlOffsetAt = 80, largestXml = 16 * 1024 * 1024;
        if ((iso.Find("sources/install.wim") ?? iso.Find("sources/install.esd")) is not { Size: >= headerSize } image) return null;
        try
        {
            var header = iso.ReadRange(image, 0, headerSize);
            if (Encoding.ASCII.GetString(header, 0, 5) != "MSWIM") return null;
            // The top byte of the size field holds flags.
            var size = BitConverter.ToInt64(header, xmlSizeAt) & 0x00FF_FFFF_FFFF_FFFF;
            var offset = BitConverter.ToInt64(header, xmlOffsetAt);
            if (size is <= 0 or > largestXml || offset < headerSize || offset + size > image.Size) return null;
            var xml = Encoding.Unicode.GetString(iso.ReadRange(image, offset, (int)size));
            var major = Regex.Match(xml, "<MAJOR>([0-9]{1,5})</MAJOR>");
            return major.Success ? int.Parse(major.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException)
        {
            return null;
        }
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
