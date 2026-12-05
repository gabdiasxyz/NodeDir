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
        ExtraOutputs: [new("text", "Text", PortType.String)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Edit JSON.");
        try
        {
            var field = context.Value(JsonFiles.Field);
            var segments = JsonFiles.ParseField(field);
            var numbers = context.SequenceNumbers(input);
            var source = JsonFiles.ReadSource(context, numbers);
            var attribute = FileAttributeValues.ReadName(context, Attribute);
            using var replacement = JsonFiles.Parse(context.Value(Value));
            var changed = context.Preview is null ? null : new HashSet<int>();
            var result = JsonFiles.Transform(context, input, Name, "edited", source, attribute, (row, document, original) =>
            {
                var number = numbers[row];
                var currentField = context.Value(JsonFiles.Field, number);
                var currentSegments = currentField == field ? segments : JsonFiles.ParseField(currentField);
                var positions = new int[currentSegments.Length];
                using var rowReplacement = number != 0 && context.HasSequence(Value.Id) ? JsonFiles.Parse(context.Value(Value, number)) : null;
                var value = (rowReplacement ?? replacement).RootElement;
                var selected = JsonFiles.SelectField(document, currentField, currentSegments, positions);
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
        catch (JsonException error) { return new([], $"Invalid JSON Value. Use a JSON literal and put double quotes around strings. {error.Message}"); }
        catch (FormatException error) { return new([], error.Message); }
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
