using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace GpuPvmManager.Host.PowerShell;

/// <summary>
/// Writes embedded scripts to %ProgramData%\GpuPvmManager\scripts\&lt;hash&gt;.ps1. The file name is the
/// content hash, so a file is never edited in place: a changed script is a new file.
/// </summary>
public sealed class ScriptCatalog(AppPaths paths)
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private readonly ConcurrentDictionary<string, string> _materialized = new(StringComparer.OrdinalIgnoreCase);

    public static byte[] ReadEmbedded(string name)
    {
        using var s = typeof(ScriptCatalog).Assembly.GetManifestResourceStream($"Scripts.{name}.ps1")
            ?? throw new InvalidOperationException($"Script {name}.ps1 isn't embedded in the app.");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var bytes = ms.ToArray();
        // Windows PowerShell 5.1 reads BOM-less files as ANSI; always write UTF-8 with BOM.
        return bytes.AsSpan().StartsWith(Utf8Bom) ? bytes : [.. Utf8Bom, .. bytes];
    }

    public static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>Returns the on-disk path for the script, writing it if this content hasn't been written yet.</summary>
    public string Materialize(string name) => _materialized.GetOrAdd(name, n =>
    {
        var bytes = ReadEmbedded(n);
        var path = Path.Combine(paths.Scripts, Hash(bytes) + ".ps1");
        Directory.CreateDirectory(paths.Scripts);
        if (File.Exists(path) && Hash(File.ReadAllBytes(path)) == Hash(bytes))
            return path;
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
        return path;
    });

    public static string ReadEmbeddedText(string name) => Encoding.UTF8.GetString(ReadEmbedded(name)).TrimStart('﻿');
}
