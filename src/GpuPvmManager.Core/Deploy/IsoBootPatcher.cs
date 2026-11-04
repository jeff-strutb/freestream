using System.Security.Cryptography;
using System.Text;

namespace GpuPvmManager.Core.Deploy;

/// <summary>
/// Changes the boot menu inside a copy of an installer ISO, in place, because Hyper-V has no way to pass kernel
/// options. The new menu is padded to the old file's exact length, so no directory record, Rock Ridge, Joliet or
/// FAT structure changes: only the menu's own bytes do. openSUSE keeps a second copy of the menu in its EFI boot
/// image, and Debian and Ubuntu list its MD5 in md5sum.txt; both are kept in step.
/// </summary>
public static class IsoBootPatcher
{
    /// <exception cref="InvalidOperationException">The new menu doesn't fit, or the file isn't there.</exception>
    public static void Patch(Stream iso, string menuPath, string newMenu)
    {
        var image = IsoImage.Open(iso);
        var file = image.Find(menuPath) ?? throw new InvalidOperationException($"This ISO has no {menuPath}.");
        var original = image.ReadAllBytes(menuPath)!;
        var replacement = Pad(newMenu, original.Length);

        Write(iso, file.Offset, replacement);

        if (image.EfiBootImage() is { Size: > 0 and < 256 * 1024 * 1024 } efi)
        {
            var region = new byte[efi.Size];
            iso.Seek(efi.Offset, SeekOrigin.Begin);
            iso.ReadExactly(region);
            for (int at = 0, i; (i = region.AsSpan(at).IndexOf(original)) >= 0; at += i + original.Length)
                Write(iso, efi.Offset + at + i, replacement);
        }

        PatchChecksums(iso, image, menuPath, original, replacement);
    }

    private static byte[] Pad(string menu, int length)
    {
        var bytes = Encoding.UTF8.GetBytes(menu);
        if (bytes.Length > length)
            throw new InvalidOperationException($"The boot menu is {bytes.Length} bytes; this ISO's menu has room for {length}.");
        var padded = new byte[length];
        Array.Fill(padded, (byte)'\n');
        bytes.CopyTo(padded, 0);
        return padded;
    }

    private static void PatchChecksums(Stream iso, IsoImage image, string menuPath, byte[] before, byte[] after)
    {
        if (image.Find("md5sum.txt") is not { } sums) return;
        var text = image.ReadAllBytes("md5sum.txt")!;
        var oldHex = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(MD5.HashData(before)));
        var newHex = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(MD5.HashData(after)));
        var line = Encoding.ASCII.GetBytes("  ./" + menuPath);
        for (int at = 0, i; (i = text.AsSpan(at).IndexOf(oldHex)) >= 0; at += i + oldHex.Length)
        {
            var start = at + i;
            if (text.AsSpan(start + oldHex.Length).StartsWith(line))
                Write(iso, sums.Offset + start, newHex);
        }
    }

    private static void Write(Stream iso, long offset, byte[] bytes)
    {
        iso.Seek(offset, SeekOrigin.Begin);
        iso.Write(bytes);
    }
}
