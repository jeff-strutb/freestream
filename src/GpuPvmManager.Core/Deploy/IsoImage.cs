using System.Text;

namespace GpuPvmManager.Core.Deploy;

/// <summary>Where a file's bytes are in the image.</summary>
public sealed record IsoFile(string Path, long Offset, long Size);

/// <summary>The EFI boot image from the El Torito catalog.</summary>
public sealed record IsoBootImage(long Offset, long Size);

/// <summary>
/// Reads an ISO 9660 image: Rock Ridge names, then plain names, then the Joliet tree. Installer ISOs are read from
/// a file, so this never loads the image into memory.
/// </summary>
public sealed class IsoImage(Stream stream)
{
    public const int SectorSize = 2048;
    private readonly List<(long Lba, long Size, bool Joliet)> _roots = [];
    private long _catalogLba = -1;

    public string VolumeId { get; private set; } = "";

    public static IsoImage Open(Stream stream)
    {
        var iso = new IsoImage(stream);
        iso.ReadDescriptors();
        return iso;
    }

    private byte[] Read(long offset, int count)
    {
        var buffer = new byte[count];
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(buffer);
        return buffer;
    }

    private void ReadDescriptors()
    {
        if (stream.Length < 17 * SectorSize) throw new InvalidDataException("This file is too small to be an ISO image.");
        for (long lba = 16; ; lba++)
        {
            var d = Read(lba * SectorSize, SectorSize);
            if (Encoding.ASCII.GetString(d, 1, 5) != "CD001") throw new InvalidDataException("This file isn't an ISO image.");
            switch (d[0])
            {
                case 255:
                    if (_roots.Count == 0) throw new InvalidDataException("This ISO image has no primary volume descriptor.");
                    return;
                case 0 when Encoding.ASCII.GetString(d, 7, 23).TrimEnd('\0').StartsWith("EL TORITO", StringComparison.Ordinal):
                    _catalogLba = BitConverter.ToUInt32(d, 0x47);
                    break;
                case 1:
                    VolumeId = Encoding.ASCII.GetString(d, 40, 32).TrimEnd(' ', '\0');
                    _roots.Insert(0, (BitConverter.ToUInt32(d, 156 + 2), BitConverter.ToUInt32(d, 156 + 10), false));
                    break;
                case 2 when d[88] == 0x25 && d[89] == 0x2F && d[90] is 0x40 or 0x43 or 0x45:
                    _roots.Add((BitConverter.ToUInt32(d, 156 + 2), BitConverter.ToUInt32(d, 156 + 10), true));
                    break;
            }
        }
    }

    public bool Exists(string path) => Find(path) is not null;

    /// <summary>Finds a file or directory; matching ignores case and version suffixes.</summary>
    public IsoFile? Find(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var (lba, size, joliet) in _roots)
        {
            var (l, s) = (lba, size);
            var found = true;
            for (var i = 0; i < parts.Length && found; i++)
            {
                found = false;
                foreach (var e in Entries(l, s, joliet))
                {
                    if (!string.Equals(e.Name, parts[i], StringComparison.OrdinalIgnoreCase)) continue;
                    (l, s) = (e.Lba, e.Size);
                    found = true;
                    break;
                }
            }
            if (found) return new IsoFile(path, l * SectorSize, s);
        }
        return null;
    }

    public byte[]? ReadAllBytes(string path)
    {
        var f = Find(path);
        return f is null ? null : Read(f.Offset, checked((int)f.Size));
    }

    public string? ReadText(string path) => ReadAllBytes(path) is { } b ? Encoding.UTF8.GetString(b) : null;

    /// <summary>The UEFI boot image in the El Torito catalog, when the image has one.</summary>
    public IsoBootImage? EfiBootImage()
    {
        if (_catalogLba < 0) return null;
        var c = Read(_catalogLba * SectorSize, SectorSize);
        var efiSection = c[1] == 0xEF;
        for (var i = 32; i + 32 <= c.Length; i += 32)
        {
            switch (c[i])
            {
                case 0x90 or 0x91:
                    efiSection = c[i + 1] == 0xEF;
                    break;
                case 0x88 when efiSection:
                    var count = BitConverter.ToUInt16(c, i + 6);
                    return new IsoBootImage(BitConverter.ToUInt32(c, i + 8) * (long)SectorSize, count * 512L);
            }
        }
        return null;
    }

    private IEnumerable<(string Name, long Lba, long Size)> Entries(long lba, long size, bool joliet)
    {
        var data = Read(lba * SectorSize, checked((int)size));
        for (var p = 0; p < data.Length;)
        {
            var len = data[p];
            if (len == 0)
            {
                p = (p / SectorSize + 1) * SectorSize;
                continue;
            }
            var idLen = data[p + 32];
            if (!(idLen == 1 && data[p + 33] is 0 or 1))
            {
                var name = joliet
                    ? Encoding.BigEndianUnicode.GetString(data, p + 33, idLen)
                    : RockRidgeName(data, p, len, idLen) ?? Encoding.ASCII.GetString(data, p + 33, idLen);
                var semi = name.IndexOf(';');
                if (semi >= 0) name = name[..semi];
                yield return (name.TrimEnd('.'), BitConverter.ToUInt32(data, p + 2), BitConverter.ToUInt32(data, p + 10));
            }
            p += len;
        }
    }

    private static string? RockRidgeName(byte[] d, int record, int recordLength, int idLength)
    {
        var p = record + 33 + idLength + ((idLength & 1) == 0 ? 1 : 0);
        var end = record + recordLength;
        while (p + 4 <= end)
        {
            var len = d[p + 2];
            if (len < 4 || p + len > end) return null;
            if (d[p] == (byte)'N' && d[p + 1] == (byte)'M' && len > 5) return Encoding.UTF8.GetString(d, p + 5, len - 5);
            p += len;
        }
        return null;
    }
}
