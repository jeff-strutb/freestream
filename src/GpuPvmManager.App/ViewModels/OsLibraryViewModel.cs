using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;
using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Host.Services;
using System.IO;
using System.Windows.Threading;

namespace GpuPvmManager.App.ViewModels;

/// <summary>One OS: saved on this machine, or available to download.</summary>
public sealed partial class OsRow(string name) : ObservableObject
{
    public string Name { get; } = name;
    public DistroImage? Image { get; init; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Detail), nameof(CanDownload), nameof(CanRemove), nameof(InstallText))] private SavedOs? _saved;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanDownload))] private bool _isDownloading;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _status = "";

    public string Detail => Saved is { } s
        ? $"{s.Kind} · {(s.Added ? s.Path : "Saved on this machine")} · {Size(s.Path)}"
        : "Not downloaded";
    public string InstallText => Saved is { Install: OsInstall.Manual } s
        ? $"Manual install. {s.Reason}"
        : "Installs automatically with no prompts";
    public bool CanDownload => Image is not null && Saved is null && !IsDownloading;
    public bool CanRemove => Saved is not null;

    private static string Size(string path) =>
        File.Exists(path) ? (new FileInfo(path).Length / (double)(1UL << 30)).ToString("0.0", CultureInfo.CurrentCulture) + " GB" : "Missing";
}

/// <summary>Available OS's: every ISO saved on this machine, and the ones the app can download.</summary>
public partial class OsLibraryViewModel(OsLibraryService library, LinuxDeployService linux, DialogService dialogs) : ObservableObject
{
    private Dispatcher _ui = Dispatcher.CurrentDispatcher;

    public ObservableCollection<OsRow> Items { get; } = [];
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private ErrorInfo? _error;

    public async Task LoadAsync()
    {
        _ui = Dispatcher.CurrentDispatcher;
        IsLoading = true;
        Error = null;
        var downloading = Items.Where(i => i.IsDownloading).ToList();
        try
        {
            var catalog = await linux.GetCatalogAsync();
            var saved = library.All();
            Items.Clear();
            foreach (var d in downloading) Items.Add(d);
            foreach (var image in catalog.Where(c => downloading.All(d => d.Image?.Id != c.Id)))
                Items.Add(new OsRow(image.Name) { Image = image, Saved = saved.FirstOrDefault(s => s.Id == image.Id) });
            foreach (var s in saved.Where(s => catalog.All(c => c.Id != s.Id)))
                Items.Add(new OsRow(s.Name) { Saved = s });
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        if (await dialogs.PickFileAsync("Disk image", ".iso") is not { } path) return;
        try
        {
            await library.AddAsync(path);
            await LoadAsync();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            Error = ErrorInfo.From(ex);
        }
    }

    [RelayCommand]
    private async Task DownloadAsync(OsRow row)
    {
        if (row.Image is not { } image) return;
        row.IsDownloading = true;
        row.Status = "Starting";
        Error = null;
        try
        {
            var progress = Ui.Progress<Core.Scripting.ScriptProgress>(_ui, p =>
            {
                row.Percent = p.Percent;
                row.Status = p.Text;
            });
            row.Saved = await library.EnsureAsync(image, progress, default);
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            row.IsDownloading = false;
            row.Status = "";
        }
    }

    [RelayCommand]
    private async Task RemoveAsync(OsRow row)
    {
        if (row.Saved is not { } os) return;
        var title = os.Added ? $"Remove {row.Name} from this list?" : $"Delete {row.Name}?";
        var detail = os.Added ? "The ISO file itself stays where it is." : "The ISO is deleted from this machine. You can download it again later.";
        if (!await dialogs.ConfirmAsync(title, detail, os.Added ? "Remove" : "Delete", destructive: !os.Added)) return;
        library.Remove(os);
        await LoadAsync();
    }
}
