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
    private const string Supported = "The app only supports Windows 11, stock Ubuntu Desktop and stock Debian.";
    /// <summary>Windows 11 is still major version 10; its first build was 22000.</summary>
    private const int Windows11Major = 10, Windows11FirstBuild = 22000;

    public static OsCheck Check(IsoImage iso)
    {
        var bootable = iso.EfiBootImage() is not null || iso.Exists(UefiLoader);
        var windows = iso.Exists("sources/boot.wim") || iso.Exists("sources/install.wim") || iso.Exists("sources/install.esd");
        var kind = windows ? OsKind.Windows : OsKind.Linux;
        var linux = windows ? null : LinuxIsoDetector.Detect(iso);
        var name = linux?.Name ?? (string.IsNullOrEmpty(iso.VolumeId) ? "Windows" : iso.VolumeId);
        var unsigned = iso.ReadAllBytes(UefiLoader) is { } loader && !IsSigned(loader);

        if (windows && WindowsProblem(iso) is { } problem)
            return new OsCheck(kind, name, OsInstall.Unusable, problem);
        if (!bootable)
            return new OsCheck(kind, name, OsInstall.Unusable, "This ISO has no UEFI boot files, so a Generation 2 virtual machine can't start it.");
        return linux is { Installer: LinuxInstaller.Refused }
            ? new OsCheck(kind, name, OsInstall.Unusable, linux.Reason, unsigned)
            : new OsCheck(kind, name, OsInstall.Silent, "", unsigned);
    }

    /// <summary>Why a Windows ISO can't be used, or null when it's Windows 11. Anything that can't be confirmed is refused.</summary>
    private static string? WindowsProblem(IsoImage iso)
    {
        if (ReadImageXml(iso) is not { } xml) return $"The app couldn't confirm this is Windows 11. {Supported}";
        var major = Regex.Match(xml, "<MAJOR>([0-9]{1,5})</MAJOR>");
        var build = Regex.Match(xml, "<BUILD>([0-9]{1,7})</BUILD>");
        var type = Regex.Match(xml, "<INSTALLATIONTYPE>([^<]+)</INSTALLATIONTYPE>");
        if (!major.Success || !build.Success || !type.Success) return $"The app couldn't confirm this is Windows 11. {Supported}";
        if (type.Groups[1].Value != "Client") return $"This is Windows Server. {Supported}";
        return int.Parse(major.Groups[1].Value, CultureInfo.InvariantCulture) == Windows11Major
               && int.Parse(build.Groups[1].Value, CultureInfo.InvariantCulture) >= Windows11FirstBuild
            ? null
            : $"This isn't Windows 11. {Supported}";
    }

    /// <summary>The XML that every WIM and ESD keeps uncompressed, describing its images. Null when it can't be read.</summary>
    private static string? ReadImageXml(IsoImage iso)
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
            return Encoding.Unicode.GetString(iso.ReadRange(image, offset, (int)size));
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
