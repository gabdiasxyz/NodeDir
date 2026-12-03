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
        var all = Enumerable.Range(0, input.Files.Count).ToArray();
        var hasRealAttribute = input.HasRealAttribute(attribute);
        var unknown = $"Unknown file attribute: {attribute}. Define it upstream with Read Property or Set Attribute.";
        if (!hasRealAttribute && (!input.HasAttribute(attribute) || !all.Any(input.IsPlaceholderAt)))
            return new([], unknown);

        var byValue = new Dictionary<IComparable, Bucket>();
        var ordered = new List<Bucket>();
        Bucket? missing = null;
        var samples = new List<int>();
        var skippedReal = false;
        // Assign group names in Run order before adding any sample-only groups.
        foreach (var row in all)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (input.IsPlaceholderAt(row))
                samples.Add(row);
            else if (hasRealAttribute)
                GetBucket(row).RealRows.Add(row);
            else // A placeholder declaration cannot create a Missing group for real files.
                skippedReal = true;
        }
        foreach (var row in samples)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            (GetBucket(row).SampleRows ??= []).Add(row);
        }

        return new([], Warning: skippedReal ? $"{unknown} Real files were not grouped." : null)
        {
            Groups = ordered.Select(group => new FileGroup(group.Name, context.SelectionRows(all,
                group.SampleRows is { } sampleRows ? [.. sampleRows, .. group.RealRows] : group.RealRows))
                { Epoch = context.FileSelectionEpoch }).ToArray()
        };

        Bucket GetBucket(int row)
        {
            if (input.AttributeAt(attribute, row) is not { } value)
            {
                if (missing is null)
                    ordered.Add(missing = new("Missing"));
                return missing;
            }
            if (!byValue.TryGetValue(value, out var bucket))
            {
                bucket = new($"{attribute}_{byValue.Count.ToString(CultureInfo.InvariantCulture)}");
                ordered.Add(bucket);
                byValue.Add(value, bucket);
            }
            return bucket;
        }
    }

    private sealed class Bucket(string name)
    {
        public string Name { get; } = name;
        public List<int> RealRows { get; } = [];
        public List<int>? SampleRows { get; set; }
    }
}