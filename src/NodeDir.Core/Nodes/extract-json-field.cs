using System.Globalization;
using System.Text.Json;

namespace NodeDir.Core;

internal static class ExtractJsonFieldNode
{
    internal const string Id = "extract-json-field";
    private const string Name = "Extract JSON Field";
    private static readonly NodeParameter Attribute = FileAttributeValues.NameParameter with { Optional = true };
    private static readonly NodeParameter Type = FileAttributeValues.TypeParameter with { Optional = true };

    public static NodeDefinition Definition { get; } = new(Id, Name,
        "Attach a JSON field to each file. Select String (also compact JSON for objects and arrays), Number, or Boolean. JSON null leaves the attribute unset.",
        PortType.Files, PortType.Files, [JsonFiles.Field, Attribute, Type, JsonFiles.Source], Evaluate,
        ExtraOutputs: [FileAttributeValues.Output(parameters => NodeTypes.Selected(parameters, Type.Id))])
    { RowSequenceExpressions = new HashSet<string> { JsonFiles.Field.Id } };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Extract JSON Field.");
        (string Field, string[] Segments)? selector = context.HasSequence(JsonFiles.Field.Id) ? null : ReadField(0);
        var numbers = context.SequenceNumbers(input);
        var source = JsonFiles.ReadSource(context, input, numbers);
        var attribute = FileAttributeValues.ReadName(context, Attribute);
        var type = context.SelectedType(Type.Id);
        var result = JsonFiles.Transform(context, input, Name, "extracted", source, attribute,
            (row, document, _) =>
            {
                var (field, segments) = selector ?? ReadField(numbers[row], new(input, row));
                return Extract(JsonFiles.SelectField(document, field, segments), field, type);
            });
        return FileAttributeValues.WithSeries(result, context, attribute, (row, _) => result.AttributeAt(attribute, row));

        (string Field, string[] Segments) ReadField(int number, ExpressionRow? row = null)
        {
            var field = context.Value(JsonFiles.Field, number, row);
            return (field, JsonFiles.ParseField(field));
        }
    }

    private static IComparable? Extract(JsonElement value, string field, PortType type) => (value.ValueKind, type) switch
    {
        (JsonValueKind.Null, _) => null,
        (JsonValueKind.String, PortType.String) => value.GetString(),
        (JsonValueKind.Object or JsonValueKind.Array, PortType.String) => JsonSerializer.Serialize(value),
        (JsonValueKind.Number, PortType.Number) => ExtractNumber(value, field),
        (JsonValueKind.True or JsonValueKind.False, PortType.Boolean) => value.GetBoolean(),
        _ => throw new FormatException($"JSON field '{field}' is {value.ValueKind}, not a supported {type} value.")
    };

    private static decimal ExtractNumber(JsonElement value, string field)
    {
        var literal = NormalizeNumber(value.GetRawText());
        if (literal is { Digits.Length: 0 })
            return 0m;
        // TryGetDecimal can succeed after rounding. Compare values, not their spelling.
        if (literal.HasValue && value.TryGetDecimal(out var number) &&
            literal == NormalizeNumber(number.ToString(CultureInfo.InvariantCulture)))
            return number;
        throw new FormatException($"JSON field '{field}' is outside the supported Number range or precision.");
    }

    private static (bool Negative, string Digits, long Power)? NormalizeNumber(ReadOnlySpan<char> text)
    {
        // Both callers provide well-formed numbers. Canonicalize to signed digits × 10^power.
        var negative = text[0] == '-';
        if (negative)
            text = text[1..];
        var exponentIndex = text.IndexOfAny('e', 'E');
        var significand = exponentIndex < 0 ? text : text[..exponentIndex];
        var point = significand.IndexOf('.');
        var fractionalDigits = point < 0 ? 0 : significand.Length - point - 1;
        var digits = (point < 0 ? significand.ToString() : string.Concat(significand[..point], significand[(point + 1)..]))
            .TrimStart('0');
        if (digits.Length == 0)
            return (false, "", 0);
        var exponent = 0;
        if (exponentIndex >= 0 && !int.TryParse(text[(exponentIndex + 1)..], NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out exponent))
            return null;
        var significantDigits = digits.TrimEnd('0');
        return (negative, significantDigits, (long)exponent - fractionalDigits + digits.Length - significantDigits.Length);
    }
}
