namespace NodeDir.Core;

public static class FileNodes
{
    public static bool IsExtension(string value) => FilterByExtensionNode.IsExtension(value);
    public static IReadOnlyList<string> ListFolder(string folder) => GoToNode.ListFolder(folder);
    public static IReadOnlyList<string> FilterExtension(IEnumerable<string> paths, string extension) => FilterByExtensionNode.FilterExtension(paths, extension);
}
