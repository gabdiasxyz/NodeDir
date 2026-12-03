namespace NodeDir.Core;

internal static class ReadTextNode
{
    public const string Id = "read-text";
    private const string Name = "Read Text", TextOutput = "text";
    private static readonly NodeParameter AttributeName = FileAttributeValues.NameParameter with { DefaultValue = "Text", Optional = true };

    public static NodeDefinition Definition { get; } = new(Id, Name, "Read file contents as text into a named attribute",
        PortType.Files, PortType.Files, [AttributeName], Evaluate,
        ExtraOutputs: [new(TextOutput, "Text", PortType.String)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Read Text.");

        var name = FileAttributeValues.ReadName(context, AttributeName);
        var contents = new Dictionary<int, IComparable>();
        var diagnostics = new List<NodeDiagnostic>();
        var token = context.CancellationToken;
        for (var row = 0; row < input.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var path = input.Files[row];
            if (input.IsPlaceholderAt(row))
            {
                if (input.IsFileVisibleAt(row))
                    diagnostics.Add(new(path, "A Watch Folder placeholder has no file contents to read.", Skipped: true));
                continue;
            }

            try
            {
                using var stream = FileContentReader.Open(context, input, row, Name, "read", verifyLocalTextPath: true);
                using var reader = new StreamReader(stream);
                contents.Add(row, reader.ReadToEndAsync(token).GetAwaiter().GetResult());
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                diagnostics.Add(new(path, error.Message, Skipped: false));
            }
        }

        var attributes = FileAttributeValues.Copy(input);
        attributes.Remove(name);
        var rowAttributes = input.RowAttributes?.Select(Enumerable.Range(0, input.Files.Count).ToArray()).Without(name) ?? new();
        rowAttributes.Add(name, contents);
        var result = input.AsSelection() with
        {
            Error = null, Warning = null, Attributes = attributes, RowAttributes = rowAttributes,
            Effect = new(Name, "read", contents.Count, diagnostics), SelectionEpoch = context.FileSelectionEpoch
        };
        return FileAttributeValues.WithSeries(result, context, name, (row, _) => contents.GetValueOrDefault(row), TextOutput);
    }
}