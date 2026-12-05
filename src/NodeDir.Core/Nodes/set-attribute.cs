namespace NodeDir.Core;

internal static class SetAttributeNode
{
    private const string ValueId = "value";
    internal static IReadOnlyList<NodeParameter> Parameters { get; } = [FileAttributeValues.NameParameter, FileAttributeValues.TypeParameter,
        ValueOperation.Operand(ValueId, "VALUE", PortType.String) with { TypeSelector = FileAttributeValues.TypeId, Multiline = true }];
    internal static IReadOnlySet<string> FileRowTemplates { get; } = new HashSet<string> { ValueId };

    public static NodeDefinition Definition { get; } = new("set-attribute", "Set Attribute", "Attach a typed value to each selected file",
        PortType.Files, PortType.Files, Parameters, context => Evaluate(context, samplesOnly: false))
    { FileRowTemplates = FileRowTemplates };

    internal static NodeResult Evaluate(NodeContext context, bool samplesOnly)
    {
        if (context.Input is not { } input)
            return new([], $"Connect a file list to {(samplesOnly ? "Set Placeholder Attribute" : "Set Attribute")}.");
        var current = context.ReadFileRows();
        var result = context.SelectionRows(current, current);
        if (samplesOnly && (context.Preview is null || !current.Any(input.IsPlaceholderAt)))
            return result;

        var name = FileAttributeValues.ReadName(context);
        var targets = Enumerable.Range(0, result.Files.Count).Where(row => !samplesOnly || result.IsPlaceholderAt(row)).ToArray();
        var series = context.ReadSeries(ValueId);
        var indexed = series is null ? null : IndexSeries(context, result, targets, series, samplesOnly);
        var hasRowTemplate = context.RowTemplates.ContainsKey(ValueId);
        var numbers = series is null && (hasRowTemplate || context.HasSequence(ValueId)) ? context.SequenceNumbers(result) : null;
        var scalar = series is null && !hasRowTemplate ? context.ReadValue(ValueId) : null;
        var attributes = FileAttributeValues.Copy(input);
        attributes.Remove(name);
        var rowAttributes = result.RowAttributes?.Without(name);
        if (result.Placeholders is null && numbers is null)
        {
            var byPath = new Dictionary<string, IComparable>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in targets)
                if (Value(row) is { } value)
                    byPath[result.Files[row]] = value;
            attributes.Add(name, byPath);
        }
        else
        {
            var byRow = new Dictionary<int, IComparable>();
            for (var row = 0; row < result.Files.Count; row++)
            {
                var value = samplesOnly && !result.IsPlaceholderAt(row) ? result.AttributeAt(name, row) : Value(row);
                if (value is not null)
                    byRow.Add(row, value);
            }
            rowAttributes ??= new();
            rowAttributes.Add(name, byRow, syntheticOnly: samplesOnly && !result.HasRealAttribute(name));
        }
        return result with { Attributes = attributes, RowAttributes = rowAttributes };

        IComparable? Value(int row)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (hasRowTemplate)
                return context.ValueAt(ValueId, result, row, numbers![row]) is { } bound
                    ? TypedValue.Parse(bound, context.ValueTypes[ValueId]) : null;
            return numbers is not null ? context.ReadValue(ValueId, numbers[row])
                : indexed is null ? scalar : indexed.GetValueOrDefault(row);
        }
    }

    private static Dictionary<int, IComparable?> IndexSeries(NodeContext context, NodeResult input, int[] targets, ValueSeries series, bool samplesOnly)
    {
        var realPaths = targets.Where(row => !input.IsPlaceholderAt(row)).GroupBy(row => input.Files[row], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(row => input.FileEpochAt(row, context.FileSelectionEpoch)), StringComparer.OrdinalIgnoreCase);
        var samplePaths = targets.Where(input.IsPlaceholderAt).ToDictionary(row => input.PlaceholderAt(row)!.Occurrence, row => input.Files[row]);
        var realValues = new Dictionary<string, IComparable?>(StringComparer.OrdinalIgnoreCase);
        var sampleValues = new Dictionary<object, IComparable?>();
        foreach (var row in series.Rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var file = Path.GetFileName(row.SourcePath);
            if (row.IsPlaceholder)
            {
                if (row.PlaceholderOccurrence is not { } occurrence || !samplePaths.TryGetValue(occurrence, out var path) ||
                    !StringComparer.OrdinalIgnoreCase.Equals(path, row.SourcePath))
                    throw new FormatException($"No selected placeholder occurrence matches the value from '{file}'.");
                if (!sampleValues.TryAdd(occurrence, row.Value))
                    throw new FormatException($"Duplicate value row for placeholder '{file}'.");
                continue;
            }
            if (samplesOnly)
                continue;
            if (!realPaths.TryGetValue(row.SourcePath, out var selectionEpoch))
                throw new FormatException($"No selected file matches the value from '{file}'.");
            if (!context.IsCurrentAssociation(row.SourcePath, row.FileEpoch ?? series.SourceEpoch, selectionEpoch))
                throw new FormatException($"The value's source file '{file}' is no longer current. Read the values again from the selected files.");
            if (!realValues.TryAdd(row.SourcePath, row.Value) && !Equals(realValues[row.SourcePath], row.Value))
                throw new FormatException($"Conflicting values for '{file}'.");
        }
        if (realValues.Count != realPaths.Count || sampleValues.Count != samplePaths.Count)
            throw new FormatException("Some selected files have no corresponding value row.");
        return targets.ToDictionary(row => row, row => input.PlaceholderAt(row) is { } sample
            ? sampleValues[sample.Occurrence] : realValues[input.Files[row]]);
    }
}
