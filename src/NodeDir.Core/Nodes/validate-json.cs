using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Json.Schema;

namespace NodeDir.Core;

internal static class ValidateJsonNode
{
    private const string Name = "Validate JSON", Invalid = "invalid", ErrorAttribute = "Validation Error";
    private static readonly NodeParameter Schema = new("schema", "JSON SCHEMA (DRAFT 2020-12)", PortType.String, "", Multiline: true);
    private static readonly EvaluationOptions Detail = new() { OutputFormat = OutputFormat.List };

    public static NodeDefinition Definition { get; } = new("validate-json", Name,
        "Partition JSON files using an inline Draft 2020-12 schema (local fragment references only). Invalid rows carry Validation Error; use true to check syntax only.",
        PortType.Files, PortType.Files, [Schema, JsonFiles.Source], Evaluate,
        PrimaryOutput: new("valid", "Valid", PortType.Files), ExtraOutputs: [new(Invalid, "Invalid", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Validate JSON.");
        var numbers = context.SequenceNumbers(input);
        var source = JsonFiles.ReadSource(context, input, numbers);
        try
        {
            var initial = context.HasAttributeReferences(Schema.Id) ? null : ReadSchema(context.Value(Schema));
            return Partition(context, input, source, row => initial is not null && (numbers[row] == 0 || !context.HasSequence(Schema.Id))
                ? initial : ReadSchema(context.Value(Schema, numbers[row], new(input, row))));
        }
        catch (Exception error) when (error is JsonException or JsonSchemaException or ArgumentException or InvalidOperationException or FormatException or ArithmeticException)
        {
            return new([], $"Invalid JSON Schema: {error.Message}");
        }

        static JsonSchema ReadSchema(string text)
        {
            using var schemaDocument = JsonFiles.Parse(text, new() { AllowDuplicateProperties = false });
            var root = schemaDocument.RootElement;
            CheckDialect(root);
            var meta = MetaSchemas.Draft202012.Evaluate(root, Detail);
            if (!meta.IsValid)
                throw new FormatException(DescribeFailure(meta));

            // The compiled schema retains elements for evaluation after schemaDocument is disposed.
            var schema = JsonSchema.Build(root.Clone(), new()
            {
                Dialect = Dialect.Draft202012,
                // Do not let an unresolved reference reach a global fetch callback. The
                // spec's built-in metaschemas are local to the library; they are never fetched.
                SchemaRegistry = new() { Fetch = (_, _) => throw new JsonSchemaException("References must resolve within the inline schema.") }
            });
            CheckSchemaTree(schema.Root);
            return schema;
        }
    }

    private static void CheckDialect(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("$schema", out var dialect) &&
            (dialect.ValueKind != JsonValueKind.String || dialect.GetString() is not ("https://json-schema.org/draft/2020-12/schema" or "https://json-schema.org/draft/2020-12/schema#")))
            throw new JsonSchemaException("Only JSON Schema Draft 2020-12 is supported.");
    }

    private static void CheckSchemaTree(JsonSchemaNode root)
    {
        var pending = new Stack<JsonSchemaNode>();
        var checkedNodes = new HashSet<JsonSchemaNode>();
        var dynamicAnchors = new HashSet<(Uri Resource, string Fragment)>();
        var dynamicReferences = new List<(Uri Resource, string Fragment)>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (!checkedNodes.Add(node))
                continue;
            CheckDialect(node.Source);
            foreach (var keyword in node.Keywords)
            {
                if (keyword.Handler.Name == "$dynamicAnchor")
                    dynamicAnchors.Add((node.BaseUri, "#" + keyword.RawValue.GetString()));
                if (keyword.Handler.Name is "$ref" or "$dynamicRef")
                {
                    var reference = keyword.RawValue.GetString()!;
                    if (!reference.StartsWith('#'))
                        throw new JsonSchemaException("Only local fragment references beginning with '#' are supported.");
                    if (keyword.Subschemas.Length == 0)
                    {
                        if (keyword.Handler.Name != "$dynamicRef")
                            throw new JsonSchemaException($"Unresolved schema reference '{reference}'.");
                        // Dynamic anchors are bound during evaluation, not materialized as static children.
                        dynamicReferences.Add((node.BaseUri, reference));
                    }
                }
                foreach (var nested in keyword.Subschemas)
                    pending.Push(nested);
            }
        }
        foreach (var reference in dynamicReferences)
            if (!dynamicAnchors.Contains(reference))
                throw new JsonSchemaException($"Unresolved schema reference '{reference.Fragment}'.");
    }

    private static NodeResult Partition(NodeContext context, NodeResult input, Func<int, string> source, Func<int, JsonSchema> schema)
    {
        var valid = new List<int>();
        var invalid = new List<int>();
        var reasons = new Dictionary<int, IComparable>();
        var diagnostics = new List<NodeDiagnostic>();
        for (var row = 0; row < input.Files.Count; row++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (input.IsPlaceholderAt(row))
            {
                if (input.IsFileVisibleAt(row))
                    diagnostics.Add(new(input.Files[row], "A Watch Folder placeholder has no JSON document.", Skipped: true));
                continue;
            }
            var currentSchema = schema(row);
            string? reason;
            try
            {
                using var document = JsonFiles.Read(context, input, row, source(row), Name);
                var evaluation = currentSchema.Evaluate(document.RootElement, Detail);
                reason = evaluation.IsValid ? null : DescribeFailure(evaluation);
            }
            catch (JsonException error) { reason = $"Malformed JSON: {error.Message}"; }
            catch (DecoderFallbackException) { reason = "Malformed JSON: the file is not valid UTF-8 or BOM-marked text."; }
            catch (RegexMatchTimeoutException)
            {
                diagnostics.Add(new(input.Files[row], "A JSON Schema pattern took too long to match.", Skipped: false));
                continue;
            }
            catch (Exception error) when (JsonFiles.IsRowError(error))
            {
                diagnostics.Add(new(input.Files[row], error.Message, Skipped: false));
                continue;
            }
            if (reason is null)
                valid.Add(row);
            else
            {
                reasons.Add(invalid.Count, reason);
                invalid.Add(row);
            }
        }

        NodeResult Select(List<int> rows, Dictionary<int, IComparable> values) => FileAttributeValues.WithRowAttribute(
            input.SelectRows(rows).AsSelection().WithoutNotice() with { Error = null, Warning = null, SelectionEpoch = context.FileSelectionEpoch },
            ErrorAttribute, values);

        return Select(valid, []) with
        {
            Effect = new(Name, "checked", valid.Count + invalid.Count, diagnostics),
            Ports = new Dictionary<string, NodeResult> { [Invalid] = Select(invalid, reasons) }
        };
    }

    private static string DescribeFailure(EvaluationResults evaluation)
    {
        var item = (evaluation.Details ?? []).Prepend(evaluation)
            .Where(detail => !detail.IsValid && detail.Errors is { Count: > 0 })
            .OrderByDescending(detail => detail.InstanceLocation.ToString().Length)
            .ThenByDescending(detail => detail.EvaluationPath.ToString().Length)
            .FirstOrDefault();
        if (item is null)
            return "At $: the schema rejected this document.";
        var location = item.InstanceLocation.ToString();
        return $"At ${location}: {string.Join("; ", item.Errors!.Values)}";
    }
}
