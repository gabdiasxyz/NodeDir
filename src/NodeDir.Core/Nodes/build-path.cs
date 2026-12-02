namespace NodeDir.Core;

internal static class BuildPathNode
{
    public static NodeDefinition Definition { get; } = new("build-path", "Build Path",
        "Join a base folder and a relative path without touching the filesystem", null, PortType.String,
        [new("base", "BASE FOLDER", PortType.String, "", IsFolder: true),
            new("relative", "RELATIVE PATH", PortType.String, "")], Evaluate, PrimaryOutput: new("value", "Path", PortType.String))
    { PrimaryOutputIsAbsolutePath = true };

    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private static NodeResult Evaluate(NodeContext context)
    {
        var value = FileEntryKeys.TrimFolderOperand(context.Value("base"));
        if (value.Length == 0)
            return new([], "Enter a base folder.");
        var root = Path.GetPathRoot(value) ?? "";
        if ((OperatingSystem.IsWindows() && (value.StartsWith(@"\??\", StringComparison.Ordinal) ||
                (root.Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal) &&
                    (Components(root) is not [var server, var share] || !ValidName(server) || !ValidName(share))))) ||
            Components(value[root.Length..]).Any(part => part is not ("." or "..") && !ValidName(part)))
            return new([], "Enter an ordinary base folder path.");

        var suffix = context.Value("relative");
        if (Path.IsPathRooted(suffix))
            return new([], "The relative path must not be rooted.");
        var names = new List<string>();
        foreach (var name in Components(suffix))
        {
            if (name == ".")
                continue;
            if (name == "..")
            {
                if (names.Count == 0)
                    return new([], "The relative path cannot escape the base folder.");
                names.RemoveAt(names.Count - 1);
            }
            else if (!ValidName(name))
                return new([], $"Invalid path component: {name}");
            else
                names.Add(name);
        }

        var folder = ProjectPaths.LexicalPath(value, context.PathBase, Path.GetFullPath);
        return new([], Scalar: Path.Combine([Path.TrimEndingDirectorySeparator(folder), .. names]));
    }

    private static string[] Components(string path) => path.Split(Separators, StringSplitOptions.RemoveEmptyEntries);

    private static bool ValidName(string name) => FileSafety.IsValidFilename(name) &&
        (!OperatingSystem.IsWindows() || name.Length <= 255);
}