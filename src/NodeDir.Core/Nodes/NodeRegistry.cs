namespace NodeDir.Core;

public static class NodeRegistry
{
    public static IReadOnlyList<NodeDefinition> All { get; } =
    [GoToNode.Definition, ScanNode.Definition, SortNode.Definition, GroupRangeNode.Definition,
        VariableNode.Definition, CopyNode.Definition, RenameNode.Definition, RunQueueNode.Definition, RemoveNode.Definition,
        InputNode.Definition, OutputNode.Definition];

    private static readonly Dictionary<string, NodeDefinition> ById = All.ToDictionary(node => node.Id);
    private static readonly Dictionary<string, NodeDefinition> ByLegacyKind = All.ToDictionary(node => node.LegacyKind, StringComparer.OrdinalIgnoreCase);

    public static NodeDefinition Get(string id) => ById[id];
    public static bool Contains(string id) => ById.ContainsKey(id);
    public static NodeDefinition? FromLegacy(string kind) => ByLegacyKind.GetValueOrDefault(kind);
}
