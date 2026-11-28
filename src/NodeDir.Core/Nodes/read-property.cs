namespace NodeDir.Core;

internal static class ReadPropertyNode
{
    public static NodeDefinition Definition { get; } = new("read-property", "Read Property", "Store a Windows property as a named attribute on each file",
        PortType.Files, PortType.Files, [new("value", "WINDOWS PROPERTY", PortType.String, "System.Size", SuggestionSourceId: "windows-property"),
            new("attribute", "ATTRIBUTE NAME", PortType.String, "Size")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is null)
            return new([], "Connect a file list to Read Property.");
        var name = context.Value("attribute").Trim();
        if (name.Length == 0 || name.Any(char.IsWhiteSpace) || name.ToUpperInvariant() is "NAME" or "EXTENSION" or "PATH")
            return new([], "Use an attribute name without spaces, other than Name, Extension, or Path.");
        if (!OperatingSystem.IsWindows())
            return new([], "Reading Windows properties requires Windows.");
        var files = context.ReadFiles();
        if (context.Input.PlannedFiles is { } planned && files.Any(planned.Contains))
            throw new PreviewDeferredException("Read Property needs the planned files to exist. Use Run to read their attributes.");
        var keys = WindowsPropertySort.ReadValues(files, context.Value("value").Trim());
        var values = new Dictionary<string, IComparable>(StringComparer.OrdinalIgnoreCase);
        var missing = false;
        for (var index = 0; index < files.Count; index++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (keys[index] is { } value)
                values[files[index]] = value;
            else
                missing = true;
        }
        var attributes = context.Input.Attributes is { } existing
            ? new Dictionary<string, IReadOnlyDictionary<string, IComparable>>(existing, StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);
        attributes[name] = values;
        return context.Selection(files, files, missing ? $"Some files do not provide the property for '{name}'." : null)
            with { Attributes = attributes };
    }
}