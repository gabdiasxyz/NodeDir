namespace NodeDir.Core;

internal static class RemoveAttributeNode
{
    public static NodeDefinition Definition { get; } = new("remove-attribute", "Remove Attribute", "Remove a value from the selected files",
        PortType.Files, PortType.Files, [FileAttributeValues.NameParameter], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Remove Attribute.");
        var rows = context.ReadFileRows();
        var result = context.SelectionRows(rows, rows);
        var attributes = FileAttributeValues.Copy(result);
        if (!context.HasAttributeReferences(FileAttributeValues.NameId))
        {
            var name = FileAttributeValues.ReadName(context);
            attributes.Remove(name);
            return result with { Attributes = attributes, RowAttributes = result.RowAttributes?.Without(name) };
        }

        var numbers = context.SequenceNumbers(input, rows);
        var removals = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Length; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var name = FileAttributeValues.ReadName(context, number: numbers[i], row: new(input, rows[i], context.FileSelectionEpoch));
            if (!result.HasAttribute(name)) continue;
            if (!removals.TryGetValue(name, out var selected)) removals.Add(name, selected = []);
            selected.Add(i);
        }

        var remaining = result.RowAttributes;
        foreach (var (name, selected) in removals)
        {
            if (selected.Count == rows.Length)
            {
                attributes.Remove(name);
                remaining?.Remove(name);
                continue;
            }
            // A path-level value could otherwise reappear as a fallback on a removed occurrence.
            // Keep survivors only, without changing the source selection or other attributes.
            var real = result.HasRealAttribute(name);
            if (attributes.Remove(name))
            {
                var kept = new Dictionary<int, IComparable>();
                for (var i = 0; i < rows.Length; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (!selected.Contains(i) && result.AttributeAt(name, i) is { } value) kept.Add(i, value);
                }
                (remaining ??= new()).Remove(name);
                if (kept.Count > 0) remaining.Add(name, kept, syntheticOnly: !real);
            }
            else if (remaining?.GetValueOrDefault(name) is { } values)
            {
                foreach (var row in selected) values.Remove(row);
                if (values.Count == 0) remaining.Remove(name);
            }
        }
        return result with { Attributes = attributes, RowAttributes = remaining };
    }
}
