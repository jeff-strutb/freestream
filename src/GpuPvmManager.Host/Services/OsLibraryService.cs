using System.Text.Json;
using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Core.Scripting;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>
/// The ISOs saved on this machine, so an OS is only ever downloaded once. Downloads live in
/// %ProgramData%\GpuPvmManager\isos; an added ISO stays where it is and only its path is remembered.
/// </summary>
public sealed class OsLibraryService(AppPaths paths, LinuxDeployService linux, ILogger<OsLibraryService> log)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private readonly Lock _gate = new();

    private string ListFile => Path.Combine(paths.Root, "os-library.json");

    /// <summary>Everything saved whose file is still there.</summary>
    public IReadOnlyList<SavedOs> All()
    {
        lock (_gate) return Read().Where(o => File.Exists(o.Path)).OrderBy(o => o.Kind).ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public SavedOs? Find(string id) => All().FirstOrDefault(o => o.Id == id);

    /// <summary>What an ISO is and how it can install.</summary>
    public static Task<OsCheck> CheckAsync(string isoPath, CancellationToken ct = default) => Task.Run(() =>
    {
        using var f = File.OpenRead(isoPath);
        return OsIdentifier.Check(IsoImage.Open(f));
    }, ct);

    /// <summary>Remembers the user's own ISO after checking it. One no VM could start is refused.</summary>
    /// <exception cref="InvalidDataException">The file isn't a usable ISO.</exception>
    public async Task<SavedOs> AddAsync(string isoPath, CancellationToken ct = default)
    {
        var check = await CheckAsync(isoPath, ct).ConfigureAwait(false);
        if (check.Install == OsInstall.Unusable) throw new InvalidDataException(check.Reason);
        var os = new SavedOs("added-" + Guid.NewGuid().ToString("N"), check.Name, check.Kind, isoPath, Added: true,
            check.Install, check.Reason, check.UnsignedBoot);
        lock (_gate)
        {
            var list = Read();
            if (list.FirstOrDefault(o => string.Equals(o.Path, isoPath, StringComparison.OrdinalIgnoreCase)) is { } existing) return existing;
            list.Add(os);
            Write(list);
        }
        return os;
    }

    /// <summary>The ISO for a catalog entry, downloading it the first time.</summary>
    public async Task<SavedOs> EnsureAsync(DistroImage image, IProgress<ScriptProgress>? progress, CancellationToken ct)
    {
        if (Find(image.Id) is { } saved && string.Equals(Path.GetFileName(saved.Path), image.FileName, StringComparison.OrdinalIgnoreCase)) return saved;
        Directory.CreateDirectory(paths.Isos);
        var path = await linux.DownloadAsync(image, paths.Isos, progress, ct).ConfigureAwait(false);
        var os = new SavedOs(image.Id, image.Name, OsKind.Linux, path, Added: false);
        lock (_gate)
        {
            var list = Read();
            foreach (var old in list.Where(o => o.Id == image.Id && !string.Equals(o.Path, path, StringComparison.OrdinalIgnoreCase)))
                DeleteFile(old.Path);
            list.RemoveAll(o => o.Id == image.Id);
            list.Add(os);
            Write(list);
        }
        return os;
    }

    /// <summary>Forgets an entry. A download's file is deleted; the user's own ISO is left alone.</summary>
    public void Remove(SavedOs os)
    {
        lock (_gate)
        {
            var list = Read();
            list.RemoveAll(o => o.Id == os.Id);
            Write(list);
        }
        if (!os.Added) DeleteFile(os.Path);
    }

    private void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogWarning(ex, "Couldn't delete {Path}", path); }
    }

    private List<SavedOs> Read()
    {
        if (!File.Exists(ListFile)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SavedOs>>(File.ReadAllText(ListFile), Json) ?? [];
        }
        catch (JsonException ex)
        {
            log.LogWarning(ex, "The saved OS list couldn't be read");
            return [];
        }
    }

    private void Write(List<SavedOs> list) => AtomicFile.WriteAllText(ListFile, JsonSerializer.Serialize(list, Json));
}
