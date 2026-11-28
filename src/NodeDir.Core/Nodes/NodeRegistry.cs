namespace NodeDir.Core;

public static class NodeRegistry
{
    public static IReadOnlyList<NodeDefinition> All { get; } =
    [GoToNode.Definition, ScanNode.Definition, SortNode.Definition, SelectRangeNode.Definition,
        VariableNode.Definition, CopyNode.Definition, RenameNode.Definition, RunQueueNode.Definition, RemoveNode.Definition,
        InputNode.Definition, OutputNode.Definition, SplitNode.Definition, MergeNode.Definition, ReadPropertyNode.Definition];

    private static readonly Dictionary<string, NodeDefinition> ById = All.ToDictionary(node => node.Id);

    public static NodeDefinition Get(string id) => ById[id];
    public static bool Contains(string id) => ById.ContainsKey(id);
}
