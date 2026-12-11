using System.Buffers;
using System.Text;
using System.Text.Json;

namespace NodeDir.Core;

internal static class EditJsonNode
{
    private const string Name = "Edit JSON";
    private static readonly NodeParameter Value = new("value", "JSON VALUE (QUOTE STRINGS)", PortType.String, "null", Multiline: true);
    private static readonly NodeParameter Attribute = FileAttributeValues.NameParameter with { DefaultValue = "Text", Optional = true };

    public static NodeDefinition Definition { get; } = new("edit-json", Name,
        "Replace an existing JSON field with a typed JSON literal. Attach edited text without writing files; set Source Attribute to chain edits.",
        PortType.Files, PortType.Files, [JsonFiles.Field, Value, Attribute, JsonFiles.Source], Evaluate,
        ExtraOutputs: [new("text", "Text", PortType.String)])
    { RowSequenceExpressions = new HashSet<string> { JsonFiles.Field.Id, Value.Id, JsonFiles.Source.Id } };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Edit JSON.");
        try
        {
            // Validate scalar settings once. Evaluating a sequence at zero here
            // would turn one invalid file occurrence into a batch-wide error.
            (string Field, string[] Segments)? field = context.HasSequence(JsonFiles.Field.Id) ? null : ReadField(0);
            var source = context.HasSequence(JsonFiles.Source.Id) ? null : ReadSource(0);
            var attribute = FileAttributeValues.ReadName(context, Attribute);
            using var replacement = context.HasSequence(Value.Id) ? null : ReadReplacement(0);
            var numbers = context.SequenceNumbers(input);
            var changed = context.Preview is null ? null : new HashSet<int>();
            var result = JsonFiles.Transform(context, input, Name, "edited", row => source ?? ReadSource(numbers[row], new(input, row)), attribute, (row, document, original) =>
            {
                var number = numbers[row];
                var (currentField, segments) = field ?? ReadField(number, new(input, row));
                var positions = new int[segments.Length];
                using var rowReplacement = replacement is null ? ReadReplacement(number, new(input, row)) : null;
                var value = (rowReplacement ?? replacement)!.RootElement;
                var selected = JsonFiles.SelectField(document, currentField, segments, positions);
                if (JsonElement.DeepEquals(selected, value))
                    return original;
                var bytes = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(bytes))
                    Rewrite(writer, document, value, positions);
                var text = Encoding.UTF8.GetString(bytes.WrittenSpan);
                // Two valid inputs can exceed the supported depth when combined.
                using var edited = JsonFiles.Parse(text);
                changed?.Add(row);
                return text;
            });
            // Only this node's display: do not report a disk mutation or let the
            // colors enter the wire data or an enclosing subnet's effect summary.
            if (changed is { Count: > 0 })
                result = result with { PreviewDisplayRows = Enumerable.Range(0, result.Files.Count)
                    .Select(row => PreviewFileRow.From(result, row) with
                    { Effect = changed.Contains(row) ? PreviewFileEffect.Changed : PreviewFileEffect.None }).ToArray() };
            return FileAttributeValues.WithSeries(result, context, attribute, (row, _) => result.AttributeAt(attribute, row), "text");
        }
        catch (FormatException error) { return new([], error.Message); }

        (string Field, string[] Segments) ReadField(int number, ExpressionRow? row = null)
        {
            var field = context.Value(JsonFiles.Field, number, row);
            return (field, JsonFiles.ParseField(field));
        }

        string ReadSource(int number, ExpressionRow? row = null)
        {
            var source = context.Value(JsonFiles.Source, number, row).Trim();
            if (source.Any(char.IsWhiteSpace))
                throw new FormatException("Use an attribute name without spaces.");
            return source;
        }

        JsonDocument ReadReplacement(int number, ExpressionRow? row = null)
        {
            try { return JsonFiles.Parse(context.Value(Value, number, row)); }
            catch (JsonException error)
            {
                throw new FormatException($"Invalid JSON Value. Use a JSON literal and put double quotes around strings. {error.Message}", error);
            }
        }
    }

    private static void Rewrite(Utf8JsonWriter writer, JsonElement element, JsonElement replacement, ReadOnlySpan<int> positions)
    {
        if (positions.IsEmpty)
        {
            replacement.WriteTo(writer);
            return;
        }
        var index = 0;
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject())
            {
                if (index++ == positions[0])
                {
                    writer.WritePropertyName(property.Name);
                    Rewrite(writer, property.Value, replacement, positions[1..]);
                }
                else
                    property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
            {
                if (index++ == positions[0])
                    Rewrite(writer, item, replacement, positions[1..]);
                else
                    item.WriteTo(writer);
            }
            writer.WriteEndArray();
        }
    }
}
