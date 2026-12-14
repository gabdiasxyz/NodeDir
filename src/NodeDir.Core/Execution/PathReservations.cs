namespace NodeDir.Core;

public sealed class PathReservations(FileEntryKeys? pathKeys = null)
{
    private readonly FileEntryKeys _pathKeys = pathKeys ?? new();
    private Dictionary<string, FileAttributes?> _files = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, FileAttributes?> _caseOnlyAttributes = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _folders = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _vacated = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _contentChanges = new(StringComparer.OrdinalIgnoreCase);

    // Publish the batch only after all its reservations succeeded in a private snapshot.
    internal void UseSnapshot(PathReservations snapshot) => (_files, _caseOnlyAttributes, _folders, _vacated, _contentChanges) =
        (snapshot._files, snapshot._caseOnlyAttributes, snapshot._folders, snapshot._vacated, snapshot._contentChanges);

    internal PathReservations Snapshot()
    {
        var copy = new PathReservations(_pathKeys);
        foreach (var (path, attributes) in _files)
            copy._files.Add(path, attributes);
        foreach (var (path, attributes) in _caseOnlyAttributes)
            copy._caseOnlyAttributes.Add(path, attributes);
        copy._folders.UnionWith(_folders);
        copy._vacated.UnionWith(_vacated);
        copy._contentChanges.UnionWith(_contentChanges);
        return copy;
    }

    internal bool ContainsResolvedFile(string path) => _files.ContainsKey(path);
    internal bool HasPlannedContentChange(string path) => _contentChanges.Contains(path);
    internal bool HasPlannedContentChangeForPath(string path) =>
        _contentChanges.Count > 0 && HasPlannedContentChange(_pathKeys.GetKey(path));
    internal void MarkContentChange(string path) => _contentChanges.Add(path);
    internal bool HasPlannedFolders => _folders.Count > 0;
    internal bool IsPlannedFolder(string path) => _folders.Contains(path);

    internal bool PlanFolder(string folderKey)
    {
        for (var current = folderKey; current is not null; current = Path.GetDirectoryName(current))
        {
            var attributes = IsResolvedVacated(current) ? null : FileSafety.ReadAttributes(current);
            if (ContainsResolvedFile(current) || (attributes is { } present && !present.HasFlag(FileAttributes.Directory)))
                throw new IOException($"A file occupies the destination folder path: {current}");
            if (IsPlannedFolder(current) || attributes is not null)
            {
                if (current == folderKey)
                    return false;
                break;
            }
        }
        ReserveFolders(folderKey);
        return true;
    }
    internal FileAttributes? GetPlannedAttributes(string key) =>
        _files.TryGetValue(key, out var attributes) ? attributes : _caseOnlyAttributes.GetValueOrDefault(key);

    // Keep metadata for wired consumers, without marking a real entry as a pending creation.
    internal void RecordCaseOnlyRename(string key, FileAttributes? attributes)
    {
        if (!_files.ContainsKey(key))
            _caseOnlyAttributes[key] = attributes;
    }
    internal bool IsResolvedVacated(string path) => _vacated.Contains(path);
    internal bool IsVacated(string path) => _vacated.Count > 0 && _vacated.Contains(_pathKeys.GetKey(path));
    internal void Vacate(string file)
    {
        var key = Path.Combine(FileEntryKeys.GetPreviewFolderKey(Path.GetDirectoryName(file)!), Path.GetFileName(file));
        VacateResolvedFile(key);
    }

    // For callers that have already verified the ordinary local path and its spelling.
    internal void VacateResolvedFile(string key)
    {
        _files.Remove(key);
        _caseOnlyAttributes.Remove(key);
        _contentChanges.Remove(key);
        _vacated.Add(key);
    }

    internal bool TryReserveUnoccupied(string file, string folder, string? verifiedFolderKey = null,
        FileAttributes? attributes = null, bool allowLiteralTildes = false, Action? beforeReserve = null)
    {
        var name = Path.GetFileName(file);
        var hasTilde = OperatingSystem.IsWindows() && name.Contains('~');
        if (name.Length == 0 || !FileSafety.IsValidFilename(name) || (hasTilde && !allowLiteralTildes))
            throw new PreviewDeferredException(FileEntryKeys.UnverifiedDestination);
        var folderKey = verifiedFolderKey ?? FileEntryKeys.GetPreviewFolderKey(folder);
        var key = Path.Combine(folderKey, name);
        if (_folders.Contains(key) || _files.ContainsKey(key))
            return false;
        var vacated = _vacated.Contains(key);
        var existing = hasTilde ? FileEntryKeys.ReadLiteralFileAttributes(key) : vacated ? null : FileSafety.ReadAttributes(key);
        if (!vacated && existing is not null)
            return false;
        beforeReserve?.Invoke();
        _files.Add(key, attributes);
        _vacated.Remove(key);
        ReserveFolders(folderKey);
        return true;
    }

    private void ReserveFolders(string folderKey)
    {
        for (var current = folderKey; current is not null && _folders.Add(current);
            current = Path.GetDirectoryName(current)) { }
    }
}
