namespace NodeDir.Core;

public static class NodeRegistry
{
    public static IReadOnlyList<NodeDefinition> All { get; } =
    [GoToNode.Definition, WatchFolderNode.Definition, CompareFoldersNode.Definition, FilterByExtensionNode.Definition, SortNode.Definition, SelectRangeNode.Definition, CountFilesNode.Definition, DistinctFilesNode.Definition,
        VariableNode.Definition, BuildPathNode.Definition, CreateFolderNode.Definition, SelectFilesNode.Definition, WriteTextFileNode.Definition, CopyNode.Definition, ZipNode.Definition, UnzipNode.Definition, RenameNode.Definition, RunQueueNode.Definition, RemoveNode.Definition,
        InputNode.Definition, OutputNode.Definition, SplitNode.Definition, FileSetOperationsNode.Definition, JoinByAttributeNode.Definition, ReadPropertyNode.Definition, ReadTextNode.Definition, EditJsonNode.Definition, ExtractJsonFieldNode.Definition, ValidateJsonNode.Definition, AddNode.Definition, AggregateNode.Definition,
        ReadAttributeNode.Definition, HasAttributeNode.Definition, AttributeToValueNode.Definition, RenameAttributeNode.Definition, SetAttributeNode.Definition, DefaultAttributeNode.Definition, SetPlaceholderAttributeNode.Definition, RemoveAttributeNode.Definition, PlaceholderVisibilityNode.Definition, HashFilesNode.Definition, ConcatNode.Definition,
        ReplaceTextNode.Definition, OpenWithNode.Definition, RunToolNode.Definition, CheckApplicationNode.Definition, ReplaceMatchNode.Definition, RegexReplaceNode.Definition,
        MultiplyNode.Definition, DivideNode.Definition, SubtractNode.Definition, FloorNode.Definition,
        MinNode.Definition, MaxNode.Definition, ModuloNode.Definition, AbsNode.Definition, RegexNode.Definition, ContainsNode.Definition, StartsWithNode.Definition, EndsWithNode.Definition, RegexMatchNode.Definition, FormatStringNode.Definition, BuildStringNode.Definition, TrimStringNode.Definition,
        IsStringNode.Definition, IsNumberNode.Definition, IsBoolNode.Definition,
        AndNode.Definition, OrNode.Definition, NotNode.Definition, AnyTrueNode.Definition, ConvertNode.Definition, CompareNode.Definition, BranchNode.Definition,
        GroupNode.Definition, GroupSetOperationsNode.Definition, SelectGroupNode.Definition, GroupByAttributeNode.Definition, RenameGroupNode.Definition, FlattenGroupsNode.Definition,
        ForEachInNode.Definition, ForEachOutNode.Definition, ForEachMetadataNode.Definition,
        ForLoopInNode.Definition, ForLoopOutNode.Definition, ForLoopMetadataNode.Definition, OnFailureNode.Definition, ThrowMessageNode.Definition, NullNode.Definition];

    private static readonly Dictionary<string, NodeDefinition> ById = All.ToDictionary(node => node.Id);

    public static NodeDefinition Get(string id) => ById[id];
    public static bool Contains(string id) => ById.ContainsKey(id);
    internal static bool TryGet(string id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NodeDefinition? definition) =>
        ById.TryGetValue(id, out definition);
}
