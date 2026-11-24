namespace NodeDir.Core;

public static class FileNodes
{
    public static bool IsExtension(string value) => value.Length >= 2 && value[0] == '.' && value.LastIndexOf('.') == 0
        && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !value.Any(char.IsWhiteSpace);

    public static IReadOnlyList<string> ListFolder(string folder)
        => Directory.EnumerateFiles(Path.GetFullPath(folder))
            .Order(StringComparer.Ordinal)
            .ToArray();

    public static IReadOnlyList<string> FilterExtension(IEnumerable<string> paths, string extension)
        => paths.Where(path => string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)).ToArray();
}