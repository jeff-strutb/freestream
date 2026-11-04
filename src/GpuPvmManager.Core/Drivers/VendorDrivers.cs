using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GpuPvmManager.Core.Models;

namespace GpuPvmManager.Core.Drivers;

/// <summary>A vendor driver package the app can download.</summary>
/// <param name="Version">The vendor's public version: AMD Adrenalin (26.10.2) or NVIDIA (621.14).</param>
/// <param name="Referer">Required by AMD's download server; null for others.</param>
public sealed record DriverRelease(GpuVendor Vendor, string Version, string DownloadUrl, string? Referer, string? DetailsUrl, bool IsWhql)
{
    public string FileName => Uri.TryCreate(DownloadUrl, UriKind.Absolute, out var u) ? Path.GetFileName(u.LocalPath) : "driver.exe";
}

/// <summary>Dotted numeric versions (26.10.2, 621.14, 32.0.21025.1001).</summary>
public static class DriverVersion
{
    public static int Compare(string? a, string? b)
    {
        var pa = Parts(a);
        var pb = Parts(b);
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    public static bool IsNewer(string? candidate, string? installed) =>
        !string.IsNullOrWhiteSpace(candidate) && (string.IsNullOrWhiteSpace(installed) || Compare(candidate, installed) > 0);

    private static long[] Parts(string? v) =>
        string.IsNullOrWhiteSpace(v) ? []
        : v.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => long.TryParse(new string(p.TakeWhile(char.IsAsciiDigit).ToArray()), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .ToArray();
}

/// <summary>
/// AMD: the product's driver page lists the full packages as
/// https://drivers.amd.com/drivers/whql-amd-software-adrenalin-edition-&lt;ver&gt;-win11-&lt;a|b&gt;.exe (the letter is the driver
/// branch for that card family). The download server needs Referer https://www.amd.com/.
/// </summary>
public static partial class AmdDriverPage
{
    public const string Referer = "https://www.amd.com/";

    [GeneratedRegex(@"https://drivers\.amd\.com/drivers/(?<whql>whql-)?amd-software-adrenalin-edition-(?<ver>\d+(?:\.\d+)+)-win1[01]-[a-z]\.exe", RegexOptions.IgnoreCase)]
    private static partial Regex PackageRx();

    [GeneratedRegex(@"\bRX\s*(?<num>\d{4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxModelRx();

    /// <summary>The newest full package on the page (WHQL preferred at equal versions); null if none.</summary>
    public static DriverRelease? ParseLatest(string html, string pageUrl)
    {
        var all = PackageRx().Matches(html)
            .Select(m => new DriverRelease(GpuVendor.Amd, m.Groups["ver"].Value, m.Value, Referer, pageUrl, m.Groups["whql"].Success))
            .DistinctBy(r => r.DownloadUrl, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return all
            .OrderByDescending(r => r.Version, Comparer<string>.Create(DriverVersion.Compare))
            .ThenByDescending(r => r.IsWhql)
            .FirstOrDefault();
    }

    /// <summary>
    /// The product page for a Radeon RX card from its Windows name, e.g. "AMD Radeon RX 7900 XTX" →
    /// …/radeon-rx/radeon-rx-7000-series/amd-radeon-rx-7900-xtx.html. Null when the name isn't an RX model.
    /// </summary>
    public static string? ProductPageUrl(string friendlyName)
    {
        var m = RxModelRx().Match(friendlyName);
        if (!m.Success) return null;
        var series = m.Groups["num"].Value[0] + "000";
        var slug = Regex.Replace(friendlyName.Replace("(TM)", "", StringComparison.OrdinalIgnoreCase).Replace("™", "").Trim().ToLowerInvariant(),
            @"[^a-z0-9]+", "-").Trim('-');
        if (!slug.StartsWith("amd-", StringComparison.Ordinal)) slug = "amd-" + slug;
        return $"https://www.amd.com/en/support/downloads/drivers.html/graphics/radeon-rx/radeon-rx-{series}-series/{slug}.html";
    }
}

/// <summary>
/// NVIDIA: lookupValueSearch.aspx gives series (TypeID=2) and products (TypeID=3); DriverManualLookup gives the
/// newest WHQL driver with its DownloadURL.
/// </summary>
public static class NvidiaLookup
{
    public const string SeriesUrl = "https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=2&ParentID=1";
    public static string ProductsUrl(int seriesId) => $"https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=3&ParentID={seriesId}";

    /// <summary>osID 57 = Windows 10/11 64-bit; DCH, WHQL.</summary>
    public static string DriverUrl(int seriesId, int productId) =>
        "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php" +
        $"?func=DriverManualLookup&psid={seriesId}&pfid={productId}&osID=57&languageCode=1033&beta=0&isWHQL=1&dltype=-1&dch=1&upCRD=0&qnf=0&sort1=0&numberOfResults=1";

    public sealed record Value(string Name, int Id);

    public static IReadOnlyList<Value> ParseValues(string xml) =>
        XDocument.Parse(xml).Descendants("LookupValue")
            .Select(e => new Value((string?)e.Element("Name") ?? "", int.TryParse((string?)e.Element("Value"), out var v) ? v : 0))
            .Where(v => v.Id != 0 && v.Name.Length > 0)
            .ToList();

    /// <summary>Desktop series first; notebook series only when the device name says it's a laptop GPU.</summary>
    public static IEnumerable<Value> CandidateSeries(IReadOnlyList<Value> series, string deviceName)
    {
        var laptop = deviceName.Contains("Laptop", StringComparison.OrdinalIgnoreCase);
        return series.Where(s => s.Name.Contains("Notebook", StringComparison.OrdinalIgnoreCase) == laptop);
    }

    /// <summary>Exact product match by the Windows device name ("NVIDIA GeForce RTX 4090"); "Laptop GPU" suffix ignored.</summary>
    public static Value? MatchProduct(IReadOnlyList<Value> products, string deviceName)
    {
        var want = Normalize(deviceName);
        return products.FirstOrDefault(p => Normalize(p.Name) == want);
    }

    private static string Normalize(string s) =>
        Regex.Replace(s.Replace("Laptop GPU", "", StringComparison.OrdinalIgnoreCase), @"\s+", " ").Trim().ToUpperInvariant();

    public static DriverRelease? ParseDriver(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("IDS", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0) return null;
        var info = ids[0].GetProperty("downloadInfo");
        string Get(string n) => info.TryGetProperty(n, out var p) ? p.GetString() ?? "" : "";
        var url = Get("DownloadURL");
        var version = Get("Version");
        if (url.Length == 0 || version.Length == 0) return null;
        return new DriverRelease(GpuVendor.Nvidia, version, url, null, Get("DetailsURL"), Get("IsWHQL") == "1");
    }

    /// <summary>Windows driver version → NVIDIA's public version: 32.0.15.6214 → 562.14 (last five digits).</summary>
    public static string PublicVersion(string windowsDriverVersion)
    {
        var parts = windowsDriverVersion.Split('.');
        if (parts.Length < 4) return "";
        var digits = parts[2] + parts[3].PadLeft(4, '0');
        if (digits.Length < 5) return "";
        var last5 = digits[^5..];
        return $"{int.Parse(last5[..3], CultureInfo.InvariantCulture)}.{last5[3..]}";
    }
}

/// <summary>The vendor version installed on the host, comparable with <see cref="DriverRelease.Version"/>.</summary>
public static class InstalledVendorVersion
{
    public static string Of(DisplayAdapter adapter) => adapter.Vendor switch
    {
        GpuVendor.Amd => adapter.VendorSoftwareVersion,
        GpuVendor.Nvidia => NvidiaLookup.PublicVersion(adapter.DriverVersion),
        _ => adapter.DriverVersion,
    };
}
