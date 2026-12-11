namespace NodeDir.Core;

internal static class DefaultAttributeNode
{
    private const string Fallback = "value";

    public static NodeDefinition Definition { get; } = new("default-attribute", "Default Attribute",
        "Fill only missing attributes with a typed fallback", PortType.Files, PortType.Files,
        [FileAttributeValues.NameParameter, FileAttributeValues.TypeParameter,
            new(Fallback, "FALLBACK", PortType.String, "", TypeSelector: FileAttributeValues.TypeId, Multiline: true)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is null)
            return new([], "Connect a file list to Default Attribute.");
        var name = FileAttributeValues.ReadName(context);
        var type = context.SelectedType(FileAttributeValues.TypeId);
        var fallback = context.HasAttributeReferences(Fallback) ? null : TypedValue.Parse(context.Value(Fallback), type);
        var rows = context.ReadFileRows();
        var result = context.SelectionRows(rows, rows);
        var numbers = context.HasSequence(Fallback) ? context.SequenceNumbers(result) : null;
        var attributes = result.RowAttributes;
        Dictionary<int, IComparable>? values = null;
        var incompatibleSample = false;
        for (var row = 0; row < result.Files.Count; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var sample = result.IsPlaceholderAt(row);
            if (result.AttributeAt(name, row) is { } present)
            {
                if (FileAttributeValues.IsCompatible(present, type))
                    continue;
                if (!sample)
                    return new([], $"Attribute '{name}' on '{Path.GetFileName(result.Files[row])}' is not {type}. Default Attribute does not replace existing values.");
                incompatibleSample = true;
                continue;
            }

            // A path can occur more than once, with a value on only some occurrences.
            attributes ??= new();
            if (values is null && !attributes.TryGetValue(name, out values))
                attributes.Add(name, values = [], syntheticOnly: sample);
            values.Add(row, numbers is null ? fallback! : TypedValue.Parse(context.Value(Fallback, numbers[row], new(result, row)), type));
            if (!sample)
                attributes.DeclareReal(name);
        }
        var warning = incompatibleSample
            ? $"Some placeholder values for '{name}' are not {type} and were left unchanged."
            : null;
        return result with
        {
            RowAttributes = attributes,
            Warning = warning is null ? result.Warning : string.Join("\n", new[] { result.Warning, warning }.OfType<string>())
        };
    }
}
