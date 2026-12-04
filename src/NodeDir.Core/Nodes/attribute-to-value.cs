namespace NodeDir.Core;

internal static class AttributeToValueNode
{
    private static readonly NodeParameter Index = new("index", "INDEX", PortType.Number, "0", Optional: true);

    public static NodeDefinition Definition { get; } = new("attribute-to-value", "Attribute to Value",
        "Extract one value by zero-based index in incoming file order (0 = first; Preview samples do not count)",
        null, PortType.String, [Index], Evaluate,
        PrimaryInput: new("input", "Attribute", PortType.String, AcceptsAnyValueType: true),
        PrimaryOutput: new("value", "Value", PortType.String)) { ForwardsInput = true };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input?.Series is not { } series)
            return new([], "Connect a per-file attribute series to Attribute to Value.");
        if (!TypedValue.TryIndex(context.Value(Index), out var index))
            return new([], "Index must be a zero-based whole number.");
        if (series.Rows.Count == 0)
            return new([], "The attribute series is empty.");

        // Samples cannot consume real index positions or supply a scalar for real effects.
        var realCount = 0;
        foreach (var row in series.Rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (row.IsPlaceholder)
                continue;
            if (realCount++ == index)
                return row.Value is { } value ? new([], Scalar: TypedValue.Format(value))
                    : new([], $"The selected attribute row has a missing value on '{Path.GetFileName(row.SourcePath)}'.");
        }

        if (realCount == 0 && context.Preview is not null)
            return new([], "There are only Preview samples; there is no real attribute row to select.") { PreviewDeferred = true };
        return new([], "Index is out of range for the incoming attribute series.");
    }
}
