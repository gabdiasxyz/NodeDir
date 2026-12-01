namespace NodeDir.Core;

internal static class SetAttributeNode
{
    private const string ValueId = "value";
    public static NodeDefinition Definition { get; } = new("set-attribute", "Set Attribute", "Attach a typed value to each selected file",
        PortType.Files, PortType.Files, [FileAttributeValues.NameParameter, FileAttributeValues.TypeParameter,
            ValueOperation.Operand(ValueId, "VALUE", PortType.String) with { TypeSelector = FileAttributeValues.TypeId }], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Set Attribute.");
        var name = FileAttributeValues.ReadName(context);
        var files = context.ReadFiles();
        var values = new Dictionary<string, IComparable>(StringComparer.OrdinalIgnoreCase);
        if (context.ReadSeries(ValueId) is { } series)
        {
            var expected = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var indexed = new Dictionary<string, IComparable?>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in series.Rows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (!expected.Contains(row.SourcePath))
                    return new([], $"No selected file matches the value from '{Path.GetFileName(row.SourcePath)}'.");
                if (context.IsCurrentAtEpoch?.Invoke(row.SourcePath, series.SourceEpoch) == false)
                    return new([], $"The value's source file '{Path.GetFileName(row.SourcePath)}' is no longer current. Read the values again from the selected files.");
                if (!indexed.TryAdd(row.SourcePath, row.Value) && !Equals(indexed[row.SourcePath], row.Value))
                    return new([], $"Conflicting values for '{Path.GetFileName(row.SourcePath)}'.");
            }
            if (indexed.Count != expected.Count)
                return new([], "Some selected files have no corresponding value row.");
            foreach (var (path, value) in indexed)
                if (value is not null)
                    values.Add(path, value);
        }
        else
        {
            var value = context.ReadValue(ValueId);
            foreach (var file in files)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                values[file] = value;
            }
        }
        var attributes = FileAttributeValues.Copy(input);
        attributes.Remove(name); // Preserve the most recently assigned spelling of the attribute name.
        attributes.Add(name, values);
        var result = context.Selection(files, files);
        return result with { Attributes = attributes, RowAttributes = result.RowAttributes?.Without(name) };
    }
}
