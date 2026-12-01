namespace NodeDir.Desktop;

internal sealed record PaletteFolder(string Name, IReadOnlyList<NodeDefinition> Nodes)
{
    public string Id => "palette-folder";
}

internal sealed class PaletteBack
{
    public string Name => "Back to folders";
    public string Id => "palette-back";
}

internal static class NodePaletteCatalog
{
    public static IReadOnlyList<NodeDefinition> Nodes { get; } =
        [..NodeRegistry.All, SubnetTemplate.MovePaletteEntry, SubnetTemplate.HasFilesPaletteEntry];

    private static readonly Dictionary<string, NodeDefinition> ById = Nodes.ToDictionary(node => node.Id);

    public static IReadOnlyList<PaletteFolder> Folders { get; } =
    [
        Folder("Files", "goto", "scan", "sort", "select-range", "count-files", "distinct-files", "file-set-operations"),
        Folder("File Operations", "create-folder", "copy", "rename", "remove", SubnetTemplate.MovePaletteId),
        Folder("File Groups", "group", "select-group", "group-by-attribute", "rename-group", "group-set-operations"),
        Folder("Attributes", "read-property", "read-attribute", "set-attribute", "remove-attribute"),
        Folder("Logic", "add", "subtract", "multiply", "divide", "modulo", "min", "max", "abs", "floor", "aggregate"),
        Folder("Conditional", "compare", "split", "branch", "is-string", "is-number", "is-bool", "and", "or", "not", SubnetTemplate.HasFilesPaletteId),
        Folder("String", "concat", "regex", "format-string", "trim-string"),
        Folder("Utilities", "variable", "convert", "run-queue"),
        Folder("Subnet", GraphPorts.Input, GraphPorts.Output),
    ];

    private static PaletteFolder Folder(string name, params string[] ids) => new(name, ids.Select(id => ById[id]).ToArray());
}
