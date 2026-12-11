namespace NodeDir.Core;

internal static class SplitNode
{
    public const string Id = "split", Expression = "value", Condition = "condition", Matched = "matched", Unmatched = "unmatched";

    public static NodeDefinition Definition { get; } = new(Id, "Split", "Partition files by connected Booleans or an NCalc condition, e.g. [System.FileExtension] = '.txt'",
        PortType.Files, PortType.Files, [new(Expression, "CONDITION", PortType.String, "", Connectable: false)], Evaluate,
        ExtraInputs: [new(Condition, "Boolean", PortType.Boolean)],
        PrimaryOutput: new(Matched, "Matched", PortType.Files), ExtraOutputs: [new(Unmatched, "Unmatched", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Split.");
        if (context.ExtraInputs?.GetValueOrDefault(Condition) is { } condition)
            return EvaluateBoolean(context, input, condition);
        var expression = NativeExpression.Parse(context.Value(Expression), context.CancellationToken);
        var properties = expression.Names.Select(name => (Name: name, Real: input.HasRealAttribute(name),
            Intrinsic: PlaceholderFile.SupportsPathProperty(name))).ToArray();
        var rows = context.ReadFileRows();
        var hasSamples = rows.Any(input.IsPlaceholderAt);
        foreach (var property in properties)
            if (!property.Real && (!hasSamples || (!property.Intrinsic && !input.HasAttribute(property.Name))))
                return new([], Unknown(property.Name));

        var matched = new List<int>();
        var unmatched = new List<int>();
        var missing = new HashSet<string>(StringComparer.Ordinal);
        string? unknownForReal = null;
        var invalidSample = false;
        var values = new Dictionary<string, IComparable>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var sample = input.IsPlaceholderAt(row);
            var source = new ExpressionRow(input, row);
            values.Clear();
            var missingRow = false;
            var undeclaredRow = false;
            foreach (var property in properties)
            {
                if (!sample && !property.Real)
                {
                    // An undeclared attribute on Run exposes neither port, not even Unmatched.
                    unknownForReal ??= Unknown(property.Name);
                    undeclaredRow = true;
                    break;
                }
                var actual = source.Attribute(property.Name);
                if (sample && actual is null && property.Intrinsic)
                    actual = PlaceholderFile.PathProperty(input.Files[row], property.Name);
                if (actual is null)
                {
                    missing.Add(property.Name);
                    missingRow = true;
                }
                else values.Add(property.Name, actual);
            }
            if (undeclaredRow) continue;
            if (missingRow)
            {
                unmatched.Add(row);
                continue;
            }
            try
            {
                (expression.EvaluateBoolean(name => values[name], context.CancellationToken) ? matched : unmatched).Add(row);
            }
            catch (FormatException) when (sample) { invalidSample = true; }
            catch (FormatException error) { return new([], $"'{Path.GetFileName(input.Files[row])}': {error.Message}"); }
        }

        var warning = missing.Count == 0 ? null : $"Files missing '{string.Join("', '", missing)}' were sent to Unmatched.";
        var unknownWarning = unknownForReal is null ? null : $"{unknownForReal} Real files were not routed.";
        var sampleWarning = invalidSample ? "Some placeholder values could not be compared and were not routed." : null;
        return Partition(context, rows, matched, unmatched, warning, unknownWarning, sampleWarning);

        static string Unknown(string property) => $"Unknown file attribute: {property}. Define it upstream with Read Property or Set Attribute.";
    }

    private static NodeResult EvaluateBoolean(NodeContext context, NodeResult input, NodeResult condition)
    {
        var rows = context.ReadFileRows();
        if (condition.Series is not { } series)
        {
            if (!bool.TryParse(condition.Scalar, out var flag))
                return new([], "Split needs a Boolean value or a per-file Boolean series.");
            return Partition(context, rows, flag ? rows : [], flag ? [] : rows);
        }

        // Do not fold filename case: different entries can differ only by case. Matching a
        // different spelling conservatively requires reading values from the same selection.
        var uniqueFiles = new Dictionary<string, ValueRow?>(StringComparer.Ordinal);
        var occurrences = new Dictionary<object, ValueRow?>();
        var placeholders = new Dictionary<object, ValueRow?>();
        foreach (var row in series.Rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (row.IsPlaceholder)
                AddUnique(placeholders, row.PlaceholderOccurrence, row);
            else if (row.FileOccurrence is { } occurrence)
                AddUnique(occurrences, occurrence, row);
            else
                AddUnique(uniqueFiles, row.SourcePath, row);
        }

        var matched = new List<int>();
        var unmatched = new List<int>();
        var missing = false;
        var unassociatedSamples = false;
        foreach (var index in rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var path = input.Files[index];
            var sample = input.PlaceholderAt(index);
            var row = sample is not null ? placeholders.GetValueOrDefault(sample.Occurrence)
                : input.FileOccurrenceAt(index) is { } occurrence ? occurrences.GetValueOrDefault(occurrence)
                : uniqueFiles.GetValueOrDefault(path);
            if (row is null || !StringComparer.Ordinal.Equals(path, row.SourcePath))
            {
                if (sample is null)
                    return new([], $"No unambiguous Boolean row for '{Path.GetFileName(path)}'. Use conditions from the same file selection.");
                unassociatedSamples = true;
                continue;
            }
            if (sample is null && !context.IsCurrentAssociation(row.SourcePath, row.FileEpoch ?? series.SourceEpoch,
                input.FileEpochAt(index, context.FileSelectionEpoch)))
                return new([], $"The Boolean value's source file '{Path.GetFileName(path)}' is no longer current. Read the values again from the selected files.");
            if (row.Value is not (null or bool))
                return new([], "Split needs a Boolean value or a per-file Boolean series.");
            missing |= row.Value is null;
            (row.Value is true ? matched : unmatched).Add(index);
        }
        return Partition(context, rows, matched, unmatched,
            missing ? "Files missing a Boolean value were sent to Unmatched." : null,
            unassociatedSamples ? "Some placeholder occurrences have no corresponding Boolean row and were not routed." : null);

        static void AddUnique<TKey>(Dictionary<TKey, ValueRow?> index, TKey? key, ValueRow row) where TKey : class
        {
            if (key is not null && !index.TryAdd(key, row))
                index[key] = null;
        }
    }

    private static NodeResult Partition(NodeContext context, IReadOnlyList<int> rows, IReadOnlyList<int> matched,
        IReadOnlyList<int> unmatched, params string?[] warnings) => context.SelectionRows(rows, matched, warnings) with
    {
        Ports = new Dictionary<string, NodeResult> { [Unmatched] = context.SelectionRows(rows, unmatched, warnings) }
    };


}