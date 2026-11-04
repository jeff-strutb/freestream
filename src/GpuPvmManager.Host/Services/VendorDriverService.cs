using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <param name="Installed">The vendor version installed on the host (AMD Adrenalin, NVIDIA public version).</param>
/// <param name="Unavailable">Why the app can't find the driver itself (Intel, unknown card, site unreachable).</param>
public sealed record DriverCheck(DisplayAdapter Adapter, string Installed, DriverRelease? Latest, string? Unavailable)
{
    public bool UpdateAvailable => Latest is not null && DriverVersion.IsNewer(Latest.Version, Installed);
}

/// <summary>Finds the newest driver for a GPU from its vendor (spec-changes: Driver sources).</summary>
public sealed class VendorDriverService(DownloadService downloads, ILogger<VendorDriverService> log)
{
    /// <summary>The 7-Zip release the proven procedure uses to extract driver packages.</summary>
    public const string SevenZipMsiUrl = "https://www.7-zip.org/a/7z2409-x64.msi";

    public const string IntelUnavailable =
        "Intel's site blocks automated downloads. Download the Intel graphics driver from intel.com, then choose Use a Package I Downloaded.";

    public async Task<DriverCheck> CheckAsync(DisplayAdapter adapter, CancellationToken ct = default)
    {
        var installed = InstalledVendorVersion.Of(adapter);
        try
        {
            return adapter.Vendor switch
            {
                GpuVendor.Amd => await AmdAsync(adapter, installed, ct).ConfigureAwait(false),
                GpuVendor.Nvidia => await NvidiaAsync(adapter, installed, ct).ConfigureAwait(false),
                GpuVendor.Intel => new DriverCheck(adapter, installed, null, IntelUnavailable),
                _ => new DriverCheck(adapter, installed, null, $"The app doesn't know where {adapter.FriendlyName}'s vendor publishes drivers."),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException or System.Text.Json.JsonException)
        {
            log.LogWarning(ex, "Driver lookup failed for {Gpu}", adapter.FriendlyName);
            return new DriverCheck(adapter, installed, null, $"Couldn't reach the vendor's site: {ex.Message}");
        }
    }

    private async Task<DriverCheck> AmdAsync(DisplayAdapter a, string installed, CancellationToken ct)
    {
        var page = AmdDriverPage.ProductPageUrl(a.FriendlyName);
        if (page is null)
            return new DriverCheck(a, installed, null, $"{a.FriendlyName} isn't a Radeon RX card the app can look up.");
        var html = await downloads.GetStringAsync(page, ct: ct).ConfigureAwait(false);
        var latest = AmdDriverPage.ParseLatest(html, page);
        return latest is null
            ? new DriverCheck(a, installed, null, $"AMD's page for {a.FriendlyName} lists no driver package.")
            : new DriverCheck(a, installed, latest, null);
    }

    private async Task<DriverCheck> NvidiaAsync(DisplayAdapter a, string installed, CancellationToken ct)
    {
        var series = NvidiaLookup.ParseValues(await downloads.GetStringAsync(NvidiaLookup.SeriesUrl, ct: ct).ConfigureAwait(false));
        foreach (var s in NvidiaLookup.CandidateSeries(series, a.FriendlyName))
        {
            var products = NvidiaLookup.ParseValues(await downloads.GetStringAsync(NvidiaLookup.ProductsUrl(s.Id), ct: ct).ConfigureAwait(false));
            if (NvidiaLookup.MatchProduct(products, a.FriendlyName) is not { } p) continue;
            var json = await downloads.GetStringAsync(NvidiaLookup.DriverUrl(s.Id, p.Id), ct: ct).ConfigureAwait(false);
            var latest = NvidiaLookup.ParseDriver(json);
            return latest is null
                ? new DriverCheck(a, installed, null, $"NVIDIA lists no driver for {a.FriendlyName}.")
                : new DriverCheck(a, installed, latest, null);
        }
        return new DriverCheck(a, installed, null, $"NVIDIA's catalog has no product named {a.FriendlyName}.");
    }

    /// <summary>NVIDIA's Linux driver (osID 12) for a dedicated GPU in a Linux guest.</summary>
    public async Task<DriverRelease?> NvidiaLinuxAsync(DisplayAdapter a, CancellationToken ct = default)
    {
        var series = NvidiaLookup.ParseValues(await downloads.GetStringAsync(NvidiaLookup.SeriesUrl, ct: ct).ConfigureAwait(false));
        foreach (var s in NvidiaLookup.CandidateSeries(series, a.FriendlyName))
        {
            var products = NvidiaLookup.ParseValues(await downloads.GetStringAsync(NvidiaLookup.ProductsUrl(s.Id), ct: ct).ConfigureAwait(false));
            if (NvidiaLookup.MatchProduct(products, a.FriendlyName) is not { } p) continue;
            var url = NvidiaLookup.DriverUrl(s.Id, p.Id).Replace("osID=57", "osID=12", StringComparison.Ordinal).Replace("&dch=1", "&dch=0", StringComparison.Ordinal);
            return NvidiaLookup.ParseDriver(await downloads.GetStringAsync(url, ct: ct).ConfigureAwait(false));
        }
        return null;
    }
}
