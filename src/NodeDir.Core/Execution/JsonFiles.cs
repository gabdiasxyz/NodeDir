using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NodeDir.Core;

internal static class JsonFiles
{
    private const int MaxDepth = 64;

    public static readonly NodeParameter Field = new("field", "FIELD (ROOT KEY OR /JSON/POINTER)", PortType.String, "");
    public static readonly NodeParameter Source = new("source-attribute", "SOURCE ATTRIBUTE (OPTIONAL)", PortType.String, "", Optional: true);

    public static Func<int, string> ReadSource(NodeContext context, int[] numbers)
    {
        var initial = Read(0);
        return context.HasSequence(Source.Id) ? row => numbers[row] == 0 ? initial : Read(numbers[row]) : _ => initial;

        string Read(int number)
        {
            var source = context.Value(Source, number).Trim();
            return source.Length == 0 ? source : FileAttributeValues.ReadName(context, Source, number);
        }
    }

    public static JsonDocument Read(NodeContext context, NodeResult input, int row, string source, string action) =>
        Read(context, input, row, source, action, out _);

    private static JsonDocument Read(NodeContext context, NodeResult input, int row, string source, string action, out string text)
    {
        if (source.Length != 0)
        {
            if (!context.IsCurrentFile(row))
                throw new IOException("The selected file was changed by an earlier node.");
            if (input.AttributeAt(source, row) is not string value)
                throw new IOException($"A String attribute named '{source}' is required as the JSON source.");
            text = value;
        }
        else
        {
            using var stream = FileContentReader.Open(context, input, row, action, "read", verifyLocalTextPath: true);
            using var reader = new StreamReader(stream, FileContentReader.DetectTextEncoding(stream), detectEncodingFromByteOrderMarks: false);
            text = reader.ReadToEndAsync(context.CancellationToken).GetAwaiter().GetResult();
        }
        return Parse(text);
    }

    public static JsonDocument Parse(string text, JsonDocumentOptions options = default)
    {
        options.MaxDepth = MaxDepth;
        var document = JsonDocument.Parse(text, options);
        // System.Text.Json decodes escaped strings lazily. Reject unpaired surrogate escapes
        // here so an unreadable value cannot terminate a later transformation or validation.
        if (!text.Contains("\\ud", StringComparison.OrdinalIgnoreCase))
            return document;
        try
        {
            CheckStrings(document.RootElement);
            return document;
        }
        catch (InvalidOperationException error)
        {
            document.Dispose();
            throw new JsonException("A JSON string or key contains an invalid Unicode surrogate escape.", error);
        }

        static void CheckStrings(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        _ = property.Name;
                        CheckStrings(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                        CheckStrings(item);
                    break;
                case JsonValueKind.String:
                    _ = value.GetString();
                    break;
            }
        }
    }

    public static NodeResult Transform(NodeContext context, NodeResult input, string action, string verb, Func<int, string> source,
        string attribute, Func<int, JsonElement, string, IComparable?> transform)
    {
        var values = new Dictionary<int, IComparable>();
        var diagnostics = new List<NodeDiagnostic>();
        var succeeded = 0;
        for (var row = 0; row < input.Files.Count; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (input.IsPlaceholderAt(row))
            {
                if (input.IsFileVisibleAt(row))
                    diagnostics.Add(new(input.Files[row], "A Watch Folder placeholder has no JSON document.", Skipped: true));
                continue;
            }
            try
            {
                using var document = Read(context, input, row, source(row), action, out var text);
                if (transform(row, document.RootElement, text) is { } value)
                    values.Add(row, value);
                succeeded++;
            }
            catch (JsonException error) { diagnostics.Add(new(input.Files[row], $"Malformed JSON: {error.Message}", Skipped: false)); }
            catch (Exception error) when (IsRowError(error)) { diagnostics.Add(new(input.Files[row], error.Message, Skipped: false)); }
        }
        return Attach(input.AsSelection().WithoutNotice(), attribute, values) with
        {
            Error = null, Warning = null, Effect = new(action, verb, succeeded, diagnostics), SelectionEpoch = context.FileSelectionEpoch
        };
    }

    public static bool IsRowError(Exception error) => error is not PreviewDeferredException &&
        (error is FormatException or DecoderFallbackException || FileSafety.IsFileError(error));

    public static NodeResult Attach(NodeResult selection, string name, Dictionary<int, IComparable> values)
    {
        var attributes = FileAttributeValues.Copy(selection);
        attributes.Remove(name);
        var rows = selection.RowAttributes?.Select(Enumerable.Range(0, selection.Files.Count).ToArray()).Without(name) ?? new();
        rows.Add(name, values);
        return selection with { Attributes = attributes, RowAttributes = rows };
    }

    public static string[] ParseField(string field)
    {
        if (field.Length == 0)
            throw new FormatException("Enter a root key or a JSON Pointer beginning with '/'.");
        if (field[0] != '/')
            return [field];
        var segments = field[1..].Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            for (var pos = segment.IndexOf('~'); pos >= 0; pos = segment.IndexOf('~', pos + 2))
                if (pos + 1 == segment.Length || segment[pos + 1] is not ('0' or '1'))
                    throw new FormatException("Invalid JSON Pointer escape. Use '~0' for '~' or '~1' for '/'.");
            segments[i] = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        }
        return segments;
    }

    public static JsonElement SelectField(JsonElement current, string field, string[] segments, int[]? positions = null)
    {
        for (var depth = 0; depth < segments.Length; depth++)
        {
            var segment = segments[depth];
            if (current.ValueKind == JsonValueKind.Object)
            {
                var match = -1;
                var index = 0;
                foreach (var property in current.EnumerateObject())
                {
                    if (property.NameEquals(segment))
                    {
                        if (match != -1)
                            throw new FormatException($"JSON field '{field}' is ambiguous: a selected key occurs more than once.");
                        match = index;
                        current = property.Value;
                    }
                    index++;
                }
                if (match != -1)
                {
                    if (positions is not null)
                        positions[depth] = match;
                    continue;
                }
            }
            else if (field[0] == '/' && current.ValueKind == JsonValueKind.Array &&
                segment.Length != 0 && (segment.Length == 1 || segment[0] != '0') &&
                segment.All(char.IsAsciiDigit) && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                index < current.GetArrayLength())
            {
                if (positions is not null)
                    positions[depth] = index;
                current = current[index];
                continue;
            }
            throw new FormatException($"JSON field '{field}' was not found.");
        }
        return current;
    }
}
