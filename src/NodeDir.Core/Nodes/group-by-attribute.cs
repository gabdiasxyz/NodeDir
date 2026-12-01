using System.Globalization;

namespace NodeDir.Core;

internal static class GroupByAttributeNode
{
    public static NodeDefinition Definition { get; } = new("group-by-attribute", "Group By Attribute",
        "Group by the exact typed values of an upstream file attribute; absent values go to Missing",
        PortType.Files, PortType.FileGroups, [FileAttributeValues.NameParameter with { Label = "KEY" }], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Group By Attribute.");
        var attribute = FileAttributeValues.ReadName(context);
        if (!input.HasAttribute(attribute))
            return new([], $"Unknown file attribute: {attribute}. Define it upstream with Read Property or Set Attribute.");

        var all = Enumerable.Range(0, input.Files.Count).ToArray();
        var byValue = new Dictionary<IComparable, List<int>>();
        var ordered = new List<(string Name, List<int> Rows)>();
        List<int>? missing = null;
        for (var row = 0; row < input.Files.Count; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (input.AttributeAt(attribute, row) is not { } value)
            {
                if (missing is null)
                    ordered.Add(("Missing", missing = []));
                missing.Add(row);
                continue;
            }
            if (!byValue.TryGetValue(value, out var files))
            {
                ordered.Add(($"{attribute}_{byValue.Count.ToString(CultureInfo.InvariantCulture)}", files = []));
                byValue.Add(value, files);
            }
            files.Add(row);
        }
        return new([]) { Groups = ordered.Select(group => new FileGroup(group.Name, context.SelectionRows(all, group.Rows)) { Epoch = context.FileSelectionEpoch }).ToArray() };
    }
}