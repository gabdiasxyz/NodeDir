namespace NodeDir.Core;

internal static class FileSelectionPaths
{
    // Use the occurrence's authored root, not a canonicalized target or common ancestor.
    internal static bool TryRelativePath(string? root, string path, out string relative)
    {
        relative = "";
        if (root is null || !Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(path))
            return false;
        relative = ProjectPaths.LexicalPath(root, path, Path.GetRelativePath);
        return relative.Length > 0 && !Path.IsPathRooted(relative) &&
            relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).All(part => part is not ("" or "." or ".."));
    }

    internal static bool IsSameOrWithin(string root, string path) =>
        TryRelativePath(root, path, out var relative) || relative == ".";
}