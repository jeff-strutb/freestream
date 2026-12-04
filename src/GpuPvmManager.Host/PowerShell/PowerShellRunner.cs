using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GpuPvmManager.Core.Scripting;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.PowerShell;

public enum ScriptAccess
{
    /// <summary>Runs in parallel with other reads.</summary>
    Read,
    /// <summary>Serialized through one global gate: one write operation at a time.</summary>
    Write,
}

/// <summary>A script returned ok=false, or produced no result object.</summary>
public sealed class ScriptFailedException(string script, ScriptError error, string stderr, int exitCode)
    : Exception(error.Message)
{
    public string Script { get; } = script;
    public ScriptError Error { get; } = error;
    public string Stderr { get; } = stderr;
    public int ExitCode { get; } = exitCode;
    public string Category => Error.Category;
}

/// <summary>
/// Runs embedded .ps1 scripts in out-of-process Windows PowerShell 5.1:
/// powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File &lt;script&gt; -ArgsJson &lt;file&gt;.
/// Reads the single JSON result from stdout and ##progress lines from stderr.
/// </summary>
public sealed class PowerShellRunner(ScriptCatalog catalog, AppPaths paths, ILogger<PowerShellRunner> log)
{
    private static readonly SemaphoreSlim WriteGate = new(1, 1);
    private static readonly SemaphoreSlim DismGate = new(1, 1);
    private const int MaxLoggedResultChars = 8192;

    /// <summary>After cancellation, how long a script gets to stop at its next step boundary before the process tree is killed.</summary>
    public TimeSpan CancelGracePeriod { get; init; } = TimeSpan.FromSeconds(60);

    public string PowerShellPath { get; init; } = AppPaths.PowerShellExe;

    /// <summary>A script holding the DISM gate is running, such as a Windows deploy, which takes minutes.</summary>
    public static bool DismBusy => DismGate.CurrentCount == 0;

    /// <summary>
    /// DISM refuses to initialize while another process is using it (0xc0040009), so every script that uses it runs
    /// through here, one at a time.
    /// </summary>
    public async Task<T> WithDismAsync<T>(Func<Task<T>> run, CancellationToken ct = default)
    {
        await DismGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await run().ConfigureAwait(false);
        }
        finally
        {
            DismGate.Release();
        }
    }

    public async Task<T> RunAsync<T>(string script, object args, ScriptAccess access,
        IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        var data = await RunRawAsync(script, args, access, progress, ct).ConfigureAwait(false);
        return data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? default!
            : data.Deserialize<T>(ScriptProtocol.JsonOptions)!;
    }

    public async Task<JsonElement> RunRawAsync(string script, object args, ScriptAccess access,
        IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        var path = catalog.Materialize(script);
        return await RunFileAsync(script, path, args, access, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Runs a script file on disk. Used by RunRawAsync and by integration tests.</summary>
    internal async Task<JsonElement> RunFileAsync(string script, string scriptPath, object args, ScriptAccess access,
        IProgress<ScriptProgress>? progress, CancellationToken ct)
    {
        if (paths.Demo)
            throw new InvalidOperationException($"This is a demo with sample virtual machines, so {script} wasn't run. Start the app without --demo to manage this host.");
        if (access == ScriptAccess.Write)
            await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync(script, scriptPath, args, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            if (access == ScriptAccess.Write) WriteGate.Release();
        }
    }

    private async Task<JsonElement> ExecuteAsync(string script, string scriptPath, object args,
        IProgress<ScriptProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(paths.Runs);
        var runId = Guid.NewGuid().ToString("N");
        var argsPath = Path.Combine(paths.Runs, runId + ".json");
        var cancelPath = Path.Combine(paths.Runs, runId + ".cancel");
        var resultPath = Path.Combine(paths.Runs, runId + ".result.json");

        var node = JsonSerializer.SerializeToNode(args, ScriptProtocol.JsonOptions) as JsonObject ?? new JsonObject();
        node["cancelFile"] = cancelPath;
        // The script writes its { ok, data, error } here rather than to stdout: a large result written to a pipe
        // the app isn't draining blocked the script forever (seen with readManifest), and with it every write after it.
        node["resultFile"] = resultPath;
        await File.WriteAllTextAsync(argsPath, node.ToJsonString(), new UTF8Encoding(false), CancellationToken.None).ConfigureAwait(false);

        var psi = new ProcessStartInfo(PowerShellPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath, "-ArgsJson", argsPath })
            psi.ArgumentList.Add(a);

        var sw = Stopwatch.StartNew();
        var stderr = new StringBuilder();
        var cancelled = false;
        var killed = false;
        using var process = new Process { StartInfo = psi };
        log.LogInformation("Script {Script} starting with {Args}", script, Redact(node).ToJsonString());

        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Windows PowerShell didn't start ({PowerShellPath}).");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (ScriptProtocol.TryParseProgress(line, out var p))
                        progress?.Report(p);
                    else
                        lock (stderr) stderr.AppendLine(line);
                }
            }, CancellationToken.None);

            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cooperative first: the script checks the cancel file between steps and runs its finally
                // (dismount). The process tree is killed only if it doesn't stop within the grace period.
                cancelled = true;
                await File.WriteAllTextAsync(cancelPath, "cancel", CancellationToken.None).ConfigureAwait(false);
                using var grace = new CancellationTokenSource(CancelGracePeriod);
                try
                {
                    await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    killed = true;
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }

            // The process has exited, so both pipes are at end of file; the bound only keeps a stray handle
            // holder from turning a finished script back into a hang.
            var stdout = await DrainAsync(stdoutTask).ConfigureAwait(false) ?? "";
            await DrainAsync(stderrTask.ContinueWith(_ => "", TaskScheduler.Default)).ConfigureAwait(false);
            sw.Stop();
            var resultText = File.Exists(resultPath)
                ? await File.ReadAllTextAsync(resultPath, CancellationToken.None).ConfigureAwait(false)
                : stdout;

            var exitCode = process.ExitCode;
            string errText;
            lock (stderr) errText = stderr.ToString();

            log.LogInformation("Script {Script} exited {ExitCode} after {Duration} ms{Cancel}; result {Result}",
                script, exitCode, sw.ElapsedMilliseconds,
                cancelled ? (killed ? " (cancelled, process tree killed)" : " (cancelled)") : "",
                Truncate(resultText.Trim()));
            if (errText.Length > 0)
                log.LogWarning("Script {Script} stderr: {Stderr}", script, Truncate(errText));

            if (cancelled)
                throw new OperationCanceledException($"{script} was cancelled.", ct);

            var envelope = ScriptProtocol.ParseEnvelope(resultText);
            if (envelope is null)
                throw new ScriptFailedException(script, new ScriptError
                {
                    Message = $"{script} returned no result (exit code {exitCode}). {FirstLine(errText)}".Trim(),
                    Category = "NoResult",
                    FullyQualifiedErrorId = "GpuPvm.NoResult",
                }, errText, exitCode);

            if (!envelope.Ok)
                throw new ScriptFailedException(script, envelope.Error ?? new ScriptError { Message = $"{script} failed." }, errText, exitCode);

            return envelope.Data.Clone();
        }
        finally
        {
            TryDelete(argsPath);
            TryDelete(cancelPath);
            TryDelete(resultPath);
        }
    }

    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private static async Task<string?> DrainAsync(Task<string> read)
    {
        try
        {
            return await read.WaitAsync(DrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    internal static JsonNode Redact(JsonNode node)
    {
        var copy = node.DeepClone();
        RedactInPlace(copy);
        return copy;
    }

    private static void RedactInPlace(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    if (ScriptProtocol.IsSecretName(key)) o[key] = "***";
                    else RedactInPlace(o[key]);
                }
                break;
            case JsonArray a:
                foreach (var item in a) RedactInPlace(item);
                break;
        }
    }

    private static string Truncate(string s) => s.Length <= MaxLoggedResultChars ? s : s[..MaxLoggedResultChars] + "...";

    private static string FirstLine(string s)
    {
        var line = s.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
        return line?.Trim() ?? "";
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
