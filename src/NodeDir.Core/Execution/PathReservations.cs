namespace NodeDir.Core;

public sealed class PathReservations(FileEntryKeys? pathKeys = null)
{
    private readonly FileEntryKeys _pathKeys = pathKeys ?? new();
    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _vacated = new(StringComparer.OrdinalIgnoreCase);

    internal bool ContainsResolvedFile(string path) => _files.Contains(path);
    internal bool IsResolvedVacated(string path) => _vacated.Contains(path);
    internal bool IsVacated(string path) => _vacated.Count > 0 && _vacated.Contains(_pathKeys.GetKey(path));
    internal void Vacate(string file)
    {
        var key = Path.Combine(FileEntryKeys.GetPreviewFolderKey(Path.GetDirectoryName(file)!), Path.GetFileName(file));
        _files.Remove(key);
        _vacated.Add(key);
    }

    internal bool TryReserveUnoccupied(string file, string folder, string? verifiedFolderKey = null)
    {
        var name = Path.GetFileName(file);
        if (name.Length == 0 || !FileSafety.IsValidFilename(name) || (OperatingSystem.IsWindows() && name.Contains('~')))
            throw new PreviewDeferredException(FileEntryKeys.UnverifiedDestination);
        var folderKey = verifiedFolderKey ?? FileEntryKeys.GetPreviewFolderKey(folder);
        var key = Path.Combine(folderKey, name);
        if (_folders.Contains(key) || _files.Contains(key) ||
            (!_vacated.Contains(key) && FileSafety.ReadAttributes(key) is not null))
            return false;
        _files.Add(key);
        _vacated.Remove(key);
        for (var current = folderKey; current is not null && _folders.Add(current);
            current = Path.GetDirectoryName(current)) { }
        return true;
    }
}
