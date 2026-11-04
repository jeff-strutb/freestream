using System.Text;

namespace GpuPvmManager.Core.Deploy;

/// <summary>
/// Writes the small read-only ISO that carries a Linux answer file. It goes in a second DVD drive, so an installer
/// can never choose it as the target disk. Root directory only, with Joliet for names ISO 9660 can't hold
/// (user-data, meta-data).
/// </summary>
public static class SeedIso
{
    private const int Sector = IsoImage.SectorSize;
    private const int PrimaryPathTable = 19;
    private const int JolietPathTable = 21;
    private const int PrimaryRoot = 23;
    private const int JolietRoot = 24;
    private const int FirstFile = 25;

    public static byte[] Build(string volumeLabel, IReadOnlyDictionary<string, byte[]> files) =>
        Build(volumeLabel, files, DateTimeOffset.UtcNow);

    public static byte[] Build(string volumeLabel, IReadOnlyDictionary<string, byte[]> files, DateTimeOffset now)
    {
        if (volumeLabel.Length is 0 or > 16) throw new ArgumentException("Joliet labels hold 16 characters.", nameof(volumeLabel));
        var ordered = files.OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
        var extents = new List<(string Name, int Lba, byte[] Data)>();
        var next = FirstFile;
        foreach (var (name, data) in ordered)
        {
            extents.Add((name, next, data));
            next += Math.Max(1, (data.Length + Sector - 1) / Sector);
        }

        var image = new byte[next * Sector];
        Descriptor(image, 16, 1, volumeLabel, next, PrimaryPathTable, PrimaryRoot, now);
        Descriptor(image, 17, 2, volumeLabel, next, JolietPathTable, JolietRoot, now);
        image[18 * Sector] = 255;
        Encoding.ASCII.GetBytes("CD001").CopyTo(image, 18 * Sector + 1);
        image[18 * Sector + 6] = 1;

        PathTables(image, PrimaryPathTable, PrimaryRoot);
        PathTables(image, JolietPathTable, JolietRoot);

        Directory(image, PrimaryRoot, extents.Select(e => (Id: Encoding.ASCII.GetBytes(ShortName(e.Name) + ";1"), e.Lba, e.Data.Length)), now);
        Directory(image, JolietRoot, extents.Select(e => (Id: Encoding.BigEndianUnicode.GetBytes(e.Name), e.Lba, e.Data.Length)), now);

        foreach (var (_, lba, data) in extents) data.CopyTo(image, lba * Sector);
        return image;
    }

    /// <summary>The ISO 9660 8.3 form; Joliet carries the real name.</summary>
    public static string ShortName(string name)
    {
        var dot = name.LastIndexOf('.');
        var stem = dot >= 0 ? name[..dot] : name;
        var ext = dot >= 0 ? name[(dot + 1)..] : "";
        static string Clean(string s, int max) =>
            new(s.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').Take(max).ToArray());
        return $"{Clean(stem, 8)}.{Clean(ext, 3)}";
    }

    private static void Descriptor(byte[] img, int sector, byte type, string label, int totalSectors, int pathTable, int root, DateTimeOffset now)
    {
        var d = sector * Sector;
        var joliet = type == 2;
        img[d] = type;
        Encoding.ASCII.GetBytes("CD001").CopyTo(img, d + 1);
        img[d + 6] = 1;
        Text(img, d + 8, 32, "", joliet);
        Text(img, d + 40, 32, label, joliet);
        BothEndian32(img, d + 80, totalSectors);
        if (joliet) new byte[] { 0x25, 0x2F, 0x45 }.CopyTo(img, d + 88);
        BothEndian16(img, d + 120, 1);
        BothEndian16(img, d + 124, 1);
        BothEndian16(img, d + 128, Sector);
        BothEndian32(img, d + 132, 10);
        BitConverter.TryWriteBytes(img.AsSpan(d + 140), pathTable);
        WriteBigEndian32(img, d + 148, pathTable + 1);
        Record(img, d + 156, [0], root, Sector, directory: true, now);
        foreach (var (at, len) in new[] { (190, 128), (318, 128), (446, 128), (574, 128), (702, 37), (739, 37), (776, 37) })
            Text(img, d + at, len, "", joliet);
        LongDate(img, d + 813, now);
        LongDate(img, d + 830, now);
        Unset(img, d + 847);
        Unset(img, d + 864);
        img[d + 881] = 1;
    }

    private static void PathTables(byte[] img, int sector, int root)
    {
        // A single entry: root, its own parent.
        var l = sector * Sector;
        img[l] = 1;
        BitConverter.TryWriteBytes(img.AsSpan(l + 2), root);
        img[l + 6] = 1;
        var m = (sector + 1) * Sector;
        img[m] = 1;
        WriteBigEndian32(img, m + 2, root);
        img[m + 7] = 1;
    }

    private static void Directory(byte[] img, int sector, IEnumerable<(byte[] Id, int Lba, int Size)> entries, DateTimeOffset now)
    {
        var p = sector * Sector;
        p += Record(img, p, [0], sector, Sector, directory: true, now);
        p += Record(img, p, [1], sector, Sector, directory: true, now);
        foreach (var (id, lba, size) in entries)
        {
            if (p + 33 + id.Length + 1 > (sector + 1) * Sector) throw new ArgumentException("Too many files for one directory sector.");
            p += Record(img, p, id, lba, size, directory: false, now);
        }
    }

    private static int Record(byte[] img, int at, byte[] id, int lba, int size, bool directory, DateTimeOffset now)
    {
        var length = 33 + id.Length;
        if ((length & 1) != 0) length++;
        img[at] = (byte)length;
        BothEndian32(img, at + 2, lba);
        BothEndian32(img, at + 10, size);
        var u = now.ToUniversalTime();
        img[at + 18] = (byte)(u.Year - 1900);
        img[at + 19] = (byte)u.Month;
        img[at + 20] = (byte)u.Day;
        img[at + 21] = (byte)u.Hour;
        img[at + 22] = (byte)u.Minute;
        img[at + 23] = (byte)u.Second;
        img[at + 25] = (byte)(directory ? 2 : 0);
        BothEndian16(img, at + 28, 1);
        img[at + 32] = (byte)id.Length;
        id.CopyTo(img, at + 33);
        return length;
    }

    private static void Text(byte[] img, int at, int length, string value, bool joliet)
    {
        if (joliet)
        {
            for (var i = 0; i + 1 < length; i += 2)
            {
                img[at + i] = 0;
                img[at + i + 1] = (byte)' ';
            }
            Encoding.BigEndianUnicode.GetBytes(value).CopyTo(img, at);
            return;
        }
        Array.Fill(img, (byte)' ', at, length);
        Encoding.ASCII.GetBytes(value).CopyTo(img, at);
    }

    private static void LongDate(byte[] img, int at, DateTimeOffset now)
    {
        Encoding.ASCII.GetBytes(now.ToUniversalTime().ToString("yyyyMMddHHmmss") + "00").CopyTo(img, at);
        img[at + 16] = 0;
    }

    private static void Unset(byte[] img, int at)
    {
        Array.Fill(img, (byte)'0', at, 16);
        img[at + 16] = 0;
    }

    private static void BothEndian32(byte[] img, int at, int v)
    {
        BitConverter.TryWriteBytes(img.AsSpan(at), v);
        WriteBigEndian32(img, at + 4, v);
    }

    private static void BothEndian16(byte[] img, int at, int v)
    {
        img[at] = (byte)v;
        img[at + 1] = (byte)(v >> 8);
        img[at + 2] = (byte)(v >> 8);
        img[at + 3] = (byte)v;
    }

    private static void WriteBigEndian32(byte[] img, int at, int v)
    {
        img[at] = (byte)(v >> 24);
        img[at + 1] = (byte)(v >> 16);
        img[at + 2] = (byte)(v >> 8);
        img[at + 3] = (byte)v;
    }
}

/// <summary>The newc cpio format, which is what a Linux initramfs is.</summary>
public static class Cpio
{
    public static byte[] Build(IReadOnlyDictionary<string, byte[]> files)
    {
        using var s = new MemoryStream();
        var ino = 1;
        foreach (var (name, data) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            Entry(s, name, data, ino++, 0x81A4);
        Entry(s, "TRAILER!!!", [], 0, 0);
        return s.ToArray();
    }

    private static void Entry(Stream s, string name, byte[] data, int ino, int mode)
    {
        var nameBytes = Encoding.ASCII.GetBytes(name + "\0");
        var header = "070701" + string.Concat(new[] { ino, mode, 0, 0, 1, 0, data.Length, 0, 0, 0, 0, nameBytes.Length, 0 }.Select(v => v.ToString("x8")));
        s.Write(Encoding.ASCII.GetBytes(header));
        s.Write(nameBytes);
        Align(s);
        s.Write(data);
        Align(s);
    }

    private static void Align(Stream s)
    {
        while (s.Position % 4 != 0) s.WriteByte(0);
    }
}
