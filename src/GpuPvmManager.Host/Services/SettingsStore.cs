using System.Text.Json;
using GpuPvmManager.Core.Settings;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>%ProgramData%\GpuPvmManager\settings.json, written atomically.</summary>
public sealed class SettingsStore(AppPaths paths, ILogger<SettingsStore> log)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly Lock _gate = new();
    private AppSettings? _current;

    public event EventHandler<AppSettings>? Changed;

    public AppSettings Current
    {
        get
        {
            lock (_gate) return _current ??= Load();
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            AtomicFile.WriteAllText(paths.SettingsFile, JsonSerializer.Serialize(settings, Options));
            _current = settings;
        }
        Changed?.Invoke(this, settings);
    }

    public void Update(Func<AppSettings, AppSettings> change) => Save(change(Current));

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(paths.SettingsFile))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(paths.SettingsFile), Options) ?? new AppSettings();
        }
        catch (JsonException ex)
        {
            log.LogError(ex, "settings.json is invalid; using defaults");
        }
        return new AppSettings();
    }
}

internal static class AtomicFile
{
    public static void WriteAllText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
        if (File.Exists(path))
            File.Replace(tmp, path, destinationBackupFileName: null);
        else
            File.Move(tmp, path);
    }
}
