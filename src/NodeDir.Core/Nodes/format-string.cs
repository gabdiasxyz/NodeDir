using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class FormatStringNode
{
    private enum Operation { Lowercase, Uppercase, ExtractNumbers, NormalizeWhitespace }
    private static readonly NodeParameter Choice = new("operation", "OPERATION", PortType.Number, "0",
        Choices: ["To Lowercase", "To Uppercase", "Extract Numbers", "Normalize Whitespace"]);
    private static readonly Regex DigitRuns = new("[0-9]+");

    public static NodeDefinition Definition { get; } = new("format-string", "Format String",
        "Format text. Extract Numbers joins ASCII digit runs with spaces, keeping leading zeros; signs and decimal separators split runs.",
        null, PortType.String, [ValueOperation.Operand("value", "VALUE", PortType.String), Choice], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var index = Choice.ChoiceIndex(context.Value(Choice.Id));
        if (index < 0)
            return new([], "Choose a Format String operation.");
        var operation = (Operation)index;
        return ValueOperation.Apply(context, ["value"], values => Format((string)values[0], operation));
    }

    private static string Format(string value, Operation operation) => operation switch
    {
        Operation.Lowercase => value.ToLowerInvariant(),
        Operation.Uppercase => value.ToUpperInvariant(),
        Operation.ExtractNumbers => string.Join(' ', DigitRuns.Matches(value).Select(match => match.Value)),
        Operation.NormalizeWhitespace => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
}
