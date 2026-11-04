using System.Security.Cryptography;
using System.Text;

namespace GpuPvmManager.Core.Deploy;

/// <summary>
/// SHA-512 crypt ($6$), the password format every Linux installer's answer file accepts. Implements Ulrich Drepper's
/// SHA-crypt specification at the default 5000 rounds. Checked against OpenSSL's "passwd -6".
/// </summary>
public static class Sha512Crypt
{
    private const string Alphabet = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private const int Rounds = 5000;

    public static string Hash(string password) => Hash(password, NewSalt());

    public static string Hash(string password, string salt)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (salt.Length is 0 or > 16 || salt.Any(c => !Alphabet.Contains(c)))
            throw new ArgumentException("The salt must be 1 to 16 characters from ./0-9A-Za-z.", nameof(salt));
        var key = Encoding.UTF8.GetBytes(password);
        var s = Encoding.ASCII.GetBytes(salt);

        var alt = SHA512.HashData([.. key, .. s, .. key]);

        using var a = new MemoryStream();
        a.Write(key);
        a.Write(s);
        for (var n = key.Length; n > 0; n -= 64) a.Write(alt, 0, Math.Min(n, 64));
        for (var n = key.Length; n > 0; n >>= 1)
        {
            if ((n & 1) != 0) a.Write(alt);
            else a.Write(key);
        }
        var digest = SHA512.HashData(a.ToArray());

        using var dp = new MemoryStream();
        for (var i = 0; i < key.Length; i++) dp.Write(key);
        var dpHash = SHA512.HashData(dp.ToArray());
        var p = Repeat(dpHash, key.Length);

        using var ds = new MemoryStream();
        for (var i = 0; i < 16 + digest[0]; i++) ds.Write(s);
        var dsHash = SHA512.HashData(ds.ToArray());
        var q = Repeat(dsHash, s.Length);

        for (var i = 0; i < Rounds; i++)
        {
            using var c = new MemoryStream();
            if ((i & 1) != 0) c.Write(p);
            else c.Write(digest);
            if (i % 3 != 0) c.Write(q);
            if (i % 7 != 0) c.Write(p);
            if ((i & 1) != 0) c.Write(digest);
            else c.Write(p);
            digest = SHA512.HashData(c.ToArray());
        }

        var sb = new StringBuilder("$6$").Append(salt).Append('$');
        ReadOnlySpan<(int, int, int)> order =
        [
            (0, 21, 42), (22, 43, 1), (44, 2, 23), (3, 24, 45), (25, 46, 4), (47, 5, 26), (6, 27, 48),
            (28, 49, 7), (50, 8, 29), (9, 30, 51), (31, 52, 10), (53, 11, 32), (12, 33, 54), (34, 55, 13),
            (56, 14, 35), (15, 36, 57), (37, 58, 16), (59, 17, 38), (18, 39, 60), (40, 61, 19), (62, 20, 41),
        ];
        foreach (var (b2, b1, b0) in order) To64(sb, (digest[b2] << 16) | (digest[b1] << 8) | digest[b0], 4);
        To64(sb, digest[63], 2);
        return sb.ToString();
    }

    private static byte[] Repeat(byte[] seq, int length)
    {
        var r = new byte[length];
        for (var i = 0; i < length; i++) r[i] = seq[i % seq.Length];
        return r;
    }

    private static void To64(StringBuilder sb, int v, int n)
    {
        for (; n > 0; n--, v >>= 6) sb.Append(Alphabet[v & 0x3f]);
    }

    private static string NewSalt()
    {
        var b = RandomNumberGenerator.GetBytes(16);
        return new string(b.Select(x => Alphabet[x & 0x3f]).ToArray());
    }
}
