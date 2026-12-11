using System.Globalization;
using System.Text;

namespace NodeDir.Core;

internal static class FileAttributeValues
{
    public const string NameId = "attribute", TypeId = "type", OutputId = "attribute";
    public static NodeParameter NameParameter { get; } = new(NameId, "ATTRIBUTE NAME", PortType.String, "Attribute");
    public static NodeParameter TypeParameter { get; } = NodeTypes.Selector(TypeId, "ATTRIBUTE TYPE");
    public static GraphPort Output(Func<IReadOnlyDictionary<string, string>, PortType> resolve) =>
        new(OutputId, "Attribute", PortType.String, ResolveType: resolve);

    public static string ReadName(NodeContext context, NodeParameter? parameter = null, int number = 0, ExpressionRow? row = null)
    {
        var name = context.Value(parameter ?? NameParameter, number, row).Trim();
        if (name.Length == 0 || name.Any(char.IsWhiteSpace))
            throw new FormatException("Use an attribute name without spaces.");
        return name;
    }


    public static Dictionary<string, IReadOnlyDictionary<string, IComparable>> Copy(NodeResult input) =>
        input.Attributes is { } attributes ? new(attributes, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);

    public static NodeResult WithRowAttribute(NodeResult selection, string name, Dictionary<int, IComparable> values)
    {
        var attributes = Copy(selection);
        attributes.Remove(name);
        // Copy before removing the old attribute: Without can return the same overlay.
        var rows = selection.RowAttributes?.Select(Enumerable.Range(0, selection.Files.Count).ToArray()).Without(name) ?? new();
        rows.Add(name, values);
        return selection with { Attributes = attributes, RowAttributes = rows };
    }

    public static NodeResult WithSeries(NodeResult result, NodeContext context, string name,
        Func<int, string, IComparable?> get, string outputId = OutputId)
    {
        NodeResult attribute;
        try
        {
            var rows = new ValueRow[result.Files.Count];
            var generations = new object?[rows.Length];
            var epoch = context.FileSelectionEpoch;
            for (var i = 0; i < rows.Length; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                rows[i] = new(result.Files[i], get(i, result.Files[i]))
                {
                    IsPlaceholder = result.IsPlaceholderAt(i), IsPlaceholderVisible = result.IsFileVisibleAt(i),
                    PlaceholderOccurrence = result.PlaceholderAt(i)?.Occurrence, FileOccurrence = result.FileOccurrenceAt(i),
                    FileEpoch = result.FileEpochs?[i]
                };
                // Do not resolve a key for a synthetic or unreadable source row.
                if (!rows[i].IsPlaceholder && rows[i].Value is not null)
                    generations[i] = context.FileGeneration?.Invoke(rows[i].SourcePath, rows[i].FileEpoch ?? epoch);
            }
            attribute = new([]) { Series = new(name, rows) { SourceEpoch = epoch, ExpressionRows = i => new(result, i, epoch, generations[i]) } };
        }
        catch (Exception error) when (error is FormatException or ArithmeticException)
        {
            attribute = new([], error.Message);
        }
        return WithAttributeOutput(result, attribute, outputId);
    }

    public static NodeResult WithAttributeOutput(NodeResult result, NodeResult attribute, string outputId = OutputId) => result with
    {
        Ports = new Dictionary<string, NodeResult> { [outputId] = attribute }
    };

    // Normalize shell values before publishing either the file attribute or its typed output.
    public static IComparable? NormalizeProperty(IComparable? value)
    {
        if (value is string text)
            return NormalizePropertyText(text);
        if (value is not double number)
            return value;
        try { return (decimal)number; }
        catch (OverflowException) { return null; }
    }

    private static string NormalizePropertyText(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
                result.Append(' ');
            else if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Format or UnicodeCategory.Control))
                result.Append(rune.Value switch
                {
                    '×' => "x",
                    '‘' or '’' or '‚' or '‛' => "'",
                    '“' or '”' or '„' or '‟' => "\"",
                    '‐' or '‑' or '‒' or '–' or '—' or '―' or '−' => "-",
                    '…' => "...",
                    _ => rune.ToString()
                });
        }
        return result.ToString().Trim();
    }

    public static bool IsCompatible(IComparable value, PortType type) => type switch
    {
        PortType.String => value is string or DateTime,
        PortType.Number => value is decimal,
        PortType.Boolean => value is bool,
        _ => false
    };

    public static IComparable? ReadTyped(IComparable? value, PortType type, string name, string file)
    {
        if (value is not null && !IsCompatible(value, type))
            throw new FormatException($"Attribute '{name}' on '{Path.GetFileName(file)}' is not {type}. Use Convert to change its type.");
        return value is DateTime date ? TypedValue.Format(date) : value;
    }
}
