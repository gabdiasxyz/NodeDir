namespace NodeDir.Core;

public sealed class FileWorkflow(string defaultFolder)
{
    private IReadOnlyList<string>? _files;

    public FileWorkflow(string defaultFolder, IReadOnlyList<string> files) : this(defaultFolder)
    {
        _files = files;
    }

    public IReadOnlyList<string> Files => _files ??= FileNodes.ListFolder(defaultFolder);

    public void GoTo(string folder) => _files = FileNodes.ListFolder(folder);

    public void FilterByExtension(string extension) => _files = FileNodes.FilterExtension(Files, extension);

    public void SelectRange(int start, int end) => _files = ListNodes.SelectRange(Files, start, end);

    public (IReadOnlyList<string> MissingPaths, IReadOnlyList<string> EmptyPaths) Sort(string property, bool descending)
    {
        var (paths, missing, empty) = SortNode.Sort(Files, property, descending);
        _files = paths;
        return (missing, empty);
    }
}
