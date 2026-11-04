using System.Text.Json;
using System.Text.RegularExpressions;

namespace GpuPvmManager.Core.Deploy;

/// <summary>A Linux installer the app can download. Sha256 is the publisher's own checksum.</summary>
public sealed record DistroImage(string Id, string Name, string Url, string FileName, string Sha256);

/// <summary>
/// Reads each distribution's own release feed, so the app always offers its current release: Ubuntu's
/// meta-release-lts and SHA256SUMS, Debian's SHA256SUMS, Fedora's releases.json and openSUSE's .sha256 file.
/// </summary>
public static partial class DistroCatalog
{
    public const string UbuntuFeed = "https://changelogs.ubuntu.com/meta-release-lts";
    public const string DebianBase = "https://cdimage.debian.org/debian-cd/current/amd64/iso-dvd/";
    public const string FedoraFeed = "https://fedoraproject.org/releases.json";
    public const string OpenSuseIso = "https://download.opensuse.org/tumbleweed/iso/openSUSE-Tumbleweed-DVD-x86_64-Current.iso";

    /// <summary>The newest supported LTS series, e.g. 26.04, from meta-release-lts.</summary>
    public static string UbuntuSeries(string metaRelease)
    {
        string? series = null;
        foreach (var block in metaRelease.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var version = UbuntuVersion().Match(block);
            if (version.Success && block.Contains("Supported: 1", StringComparison.Ordinal)) series = version.Groups["series"].Value;
        }
        return series ?? throw new InvalidDataException("Ubuntu's release list has no supported LTS.");
    }

    public static DistroImage UbuntuDesktop(string series, string sha256Sums)
    {
        var (file, sha) = Newest(sha256Sums, UbuntuDesktopFile());
        return new DistroImage("ubuntu-desktop", $"Ubuntu {series} LTS Desktop", $"https://releases.ubuntu.com/{series}/{file}", file, sha);
    }

    public static DistroImage UbuntuServer(string series, string sha256Sums)
    {
        var (file, sha) = Newest(sha256Sums, UbuntuServerFile());
        return new DistroImage("ubuntu-server", $"Ubuntu {series} LTS Server", $"https://releases.ubuntu.com/{series}/{file}", file, sha);
    }

    public static DistroImage Debian(string sha256Sums)
    {
        var (file, sha) = Newest(sha256Sums, DebianFile());
        var version = DebianFile().Match(file).Groups["version"].Value;
        return new DistroImage("debian", $"Debian {version}", DebianBase + file, file, sha);
    }

    /// <summary>
    /// Fedora has no full ISO for Workstation: its Live ISO has no automated installer, so Workstation comes from the
    /// network install ISO. Server has a full DVD.
    /// </summary>
    public static IReadOnlyList<DistroImage> Fedora(string releasesJson)
    {
        using var doc = JsonDocument.Parse(releasesJson);
        var isos = doc.RootElement.EnumerateArray()
            .Where(e => e.GetProperty("arch").GetString() == "x86_64")
            .Where(e => e.GetProperty("link").GetString()!.EndsWith(".iso", StringComparison.Ordinal))
            .Where(e => int.TryParse(e.GetProperty("version").GetString(), out _))
            .Select(e => (Link: e.GetProperty("link").GetString()!, Version: e.GetProperty("version").GetString()!,
                Variant: e.GetProperty("variant").GetString()!, Sha: e.GetProperty("sha256").GetString()!.ToLowerInvariant()))
            .OrderByDescending(e => int.Parse(e.Version))
            .ToList();
        var netinst = isos.FirstOrDefault(e => e.Variant == "Everything" && e.Link.Contains("netinst", StringComparison.Ordinal));
        var dvd = isos.FirstOrDefault(e => e.Variant == "Server" && e.Link.Contains("-dvd-", StringComparison.Ordinal));
        if (netinst.Link is null || dvd.Link is null) throw new InvalidDataException("Fedora's release list has no matching ISO.");
        static string File(string link) => link[(link.LastIndexOf('/') + 1)..];
        return
        [
            new DistroImage("fedora", $"Fedora {netinst.Version} Workstation", netinst.Link, File(netinst.Link), netinst.Sha),
            new DistroImage("fedora-server", $"Fedora {dvd.Version} Server", dvd.Link, File(dvd.Link), dvd.Sha),
        ];
    }

    public static DistroImage OpenSuse(string sha256File)
    {
        var m = ShaLine().Match(sha256File.Trim());
        if (!m.Success) throw new InvalidDataException("openSUSE's checksum file couldn't be read.");
        var file = m.Groups["file"].Value;
        return new DistroImage("opensuse", "openSUSE Tumbleweed", OpenSuseIso, file, m.Groups["sha"].Value.ToLowerInvariant());
    }

    /// <summary>Whether the install fetches its packages from the internet.</summary>
    public static bool NeedsNetwork(string id) => id is "debian" or "fedora";

    /// <summary>A desktop or a server is what this image is, so there's nothing to choose.</summary>
    public static bool? FixedDesktop(string id) => id switch
    {
        "ubuntu-desktop" => true,
        "ubuntu-server" or "fedora-server" => false,
        _ => null,
    };

    private static (string File, string Sha) Newest(string sums, Regex fileName)
    {
        var found = sums.Split('\n')
            .Select(l => ShaLine().Match(l.Trim()))
            .Where(m => m.Success && fileName.IsMatch(m.Groups["file"].Value))
            .Select(m => (File: m.Groups["file"].Value, Sha: m.Groups["sha"].Value.ToLowerInvariant()))
            .OrderByDescending(x => Version.Parse(fileName.Match(x.File).Groups["version"].Value + (fileName.Match(x.File).Groups["version"].Value.Contains('.') ? "" : ".0")))
            .ToList();
        return found.Count > 0 ? found[0] : throw new InvalidDataException("The release's checksum list has no matching ISO.");
    }

    [GeneratedRegex(@"^Version:\s+(?<series>\d+\.\d+)", RegexOptions.Multiline)]
    private static partial Regex UbuntuVersion();
    [GeneratedRegex(@"^ubuntu-(?<version>\d+\.\d+(?:\.\d+)*)-live-server-amd64\.iso$")]
    private static partial Regex UbuntuServerFile();
    [GeneratedRegex(@"^ubuntu-(?<version>\d+\.\d+(?:\.\d+)*)-desktop-amd64\.iso$")]
    private static partial Regex UbuntuDesktopFile();
    [GeneratedRegex(@"^debian-(?<version>\d+\.\d+\.\d+)-amd64-DVD-1\.iso$")]
    private static partial Regex DebianFile();
    [GeneratedRegex(@"^(?<sha>[0-9a-fA-F]{64})\s+\*?(?<file>\S+)$")]
    private static partial Regex ShaLine();
}
