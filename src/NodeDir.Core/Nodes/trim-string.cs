using System.Globalization;

namespace NodeDir.Core;

internal static class TrimStringNode
{
    private const string Text = "value", Start = "start", End = "end";

    public static NodeDefinition Definition { get; } = new("trim-string", "Trim String",
        "Keep the characters between two inclusive, zero-based indices", null, PortType.String,
        [ValueOperation.Operand(Text, "TEXT", PortType.String), new(Start, "START", PortType.Number, "0"),
            new(End, "END", PortType.Number, "0")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (!TypedValue.TryIndex(context.Value(Start), out var start) || !TypedValue.TryIndex(context.Value(End), out var end))
            return new([], "Each index must be a non-negative whole number.");
        if (start > end)
            return new([], "The start index must not exceed the end index.");

        return ValueOperation.Apply(context, [Text], values =>
        {
            var text = new StringInfo((string)values[0]);
            if (end >= text.LengthInTextElements)
                throw new FormatException("The end index is outside the text.");
            return text.SubstringByTextElements(start, end - start + 1);
        });
    }
}
