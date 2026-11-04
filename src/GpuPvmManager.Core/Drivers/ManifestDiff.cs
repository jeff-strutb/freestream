namespace GpuPvmManager.Core.Drivers;

/// <summary>
/// Difference between the previous manifest and the new driver file set. Only items the app itself
/// copied (listed in the previous manifest) are ever deleted. Comparison is case-insensitive.
/// </summary>
public sealed record ManifestDiff(
    IReadOnlyList<string> AddedRepoFolders,
    IReadOnlyList<string> RemovedRepoFolders,
    IReadOnlyList<string> UnchangedRepoFolders,
    IReadOnlyList<string> AddedLooseFiles,
    IReadOnlyList<string> RemovedLooseFiles,
    IReadOnlyList<string> UnchangedLooseFiles)
{
    public static ManifestDiff Compute(DriverManifest? previous, IEnumerable<string> newRepoFolders, IEnumerable<string> newLooseFiles)
    {
        var (addR, remR, sameR) = Split(previous?.RepoFolders ?? [], newRepoFolders);
        var (addL, remL, sameL) = Split(previous?.LooseFiles ?? [], newLooseFiles);
        return new ManifestDiff(addR, remR, sameR, addL, remL, sameL);
    }

    private static (List<string> added, List<string> removed, List<string> unchanged) Split(
        IEnumerable<string> oldItems, IEnumerable<string> newItems)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        var oldSet = new HashSet<string>(oldItems, cmp);
        var newList = newItems.Distinct(cmp).ToList();
        var newSet = new HashSet<string>(newList, cmp);

        var added = newList.Where(n => !oldSet.Contains(n)).ToList();
        var unchanged = newList.Where(oldSet.Contains).ToList();
        var removed = oldItems.Distinct(cmp).Where(o => !newSet.Contains(o)).ToList();
        return (added, removed, unchanged);
    }
}
