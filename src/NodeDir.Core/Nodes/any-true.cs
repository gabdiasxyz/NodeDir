namespace NodeDir.Core;

internal static class AnyTrueNode
{
    public static NodeDefinition Definition { get; } = new("any-true", "Any True",
        "Return one Boolean: true if any real value is true; false for an empty list",
        null, PortType.Boolean, [ValueOperation.Operand("value", "VALUE", PortType.Boolean)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.ReadSeries("value") is not { } series)
            return new([], Scalar: TypedValue.Format(context.ReadValue("value")));

        var missing = false;
        foreach (var row in series.Rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            // A Preview-only sample cannot decide a scalar that might activate a real Branch arm.
            if (row.IsPlaceholder)
                continue;
            if (row.Value is true)
                return new([], Scalar: "true");
            missing |= row.Value is null;
        }
        return missing ? new([], "Cannot decide the result with a missing Boolean value.") : new([], Scalar: "false");
    }
}
