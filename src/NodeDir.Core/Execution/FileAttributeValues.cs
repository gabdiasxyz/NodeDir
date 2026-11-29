namespace NodeDir.Core;

internal static class FileAttributeValues
{
    public const string NameId = "attribute", TypeId = "type", OutputId = "attribute";
    public static NodeParameter NameParameter { get; } = new(NameId, "ATTRIBUTE NAME", PortType.String, "Attribute");
    public static NodeParameter TypeParameter { get; } = NodeTypes.Selector(TypeId, "ATTRIBUTE TYPE");
    public static GraphPort Output(Func<IReadOnlyDictionary<string, string>, PortType> resolve) =>
        new(OutputId, "Attribute", PortType.String, ResolveType: resolve);

    public static string ReadName(NodeContext context)
    {
        var name = context.Value(NameId).Trim();
        if (name.Length == 0 || name.Any(char.IsWhiteSpace))
            throw new FormatException("Use an attribute name without spaces.");
        return name;
    }


    public static Dictionary<string, IReadOnlyDictionary<string, IComparable>> Copy(NodeResult input) =>
        input.Attributes is { } attributes ? new(attributes, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);

    public static NodeResult WithSeries(NodeResult result, NodeContext context, string name,
        Func<int, string, IComparable?> get)
    {
        NodeResult attribute;
        try
        {
            var rows = new ValueRow[result.Files.Count];
            for (var i = 0; i < rows.Length; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                rows[i] = new(result.Files[i], get(i, result.Files[i]));
            }
            attribute = new([]) { Series = new(name, rows) { SourceEpoch = context.FileSelectionEpoch } };
        }
        catch (Exception error) when (error is FormatException or ArithmeticException)
        {
            attribute = new([], error.Message);
        }
        return WithAttributeOutput(result, attribute);
    }

    public static NodeResult WithAttributeOutput(NodeResult result, NodeResult attribute) => result with
    {
        Ports = new Dictionary<string, NodeResult> { [OutputId] = attribute }
    };

    // Windows shell properties can use binary floating point. Normalize before
    // publishing either output; values outside the Number range are Missing.
    public static IComparable? NormalizeProperty(IComparable? value)
    {
        if (value is not double number)
            return value;
        try { return (decimal)number; }
        catch (OverflowException) { return null; }
    }

    public static IComparable? ReadTyped(IComparable? value, PortType type, string name, string file) => value switch
    {
        null => null,
        string text when type == PortType.String => text,
        DateTime date when type == PortType.String => TypedValue.Format(date),
        decimal number when type == PortType.Number => number,
        bool flag when type == PortType.Boolean => flag,
        _ => throw new FormatException($"Attribute '{name}' on '{Path.GetFileName(file)}' is not {type}. Use Convert to change its type.")
    };
}
