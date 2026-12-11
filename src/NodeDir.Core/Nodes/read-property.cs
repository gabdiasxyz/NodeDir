namespace NodeDir.Core;

internal static class ReadPropertyNode
{
    private const string PropertyId = "value", DefaultProperty = "System.Size", Auto = "Auto";
    internal const string RelativePath = "RelativePath";
    private static bool IsRelativePath(string property) => property.Equals(RelativePath, StringComparison.OrdinalIgnoreCase);
    private static readonly NodeParameter RawPath = new("raw-path", "Preserve path alias spelling", PortType.Boolean,
        "false", Connectable: false, Optional: true);
    private static readonly NodeParameter TypeParameter = FileAttributeValues.TypeParameter with
    {
        DefaultValue = Auto, Choices = Array.AsReadOnly(new[] { Auto }.Concat(NodeTypes.Choices).ToArray()), Optional = true
    };

    public static NodeDefinition Definition { get; } = new("read-property", "Read Property", "Read a Windows property or a path alias such as RelativePath into a named attribute",
        PortType.Files, PortType.Files, [new(PropertyId, "WINDOWS PROPERTY", PortType.String, DefaultProperty, SuggestionSourceId: "read-property"),
            FileAttributeValues.NameParameter with { DefaultValue = "Size" }, TypeParameter, RawPath], Evaluate,
        ExtraOutputs: [FileAttributeValues.Output(ResolveType)]);

    private static PortType ResolveType(IReadOnlyDictionary<string, string> parameters) =>
        parameters.GetValueOrDefault(FileAttributeValues.TypeId, Auto) == Auto
            ? DeclaredType(parameters.GetValueOrDefault(PropertyId, DefaultProperty))
            : NodeTypes.Selected(parameters, FileAttributeValues.TypeId);

    private static PortType DeclaredType(string property) =>
        OperatingSystem.IsWindows() && !PlaceholderFile.IsPathAlias(property) && !IsRelativePath(property.Trim())
            ? WindowsPropertySort.GetValuePortType(property) : PortType.String;

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is null)
            return new([], "Connect a file list to Read Property.");
        var name = FileAttributeValues.ReadName(context);
        var rows = context.ReadFileRows();
        var input = context.Input;
        var files = rows.Select(row => input.Files[row]).ToArray();
        var property = context.HasAttributeReferences(PropertyId) ? null : context.Value(PropertyId).Trim();
        var auto = context.Value(FileAttributeValues.TypeId) == Auto;
        var rawPath = context.Value(RawPath) == "true";
        var type = context.OutputTypes[FileAttributeValues.OutputId];
        var varies = context.HasSequence(PropertyId);
        var differentType = false;
        var relativeRows = false;
        var missingRoot = false;
        IComparable?[] keys;
        if (!varies)
            keys = ReadKeys(property!, rows);
        else
        {
            keys = new IComparable?[rows.Length];
            var numbers = context.SequenceNumbers(input, rows);
            foreach (var group in Enumerable.Range(0, rows.Length).GroupBy(i => context.Value(PropertyId, numbers[i], new(input, rows[i])).Trim(), StringComparer.OrdinalIgnoreCase))
            {
                var indices = group.ToArray();
                var groupKeys = ReadKeys(group.Key, indices.Select(i => rows[i]).ToArray());
                for (var i = 0; i < indices.Length; i++)
                    keys[indices[i]] = groupKeys[i];
            }
        }
        var values = new Dictionary<string, IComparable>(StringComparer.OrdinalIgnoreCase);
        var byRow = new Dictionary<int, IComparable>();
        var missing = false;
        for (var index = 0; index < files.Length; index++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (keys[index] is { } value)
            {
                if (input.Placeholders is null && !varies && !relativeRows)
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
        var result = context.SelectionRows(rows, rows, missingRoot
            ? "RelativePath needs a preserved source root containing each file. Some selected occurrences have no usable root."
            : missing ? $"Some files do not provide the property for '{name}'." : null);
        var rowAttributes = result.RowAttributes?.Without(name);
        if (input.Placeholders is not null || varies || relativeRows)
        {
            rowAttributes ??= new();
            rowAttributes.Add(name, byRow);
        }
        result = result with { Attributes = attributes, RowAttributes = rowAttributes, SelectionEpoch = context.FileSelectionEpoch };
        if (differentType)
            return FileAttributeValues.WithAttributeOutput(result, new([], "The connected property has a different type. Choose an explicit attribute type."));
        return FileAttributeValues.WithSeries(result, context, name, (index, file) => FileAttributeValues.ReadTyped(keys[index], type, name, file));

        IComparable?[] ReadKeys(string current, int[] selected)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var relative = IsRelativePath(current);
            var intrinsic = relative || PlaceholderFile.IsPathAlias(current);

            if (!intrinsic && context.HasPlannedContentChanges(input, selected))
                throw new PreviewDeferredException("Read Property needs the overwritten files. Use Run to read their properties.");
            if (!intrinsic && selected.Any(row => !input.IsPlaceholderAt(row) && input.IsFilePlannedAt(row)))
                throw new PreviewDeferredException("Read Property needs the planned files to exist. Use Run to read their attributes.");
            differentType |= auto && type != DeclaredType(current);
            IComparable?[] values;
            if (relative)
            {
                relativeRows = true;
                values = new IComparable?[selected.Length];
                for (var i = 0; i < selected.Length; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var row = selected[i];
                    if (FileSelectionPaths.TryRelativePath(input.FileRootAt(row), input.Files[row], out var path))
                        values[i] = path;
                    else
                        missingRoot = true;
                }
            }
            else if (input.Placeholders is not null || intrinsic)
                values = PlaceholderFile.ReadProperties(input, selected, current);
            else if (OperatingSystem.IsWindows())
                values = WindowsPropertySort.ReadValues(selected.Select(row => input.Files[row]).ToArray(), current);
            else
                throw new PlatformNotSupportedException("Reading Windows properties requires Windows.");
            if (!rawPath || !intrinsic)
                for (var i = 0; i < values.Length; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    values[i] = FileAttributeValues.NormalizeProperty(values[i]);
                }
            return values;
        }
    }
}