using System.Text;

namespace GpuPvmManager.Core.Deploy;

/// <summary>Where a file's bytes are in the image. Extents are set when it's in pieces; Offset is then the first piece's.</summary>
public sealed record IsoFile(string Path, long Offset, long Size, IReadOnlyList<(long Offset, int Length)>? Extents = null);

/// <summary>The EFI boot image from the El Torito catalog.</summary>
public sealed record IsoBootImage(long Offset, long Size);

/// <summary>
/// Reads an ISO 9660 image: Rock Ridge names, then plain names, then the Joliet tree, then UDF. Microsoft's ISOs keep
/// everything in UDF, with only a notice in ISO 9660. Installer ISOs are read from a file, so this never loads the image
/// into memory.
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
        return FindUdf(path, parts);
    }

    // ---- UDF (ECMA-167), read only: the anchor at sector 256 leads to the partition and the root directory.

    private const ushort UdfAnchor = 2, UdfPartition = 5, UdfLogicalVolume = 6, UdfTerminator = 8;
    private const ushort UdfFileSet = 256, UdfFileIdentifier = 257, UdfFileEntry = 261, UdfExtendedFileEntry = 266;
    private bool _udfRead;
    private (long Partition, long Root)? _udf;

    private static ushort Tag(byte[] d) => BitConverter.ToUInt16(d, 0);

    private IsoFile? FindUdf(string path, string[] parts)
    {
        try
        {
            if (!_udfRead)
            {
                _udfRead = true;
                _udf = ReadUdfRoot();
            }
            if (_udf is not { } udf) return null;
            var entry = udf.Root;
            foreach (var part in parts)
            {
                var (found, child) = UdfChild(udf.Partition, entry, part);
                if (!found) return null;
                entry = child;
            }
            var file = UdfContents(udf.Partition, entry);
            return new IsoFile(path, file.Offset, file.Size, file.Extents);
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentException or InvalidDataException or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private (long Partition, long Root)? ReadUdfRoot()
    {
        if (stream.Length < 257L * SectorSize) return null;
        var anchor = Read(256L * SectorSize, SectorSize);
        if (Tag(anchor) != UdfAnchor) return null;
        var sectors = BitConverter.ToUInt32(anchor, 16) / SectorSize;
        long first = BitConverter.ToUInt32(anchor, 20);
        long? partition = null, fileSet = null;
        for (var i = 0; i < sectors; i++)
        {
            var d = Read((first + i) * SectorSize, SectorSize);
            var tag = Tag(d);
            if (tag == UdfTerminator) break;
            if (tag == UdfPartition) partition = BitConverter.ToUInt32(d, 188);
            else if (tag == UdfLogicalVolume) fileSet = BitConverter.ToUInt32(d, 252);
        }
        if (partition is not { } start || fileSet is not { } set) return null;
        var descriptor = Read((start + set) * SectorSize, SectorSize);
        return Tag(descriptor) == UdfFileSet ? (start, BitConverter.ToUInt32(descriptor, 404)) : null;
    }

    /// <summary>Where a file entry's data is.</summary>
    private (long Offset, long Size, List<(long Offset, int Length)> Extents) UdfContents(long partition, long entry)
    {
        var offset = (partition + entry) * SectorSize;
        var e = Read(offset, SectorSize);
        var lengths = Tag(e) switch
        {
            UdfFileEntry => 168,
            UdfExtendedFileEntry => 208,
            _ => throw new InvalidDataException("This isn't a UDF file entry."),
        };
        var allocationLength = BitConverter.ToInt32(e, lengths + 4);
        var allocation = lengths + 8 + BitConverter.ToInt32(e, lengths);
        var size = BitConverter.ToInt64(e, 56);
        var extents = new List<(long, int)>();
        var layout = BitConverter.ToUInt16(e, 34) & 7;
        if (layout == 3) // The data is in the entry itself.
            extents.Add((offset + allocation, allocationLength));
        else
        {
            var step = layout switch { 0 => 8, 1 => 16, _ => throw new InvalidDataException("This UDF allocation layout isn't supported.") };
            for (var p = allocation; p + step <= allocation + allocationLength; p += step)
            {
                var raw = BitConverter.ToUInt32(e, p);
                var length = (int)(raw & 0x3FFFFFFF);
                if (length == 0) break;
                if (raw >> 30 == 0) extents.Add(((partition + BitConverter.ToUInt32(e, p + 4)) * SectorSize, length));
            }
        }
        return (extents.Count > 0 ? extents[0].Item1 : offset, size, extents);
    }

    private (bool Found, long Entry) UdfChild(long partition, long directory, string name)
    {
        var (_, size, extents) = UdfContents(partition, directory);
        var data = new byte[checked((int)size)];
        var at = 0;
        foreach (var (offset, length) in extents)
        {
            var part = Read(offset, Math.Min(length, data.Length - at));
            part.CopyTo(data, at);
            at += part.Length;
        }

        for (var p = 0; p + 38 <= at && BitConverter.ToUInt16(data, p) == UdfFileIdentifier;)
        {
            var characteristics = data[p + 18];
            int nameLength = data[p + 19];
            var implementation = BitConverter.ToUInt16(data, p + 36);
            const int deletedOrParent = 0x04 | 0x08;
            if ((characteristics & deletedOrParent) == 0 && nameLength > 0)
            {
                var start = p + 38 + implementation;
                var encoding = data[start] == 16 ? Encoding.BigEndianUnicode : Encoding.Latin1;
                if (string.Equals(encoding.GetString(data, start + 1, nameLength - 1), name, StringComparison.OrdinalIgnoreCase))
                    return (true, BitConverter.ToUInt32(data, p + 24));
            }
            p += (38 + implementation + nameLength + 3) & ~3;
        }
        return (false, 0);
    }

    public byte[]? ReadAllBytes(string path)
    {
        var f = Find(path);
        return f is null ? null : ReadRange(f, 0, checked((int)f.Size));
    }

    /// <summary>Part of a file, without reading the rest. Windows images are several gigabytes.</summary>
    /// <exception cref="EndOfStreamException">The range runs past what the file's entry says it holds.</exception>
    public byte[] ReadRange(IsoFile file, long offset, int count)
    {
        if (file.Extents is not { } extents) return Read(file.Offset + offset, count);
        var result = new byte[count];
        var done = 0;
        long start = 0;
        foreach (var (at, length) in extents)
        {
            var from = offset + done;
            if (done < count && from < start + length)
            {
                var part = Read(at + from - start, (int)Math.Min(count - done, start + length - from));
                part.CopyTo(result, done);
                done += part.Length;
            }
            start += length;
        }
        return done == count ? result : throw new EndOfStreamException();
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
