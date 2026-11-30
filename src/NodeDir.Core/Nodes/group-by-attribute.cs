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
        if (input.Attributes?.GetValueOrDefault(attribute) is not { } values)
            return new([], $"Unknown file attribute: {attribute}. Define it upstream with Read Property or Set Attribute.");

        var byValue = new Dictionary<IComparable, List<string>>();
        var ordered = new List<(string Name, List<string> Files)>();
        List<string>? missing = null;
        foreach (var file in input.Files)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (values.GetValueOrDefault(file) is not { } value)
            {
                if (missing is null)
                    ordered.Add(("Missing", missing = []));
                missing.Add(file);
                continue;
            }
            if (!byValue.TryGetValue(value, out var files))
            {
                ordered.Add(($"{attribute}_{byValue.Count.ToString(CultureInfo.InvariantCulture)}", files = []));
                byValue.Add(value, files);
            }
            files.Add(file);
        }
        return new([]) { Groups = ordered.Select(group => GroupNode.Snapshot(context, group.Name, group.Files)).ToArray() };
    }
}