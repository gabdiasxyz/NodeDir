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

    public void Scan(string extension) => _files = FileNodes.FilterExtension(Files, extension);

    public void GroupRange(int start, int end) => _files = ListNodes.GroupRange(Files, start, end);

    public (IReadOnlyList<string> MissingPaths, IReadOnlyList<string> EmptyPaths) Sort(string property, bool descending)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Sorting by Windows properties requires Windows.");

        var result = WindowsPropertySort.Sort(Files, property, descending);
        var missing = new List<string>();
        var empty = new List<string>();
        foreach (var path in result.MissingPaths)
            (IsEmptyFile(path) ? empty : missing).Add(path);

        _files = result.Paths;
        return (missing, empty);
    }

    private static bool IsEmptyFile(string path)
    {
        try
        {
            return new FileInfo(path).Length == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
