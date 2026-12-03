namespace NodeDir.Core;

internal static class ReadPropertyNode
{
    private const string PropertyId = "value", DefaultProperty = "System.Size", Auto = "Auto";
    private static readonly NodeParameter TypeParameter = FileAttributeValues.TypeParameter with
    {
        DefaultValue = Auto, Choices = Array.AsReadOnly(new[] { Auto }.Concat(NodeTypes.Choices).ToArray()), Optional = true
    };

    public static NodeDefinition Definition { get; } = new("read-property", "Read Property", "Read a Windows property into a named attribute; Auto uses the local property declaration",
        PortType.Files, PortType.Files, [new(PropertyId, "WINDOWS PROPERTY", PortType.String, DefaultProperty, SuggestionSourceId: "windows-property"),
            FileAttributeValues.NameParameter with { DefaultValue = "Size" }, TypeParameter], Evaluate,
        ExtraOutputs: [FileAttributeValues.Output(ResolveType)]);

    private static PortType ResolveType(IReadOnlyDictionary<string, string> parameters) =>
        parameters.GetValueOrDefault(FileAttributeValues.TypeId, Auto) == Auto
            ? DeclaredType(parameters.GetValueOrDefault(PropertyId, DefaultProperty))
            : NodeTypes.Selected(parameters, FileAttributeValues.TypeId);

    private static PortType DeclaredType(string property) =>
        OperatingSystem.IsWindows() && !PlaceholderFile.IsPathAlias(property) ? WindowsPropertySort.GetValuePortType(property) : PortType.String;

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is null)
            return new([], "Connect a file list to Read Property.");
        var name = FileAttributeValues.ReadName(context);
        if (!OperatingSystem.IsWindows())
            return new([], "Reading Windows properties requires Windows.");
        var rows = context.ReadFileRows();
        var input = context.Input;
        var files = rows.Select(row => input.Files[row]).ToArray();
        var property = context.Value(PropertyId).Trim();
        if (!PlaceholderFile.IsPathAlias(property) && context.HasPlannedContentChanges(input, rows))
            throw new PreviewDeferredException("Read Property needs the overwritten files. Use Run to read their properties.");
        var intrinsicProperty = PlaceholderFile.IsPathAlias(property);
        var usesPathMetadata = input.Placeholders is not null || intrinsicProperty;
        if (!intrinsicProperty && rows.Any(row => !input.IsPlaceholderAt(row) && input.IsFilePlannedAt(row)))
            throw new PreviewDeferredException("Read Property needs the planned files to exist. Use Run to read their attributes.");
        var keys = usesPathMetadata ? PlaceholderFile.ReadProperties(input, rows, property) : WindowsPropertySort.ReadValues(files, property);
        var values = new Dictionary<string, IComparable>(StringComparer.OrdinalIgnoreCase);
        var byRow = new Dictionary<int, IComparable>();
        var missing = false;
        for (var index = 0; index < files.Length; index++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            keys[index] = FileAttributeValues.NormalizeProperty(keys[index]);
            if (keys[index] is { } value)
            {
                if (input.Placeholders is null)
                    values[files[index]] = value;
                else
                    byRow.Add(index, value);
            }
            else
                missing = true;
        }
        var attributes = FileAttributeValues.Copy(context.Input);
        attributes.Remove(name);
        attributes.Add(name, values);
        var result = context.SelectionRows(rows, rows, missing ? $"Some files do not provide the property for '{name}'." : null);
        var rowAttributes = result.RowAttributes?.Without(name);
        if (input.Placeholders is not null)
        {
            rowAttributes ??= new();
            rowAttributes.Add(name, byRow);
        }
        result = result with { Attributes = attributes, RowAttributes = rowAttributes, SelectionEpoch = context.FileSelectionEpoch };
        var auto = context.Value(FileAttributeValues.TypeId) == Auto;
        var type = context.OutputTypes[FileAttributeValues.OutputId];
        if (auto && type != DeclaredType(property))
            return FileAttributeValues.WithAttributeOutput(result, new([], "The connected property has a different type. Choose an explicit attribute type."));
        return FileAttributeValues.WithSeries(result, context, name, (index, file) => FileAttributeValues.ReadTyped(keys[index], type, name, file));
    }
}