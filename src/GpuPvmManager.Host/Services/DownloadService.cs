using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>Bytes received and the total, when the server says.</summary>
public sealed record DownloadProgress(long Received, long? Total)
{
    public int Percent => Total is > 0 ? (int)Math.Clamp(Received * 100 / Total.Value, 0, 100) : 0;
}

/// <summary>
/// Downloads into %ProgramData%\GpuPvmManager\downloads, resuming a partial file with an HTTP Range request.
/// Vendor pages and APIs are read with a browser user agent (AMD's server checks the Referer, not the agent).
/// </summary>
public sealed class DownloadService(AppPaths paths, ILogger<DownloadService> log)
{
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true,
        ConnectTimeout = TimeSpan.FromSeconds(30),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static HttpRequestMessage Request(HttpMethod method, string url, string? referer)
    {
        var r = new HttpRequestMessage(method, url);
        r.Headers.UserAgent.ParseAdd(UserAgent);
        if (referer is not null) r.Headers.Referrer = new Uri(referer);
        return r;
    }

    public async Task<string> GetStringAsync(string url, string? referer = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        using var req = Request(HttpMethod.Get, url, referer);
        if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var resp = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads <paramref name="url"/> to downloads\<paramref name="fileName"/>, resuming a .part file. A finished
    /// file of the server's size is reused. Throws when the server answers with a page instead of the file (AMD
    /// redirects to "Download incomplete" without the Referer).
    /// </summary>
    public async Task<string> DownloadAsync(string url, string fileName, string? referer = null,
        IProgress<DownloadProgress>? progress = null, CancellationToken ct = default, string? folder = null)
    {
        folder ??= paths.Downloads;
        Directory.CreateDirectory(folder);
        var final = Path.Combine(folder, fileName);
        var part = final + ".part";

        long? total = null;
        using (var head = Request(HttpMethod.Head, url, referer))
        using (var resp = await Http.SendAsync(head, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            if (IsHtml(resp)) throw new InvalidOperationException($"The server sent a web page instead of {fileName} ({resp.RequestMessage?.RequestUri}).");
            total = resp.Content.Headers.ContentLength;
        }

        if (File.Exists(final) && total is { } t0 && new FileInfo(final).Length == t0)
        {
            progress?.Report(new DownloadProgress(t0, t0));
            return final;
        }

        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (total is { } t1 && have > t1) { File.Delete(part); have = 0; }

        using var req = Request(HttpMethod.Get, url, referer);
        if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
        using var get = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        get.EnsureSuccessStatusCode();
        if (IsHtml(get)) throw new InvalidOperationException($"The server sent a web page instead of {fileName}.");
        if (have > 0 && get.StatusCode != HttpStatusCode.PartialContent)
        {
            log.LogInformation("Server ignored the range request for {File}; starting over", fileName);
            have = 0;
        }

        await using (var src = await get.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
        {
            var buffer = new byte[1 << 20];
            var received = have;
            var lastReport = DateTime.MinValue;
            int n;
            while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                received += n;
                if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(250))
                {
                    progress?.Report(new DownloadProgress(received, total));
                    lastReport = DateTime.UtcNow;
                }
            }
            progress?.Report(new DownloadProgress(received, total));
        }

        if (total is { } t2 && new FileInfo(part).Length != t2)
            throw new IOException($"{fileName} is {new FileInfo(part).Length} bytes; the server said {t2}. Try again to resume.");
        File.Move(part, final, overwrite: true);
        log.LogInformation("Downloaded {File} ({Bytes} bytes)", fileName, new FileInfo(final).Length);
        return final;
    }

    private static bool IsHtml(HttpResponseMessage r) =>
        r.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true;
}
