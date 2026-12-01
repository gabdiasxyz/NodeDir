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
            return new([], Scalar: TypedValue.Format(matches));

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

    public static NodeResult Apply(NodeContext context, string[] ids, Func<IComparable[], IComparable?> operation)
    {
        var operands = ids.Select(id => context.ReadSeries(id) is { } series
            ? (Series: series, Scalar: (IComparable?)null) : (Series: (ValueSeries?)null, Scalar: context.ReadValue(id))).ToArray();
        var first = operands.Select(operand => operand.Series).FirstOrDefault(series => series is not null);
        if (first is null)
        {
            var value = operation(operands.Select(operand => operand.Scalar!).ToArray());
            return value is null ? new([], "No matching value.") : new([], Scalar: TypedValue.Format(value));
        }
        if (operands.Any(operand => operand.Series is { } series && series.Rows.Count != first.Rows.Count))
            return new([], "Per-file inputs must have the same number of rows.");

        var rows = new ValueRow[first.Rows.Count];
        var values = new IComparable[operands.Length];
        for (var row = 0; row < rows.Length; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var missing = false;
            for (var i = 0; i < operands.Length; i++)
            {
                var (series, scalar) = operands[i];
                var value = series is null ? scalar : series.Rows[row].Value;
                if (value is null)
                {
                    missing = true;
                    break;
                }
                values[i] = value;
            }
            var source = first.Rows[row].SourcePath;
            try { rows[row] = new(source, missing ? null : operation(values)); }
            catch (Exception error) when (error is FormatException or ArithmeticException)
            {
                throw new FormatException($"'{Path.GetFileName(source)}': {error.Message}", error);
            }
        }
        return new([]) { Series = first with { Rows = rows } };
    }
}
