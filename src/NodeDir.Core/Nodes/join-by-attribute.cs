namespace NodeDir.Core;

internal static class JoinByAttributeNode
{
    internal const string Id = "join-by-attribute", Unmatched = "unmatched", Ambiguous = "ambiguous";
    private const string FilesRight = "files-right";
    private static readonly NodeParameter LeftAttribute = new("left-attribute", "LEFT ATTRIBUTE", PortType.String, "Name");
    private static readonly NodeParameter RightAttribute = new("right-attribute", "RIGHT ATTRIBUTE", PortType.String, "Name");
    private static readonly NodeParameter MatchedPathAttribute = new("matched-path-attribute", "MATCHED PATH ATTRIBUTE", PortType.String, "MatchedPath");

    public static NodeDefinition Definition { get; } = new(Id, "Join by Attribute",
        "Match left files to one right file by exact typed attribute values (case-sensitive text) and attach its path. Missing matches and multiple right occurrences have separate outputs.",
        PortType.Files, PortType.Files, [LeftAttribute, RightAttribute, MatchedPathAttribute], Evaluate,
        PrimaryInput: new("files-left", "Files Left", PortType.Files), ExtraInputs: [new(FilesRight, "Files Right", PortType.Files)],
        PrimaryOutput: new("matched", "Matched", PortType.Files),
        ExtraOutputs: [new(Unmatched, "Unmatched", PortType.Files), new(Ambiguous, "Ambiguous", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } left || context.ExtraInputs?.GetValueOrDefault(FilesRight) is not { } right)
            return new([], "Connect file lists to Files Left and Files Right.");

        var leftName = context.Value(LeftAttribute).Trim();
        var rightName = context.Value(RightAttribute).Trim();
        if (leftName.Length == 0 || rightName.Length == 0)
            return new([], "Enter both left and right attribute names.");
        var pathName = FileAttributeValues.ReadName(context, MatchedPathAttribute);
        var rows = context.ReadFileRows();
        var matched = new List<int>();
        var unmatched = new List<int>();
        var ambiguous = new List<int>();
        var paths = new Dictionary<int, IComparable>();
        // Like Group By Attribute, use boxed typed equality, not string conversion or culture-sensitive comparison.
        var realKeys = new Dictionary<IComparable, int>();
        var sampleKeys = new Dictionary<IComparable, int>();
        const int multiple = -1;
        for (var row = 0; row < right.Files.Count; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (right.AttributeAt(rightName, row) is not { } key)
                continue;
            var keys = right.IsPlaceholderAt(row) ? sampleKeys : realKeys;
            // Even repeating the same path creates multiple occurrences; never choose between them.
            if (!keys.TryAdd(key, row))
                keys[key] = multiple;
        }
        foreach (var row in rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var keys = left.IsPlaceholderAt(row) ? sampleKeys : realKeys;
            if (left.AttributeAt(leftName, row) is not { } key || !keys.TryGetValue(key, out var rightRow))
                unmatched.Add(row);
            else if (rightRow == multiple)
                ambiguous.Add(row);
            else
            {
                paths.Add(matched.Count, right.Files[rightRow]);
                matched.Add(row);
            }
        }

        return FileAttributeValues.WithRowAttribute(Select(matched), pathName, paths) with
        {
            Ports = new Dictionary<string, NodeResult> { [Unmatched] = Select(unmatched), [Ambiguous] = Select(ambiguous) }
        };

        NodeResult Select(List<int> selected) => context.SelectionRows(rows, selected, right.Warning);
    }
}
