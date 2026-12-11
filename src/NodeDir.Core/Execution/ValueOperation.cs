namespace NodeDir.Core;

internal static class ValueOperation
{
    public const string Left = "value", Right = "right";

    public static NodeDefinition Binary(string id, string name, string description, PortType type,
        Func<IComparable, IComparable, IComparable> operation) =>
        new(id, name, description, null, type,
            [Operand(Left, "LEFT", type), Operand(Right, "RIGHT", type)],
            context => Apply(context, [Left, Right], values => operation(values[0], values[1])));

    public static NodeDefinition Unary(string id, string name, string description, PortType type,
        Func<IComparable, IComparable> operation) =>
        new(id, name, description, null, type, [Operand(Left, "VALUE", type)],
            context => Apply(context, [Left], values => operation(values[0])));

    public static NodeDefinition TypeCheck(string id, string name, PortType expected) =>
        new(id, name, $"Check whether the input is {expected}. Unconnected text literals are String.", null, PortType.Boolean,
            [Operand(Left, "VALUE", PortType.String) with { AcceptsAnyValueType = true }],
            context => CheckType(context, expected)) { ReadsInputTypesOnly = true };

    private static NodeResult CheckType(NodeContext context, PortType expected)
    {
        var matches = context.ValueTypes[Left] == expected;
        if (context.ReadSeries(Left) is not { } series)
        {
            // Type-only checks must still diagnose an unresolved authored expression.
            if (context.HasAttributeReferences(Left))
                _ = context.Value(Left);
            return new([], Scalar: TypedValue.Format(matches));
        }

        var rows = new ValueRow[series.Rows.Count];
        for (var i = 0; i < rows.Length; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var row = series.Rows[i];
            rows[i] = row with { Value = row.Value is null ? null : matches };
        }
        return new([]) { Series = series with { Rows = rows } };
    }

    public static NodeParameter Operand(string id, string label, PortType type) =>
        new(id, label, type, type switch { PortType.Number => "0", PortType.Boolean => "false", _ => "" }, AcceptsSeries: true);

    public static NodeResult Apply(NodeContext context, string[] ids, Func<IComparable[], IComparable?> operation,
        string? placeholderErrorWarning = null) => Apply(context, ids, (values, _) => operation(values), placeholderErrorWarning);

    public static NodeResult Apply(NodeContext context, string[] ids, Func<IComparable[], int, IComparable?> operation,
        string? placeholderErrorWarning = null) => Apply(context, ids, (values, ordinal, _) => operation(values, ordinal), placeholderErrorWarning);

    public static NodeResult Apply(NodeContext context, string[] ids, Func<IComparable[], int, ExpressionRow?, IComparable?> operation,
        string? placeholderErrorWarning = null)
    {
        var operands = ids.Select(id => context.ReadSeries(id) is { } series
            ? (Series: series, Scalar: (IComparable?)null) : (Series: (ValueSeries?)null, Scalar: context.HasAttributeReferences(id) ? null : context.ReadValue(id))).ToArray();
        var templates = ids.Select(id => context.RowTemplates.GetValueOrDefault(id)).ToArray();
        // Prefer the ordinary operand that would supply the lane if the template were scalar.
        var firstIndex = Array.FindIndex(ids, id => context.ReadSeries(id) is not null && !context.RowTemplates.ContainsKey(id));
        if (firstIndex < 0)
            firstIndex = Array.FindIndex(operands, operand => operand.Series is not null);
        if (firstIndex < 0)
        {
            var value = operation(operands.Select((operand, i) => operand.Scalar ?? context.ReadValue(ids[i])).ToArray(), 0, null);
            return value is null ? new([], "No matching value.") : new([], Scalar: TypedValue.Format(value));
        }
        var first = operands[firstIndex].Series!;
        var lanes = operands.Select((operand, i) => Partition(templates[i] is null ? operand.Series?.Rows : null)).ToArray();
        var realCount = first.Rows.Count(row => !row.IsPlaceholder);
        if (lanes.Any(lane => lane is { } series && series.Real.Count != realCount))
            return new([], "Per-file inputs must have the same number of rows.");

        var rows = new ValueRow[first.Rows.Count];
        var scopes = new ExpressionRow?[rows.Length];
        var bound = new ParameterReferences.Part[]?[operands.Length];
        var values = new IComparable[operands.Length];
        var sequence = new ParameterReferences.Ordinals();
        var sampleFailed = false;
        for (var row = 0; row < rows.Length; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var source = first.Rows[row];
            // Keep the first series' associations and order, but zip each lane by its own ordinal.
            var ordinal = sequence.Next(source.IsPlaceholder);
            var scope = first.ExpressionRows?.Invoke(row);
            for (var i = 0; i < lanes.Length && scope.HasValue; i++)
                if (i != firstIndex && lanes[i] is { } lane)
                {
                    var indices = source.IsPlaceholder ? lane.Samples : lane.Real;
                    scope = ordinal < indices.Count && operands[i].Series!.ExpressionRows?.Invoke(indices[ordinal]) is { } other
                        ? scope.Value.Merge(other) : null;
                }
            try
            {
                for (var i = 0; i < operands.Length; i++)
                    if (templates[i] is { } template && i != firstIndex)
                        bound[i] = template.Bind(source, first, (series, referenced) =>
                            (referenced.FileEpoch ?? series.SourceEpoch) == (source.FileEpoch ?? first.SourceEpoch) ||
                            context.IsCurrentAssociation(source.SourcePath, referenced.FileEpoch ?? series.SourceEpoch,
                                source.FileEpoch ?? first.SourceEpoch),
                            (series, index) => scope = scope is { } current && series.ExpressionRows?.Invoke(index) is { } other
                                ? current.Merge(other) : null);
                scopes[row] = scope;
                var missing = false;
                for (var i = 0; i < operands.Length; i++)
                {
                    var value = operands[i].Scalar;
                    if (templates[i] is not null)
                        value = i == firstIndex ? source.Value : bound[i] is { } parts
                            ? ParameterReferences.Format(parts, ordinal, context.CancellationToken, scope) : null;
                    else if (lanes[i] is { } series)
                    {
                        var lane = source.IsPlaceholder ? series.Samples : series.Real;
                        value = ordinal < lane.Count ? operands[i].Series!.Rows[lane[ordinal]].Value : null;
                    }
                    else if (context.HasSequence(ids[i]))
                        value = TypedValue.Parse(context.Value(ids[i], ordinal, scope), context.ValueTypes[ids[i]]);
                    if (value is null)
                    {
                        missing = true;
                        break;
                    }
                    values[i] = value;
                }
                rows[row] = source with { Value = missing ? null : operation(values, ordinal, scope) };
            }
            catch (FormatException) when (source.IsPlaceholder && placeholderErrorWarning is not null)
            {
                sampleFailed = true;
                rows[row] = source with { Value = null };
            }
            catch (Exception error) when (error is FormatException or ArithmeticException)
            {
                throw new FormatException($"'{Path.GetFileName(source.SourcePath)}': {error.Message}", error);
            }
        }
        return new([], Warning: sampleFailed ? placeholderErrorWarning : null)
        { Series = first with { Rows = rows, ExpressionRows = i => scopes[i] } };
    }

    private static (IReadOnlyList<int> Real, IReadOnlyList<int> Samples)? Partition(IReadOnlyList<ValueRow>? rows) =>
        rows is null ? null : (Enumerable.Range(0, rows.Count).Where(i => !rows[i].IsPlaceholder).ToArray(),
            Enumerable.Range(0, rows.Count).Where(i => rows[i].IsPlaceholder).ToArray());
}
